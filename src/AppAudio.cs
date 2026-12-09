using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace VRCStream;

/// Name = process name ("chrome"), "" = no audio, "*" = all PC audio.
public record AudioApp(string Name, string Label)
{
    public override string ToString() => Label;
}

/// Captures one app's audio (and its child processes) with Windows' process loopback (Windows 10 2004+).
/// NAudio 2 has no wrapper for it; NAudio 3 does but needs .NET 9.
public sealed class AppAudioCapture : IWaveIn
{
    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;
    // Process loopback has no mix format; Windows converts to whatever we ask for (AUTOCONVERTPCM).
    static readonly WaveFormat Format = new(48000, 16, 2);   // 16-bit PCM like Microsoft's ApplicationLoopback sample
    public WaveFormat WaveFormat { get => Format; set { } }   // fixed: the client is initialized with Format

    readonly AudioClient client;
    readonly AutoResetEvent ready;
    Thread? thread;
    volatile bool running;

    // The process-loopback client can't be marshaled to the UI (STA) thread: every call to it
    // must run on a worker (MTA) thread, or .NET throws "Specified cast is not valid".
    AppAudioCapture(AudioClient client, AutoResetEvent ready) => (this.client, this.ready) = (client, ready);

    /// Apps that currently have an audio session on the default output, one entry per process name.
    public static List<AudioApp> Playing()
    {
        var list = new List<AudioApp>();
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var sessions = device.AudioSessionManager.Sessions;
        for (int i = 0; i < sessions.Count; i++)
        {
            int pid = (int)sessions[i].GetProcessID;
            if (pid == 0 || pid == Environment.ProcessId) continue;   // system sounds / ourselves
            try
            {
                using var p = Process.GetProcessById(pid);
                if (list.Any(a => a.Name == p.ProcessName)) continue;
                string label = p.ProcessName;
                try { label = p.MainModule?.FileVersionInfo.FileDescription is { Length: > 0 } d ? d : label; } catch { }
                list.Add(new(p.ProcessName, label));
            }
            catch { }   // process exited meanwhile
        }
        return list;
    }

    /// The oldest process with this name is the app's main process; capturing its tree includes the
    /// helper processes browsers and Discord actually play sound from. 0 = not running.
    public static int FindPid(string name) =>
        Process.GetProcessesByName(name)
            .OrderBy(p => { try { return p.StartTime; } catch { return DateTime.MaxValue; } })
            .Select(p => p.Id)
            .FirstOrDefault();

    public static AppAudioCapture Create(int pid)
    {
        var ready = new AutoResetEvent(false);
        var task = Task.Run(() =>
        {
            var client = Activate(pid);
            // LOOPBACK | EVENTCALLBACK | AUTOCONVERTPCM - the sample's set; process loopback rejects
            // SRC_DEFAULT_QUALITY with AUDCLNT_E_INVALID_STREAM_FLAG (0x88890021).
            var flags = unchecked((AudioClientStreamFlags)0x80060000);
            client.Initialize(AudioClientShareMode.Shared, flags, 1_000_000, 0, Format, Guid.Empty);   // 100 ms buffer
            client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
            return client;
        });
        try
        {
            if (!task.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Windows didn't start per-app audio capture.");
            return new AppAudioCapture(task.Result, ready);
        }
        catch (AggregateException ex) { ready.Dispose(); throw ex.InnerException!; }
        catch { ready.Dispose(); throw; }
    }

    static AudioClient Activate(int pid)
    {
        // AUDIOCLIENT_ACTIVATION_PARAMS { type = PROCESS_LOOPBACK (1), TargetProcessId, mode = INCLUDE_TARGET_PROCESS_TREE (0) }
        var param = Marshal.AllocHGlobal(12);
        // PROPVARIANT { vt = VT_BLOB (65), blob.cbSize at 8, blob.pBlobData at 16 } (64-bit layout)
        var variant = Marshal.AllocHGlobal(24);
        try
        {
            Marshal.WriteInt32(param, 0, 1);
            Marshal.WriteInt32(param, 4, pid);
            Marshal.WriteInt32(param, 8, 0);
            for (int i = 0; i < 24; i += 8) Marshal.WriteInt64(variant, i, 0);
            Marshal.WriteInt16(variant, 0, 65);
            Marshal.WriteInt32(variant, 8, 12);
            Marshal.WriteIntPtr(variant, 16, param);

            var done = new Completion();
            ActivateAudioInterfaceAsync("VAD\\Process_Loopback", typeof(IAudioClient).GUID, variant, done, out _);
            if (!done.Result.Task.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Per-app audio activation timed out.");
            return new AudioClient((IAudioClient)done.Result.Task.Result);
        }
        finally
        {
            Marshal.FreeHGlobal(variant);
            Marshal.FreeHGlobal(param);
        }
    }

    public void StartRecording()
    {
        running = true;
        thread = new Thread(CaptureLoop) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "app audio" };
        thread.Start();
    }

    void CaptureLoop()
    {
        Exception? error = null;
        try
        {
            client.Start();
            var capture = client.AudioCaptureClient;
            int block = WaveFormat.BlockAlign;
            var buffer = new byte[WaveFormat.AverageBytesPerSecond];   // 1 s; packets are ~10 ms
            while (running)
            {
                ready.WaitOne(100);
                while (running && capture.GetNextPacketSize() > 0)
                {
                    var data = capture.GetBuffer(out int frames, out var bufferFlags);
                    int bytes = Math.Min(frames * block, buffer.Length);
                    if ((bufferFlags & AudioClientBufferFlags.Silent) != 0) Array.Clear(buffer, 0, bytes);
                    else Marshal.Copy(data, buffer, 0, bytes);
                    capture.ReleaseBuffer(frames);
                    DataAvailable?.Invoke(this, new WaveInEventArgs(buffer, bytes));
                }
            }
        }
        catch (Exception ex) { error = ex; }
        try { client.Stop(); } catch { }
        RecordingStopped?.Invoke(this, new StoppedEventArgs(error));
    }

    public void StopRecording()
    {
        running = false;
        thread?.Join(500);
    }

    public void Dispose()
    {
        StopRecording();
        Task.Run(client.Dispose).Wait(1000);   // release on a worker thread too
        ready.Dispose();
    }

    // ---- ActivateAudioInterfaceAsync interop ----
    // Windows calls back into these through COM, so they must be public and COM-visible:
    // private types are hidden from COM, and the call then fails with "Specified cast is not valid" (E_NOINTERFACE).

    [ComVisible(true)]
    public sealed class Completion : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly TaskCompletionSource<object> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            operation.GetActivateResult(out int hr, out object iface);
            if (hr < 0) Result.TrySetException(Marshal.GetExceptionForHR(hr)!);
            else Result.TrySetResult(iface);
        }
    }

    [ComImport, ComVisible(true), Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport, ComVisible(true), Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceAsyncOperation
    {
        void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    // Marks the callback object as callable from any thread, which ActivateAudioInterfaceAsync requires.
    [ComImport, ComVisible(true), Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAgileObject { }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    static extern void ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);
}
