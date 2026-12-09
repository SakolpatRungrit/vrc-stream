using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using NAudio.Wave;

namespace VRCStream;

/// Runs MediaMTX (RTSP server) and one FFmpeg process:
/// gfxcapture (GPU) -> NVENC/AMF (zero-copy) + WASAPI loopback audio -> rtsp://127.0.0.1:8554/live/key
public sealed class Streamer : IDisposable
{
    static readonly string Tools = Path.Combine(AppContext.BaseDirectory, "tools");
    static string FfmpegExe => Path.Combine(Tools, "ffmpeg.exe");
    static readonly Regex FpsRx = new(@"fps=\s*([\d.]+)", RegexOptions.Compiled);

    // Stamp audio and video with the same wall clock so they stay in sync.
    const string Wallclock = "(RTCTIME-RTCSTART)/(TB*1000000)";

    // Anyone may watch; only this PC may publish (app or OBS) or use the API.
    static string MtxConfig => $"""
        logLevel: info
        logDestinations: [file]
        logFile: '{Path.Combine(Settings.Dir, "mediamtx.log")}'
        api: yes
        apiAddress: 127.0.0.1:9997
        rtsp: yes
        rtmp: yes
        hls: no
        webrtc: no
        srt: no
        authInternalUsers:
          - user: any
            pass:
            ips: []
            permissions:
              - action: read
          - user: any
            pass:
            ips: ['127.0.0.1', '::1']
            permissions:
              - action: publish
              - action: api
        paths:
          all_others:
        """;

    readonly object gate = new();
    Process? mtx, ff;
    IWaveIn? cap;
    Timer? pad;   // writes silence when the capture goes quiet, so video never waits for audio
    StreamWriter? log;
    volatile bool stopping;
    string lastError = "";

    public event Action<double>? FpsChanged;
    /// Raised when FFmpeg exits on its own.
    public event Action<string>? Died;

    public bool Live => ff is { HasExited: false };
    public bool ServerDied => mtx is { HasExited: true };
    public static string LogPath => Path.Combine(Settings.Dir, "ffmpeg.log");

    public void StartServer()
    {
        foreach (var name in new[] { "ffmpeg", "mediamtx" })   // leftovers from a crashed session
            foreach (var p in Process.GetProcessesByName(name))
                try { if (p.MainModule?.FileName.StartsWith(Tools, StringComparison.OrdinalIgnoreCase) == true) { p.Kill(); p.WaitForExit(2000); } }
                catch { }

        Directory.CreateDirectory(Settings.Dir);
        var cfg = Path.Combine(Settings.Dir, "mediamtx.yml");
        File.WriteAllText(cfg, MtxConfig);
        try { File.Delete(Path.Combine(Settings.Dir, "mediamtx.log")); } catch (IOException) { }   // one session per log; never block startup
        mtx = Process.Start(new ProcessStartInfo(Path.Combine(Tools, "mediamtx.exe"), $"\"{cfg}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Tools,
        });
        if (mtx != null) ChildProcesses.Add(mtx);
    }

    /// First hardware H.264 encoder that works on this PC, else x264.
    /// nvencError: why NVIDIA's encoder was skipped (e.g. driver too old, out of video memory), "" if it worked.
    public static string DetectEncoder(out string nvencError)
    {
        nvencError = "";
        foreach (var enc in new[] { "h264_nvenc", "h264_amf", "h264_qsv" })
        {
            using var p = Process.Start(new ProcessStartInfo(FfmpegExe,
                $"-hide_banner -nostdin -loglevel error -f lavfi -i color=c=black:s=640x360:r=30 -frames:v 5 -c:v {enc} -f null -")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            })!;
            ChildProcesses.Add(p);
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode == 0) return enc;
            if (enc == "h264_nvenc")   // first two lines carry the reason; drop the "[h264_nvenc @ 0x..]" prefix
                nvencError = string.Join(" ", err.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(2)
                    .Select(l => System.Text.RegularExpressions.Regex.Replace(l.Trim(), @"^\[[^\]]*\]\s*", "")));
        }
        return "libx264";
    }

    /// audioPid: -1 = no audio, 0 = all PC audio, otherwise that process and its children.
    public void Start(CaptureSource src, Settings s, string enc, int audioPid)
    {
        Stop();
        lastError = "";

        // Fast = GPU frames straight into NVENC/AMF. Other encoders need RAM frames, so they always take the NV12 path.
        // Capture on the same GPU the encoder uses. Default would be Windows' main GPU: when VR fills the RTX's memory
        // and we fell back to AMD/Intel, capture still hit the RTX and failed (0x8007000E). CPU mode keeps that GPU too.
        string vendor = enc switch { "h264_nvenc" => "0x10de", "h264_amf" => "0x1002", "h264_qsv" => "0x8086", _ => "" };
        if (s.Mode == "CPU") enc = "libx264";   // encode on the CPU; capture still borrows the GPU briefly
        bool fast = s.Mode == "Fast" && enc is "h264_nvenc" or "h264_amf";
        var args = new StringBuilder("-hide_banner -nostdin -loglevel warning -stats -stats_period 1 ");
        if (vendor != "") args.Append($"-init_hw_device d3d11va=gpu:,vendor_id={vendor} -filter_hw_device gpu ");
        var graph = VideoChain(src, s, fast) + "[v]";

        if (audioPid >= 0)
        {
            cap = audioPid == 0 ? new WasapiLoopbackCapture() : AppAudioCapture.Create(audioPid);
            var wf = cap.WaveFormat;   // 32-bit float in practice
            var fmt = wf.BitsPerSample == 16 ? "s16le" : "f32le";
            args.Append($"-f {fmt} -ar {wf.SampleRate} -ac {wf.Channels} -i pipe:0 ");
            graph += $";[0:a]asetpts={Wallclock},aresample=async=1000:first_pts=0[a]";
        }

        args.Append($"-filter_complex {graph} -map [v] ");
        if (cap != null) args.Append("-map [a] -c:a aac -b:a 160k -ar 48000 -ac 2 ");
        args.Append(EncoderArgs(enc, s, tagBt709: !fast));
        // A static or minimized window yields no video frames; without a cap the muxer holds audio back waiting for
        // video, MediaMTX sees nothing for 10 s and drops us (i/o timeout). Flush audio after 0.2 s instead.
        args.Append($" -max_interleave_delta 200000 -f rtsp -rtsp_transport tcp rtsp://127.0.0.1:8554/{s.StreamPath}");

        log = new StreamWriter(LogPath) { AutoFlush = true };
        log.WriteLine($"ffmpeg {args}");

        var proc = new Process
        {
            StartInfo = new ProcessStartInfo(FfmpegExe, args.ToString())
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardInput = cap != null,
            },
            EnableRaisingEvents = true,
        };
        proc.ErrorDataReceived += OnLine;
        proc.Exited += (_, _) =>
        {
            if (stopping || !ReferenceEquals(proc, ff)) return;
            StopAudio();
            Died?.Invoke(lastError == "" ? "the capture source closed or ffmpeg exited" : lastError);
        };

        try { proc.Start(); }
        catch { StopAudio(); proc.Dispose(); throw; }
        ChildProcesses.Add(proc);
        ff = proc;
        proc.BeginErrorReadLine();

        if (cap != null)
        {
            var stdin = proc.StandardInput.BaseStream;
            long lastWrite = Environment.TickCount64;
            void Write(byte[] data, int count)
            {
                lock (stdin)
                {
                    try { stdin.Write(data, 0, count); }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                }
                Volatile.Write(ref lastWrite, Environment.TickCount64);
            }
            cap.DataAvailable += (_, e) => Write(e.Buffer, e.BytesRecorded);
            cap.RecordingStopped += (_, e) =>
            {
                if (e.Exception != null) lock (gate) log?.WriteLine($"audio capture stopped: {e.Exception.Message}");
            };
            // FFmpeg only sends video while audio keeps coming. Loopback goes quiet when nothing plays, and stops for good
            // if the output device changes (VRChat/SteamVR often switch it), so fill any gap > 40 ms with 20 ms of silence.
            var silence = new byte[cap.WaveFormat.AverageBytesPerSecond / 50];   // zero bytes = silence in PCM and float
            pad = new Timer(_ =>
            {
                if (Environment.TickCount64 - Volatile.Read(ref lastWrite) > 40) Write(silence, silence.Length);
            }, null, 20, 20);
            cap.StartRecording();
        }
    }

    static string VideoChain(CaptureSource src, Settings s, bool fast)
    {
        var size = s.Resolution switch
        {
            "720p" => "width=1280:height=720",
            "1080p" => "width=1920:height=1080",
            "1440p" => "width=2560:height=1440",
            _ => "width=-2:height=-2",   // native, rounded to even for H.264
        };
        var target = src.IsWindow ? $"hwnd={src.Handle.ToInt64()}" : $"hmonitor={src.Handle.ToInt64()}";
        var v = $"gfxcapture={target}:{size}:resize_mode=scale_aspect:scale_mode=bicubic:max_framerate={s.Fps}:capture_cursor=1" +
                $",setpts={Wallclock},fps={s.Fps}";
        if (fast) return v;
        // Compatible: NV12 4:2:0 BT.709 like OBS, the format VRChat's Media Foundation player is built for.
        // shortcut: BGRA->NV12 runs on the CPU: ~3 ms/frame at 1080p, ~14 ms at 4K (most of a core at 60 fps);
        // move to a GPU converter (scale_d3d11) if people stream Native 4K in Compatible mode.
        return v + ",hwdownload,format=bgra,scale=out_color_matrix=bt709:out_range=tv,format=nv12";
    }

    static string EncoderArgs(string enc, Settings s, bool tagBt709)
    {
        string b = $"{s.BitrateMbps}M", buf = $"{s.BitrateMbps * 500}k",
               gop = $"-g {s.Fps} -bf 0" + (tagBt709 ? " -colorspace bt709 -color_primaries bt709 -color_trc bt709 -color_range tv" : "");
        return enc switch
        {
            "h264_nvenc" => $"-c:v h264_nvenc -preset p5 -tune ull -rc cbr -b:v {b} -maxrate {b} -bufsize {buf} {gop} -zerolatency 1 -profile:v high",
            "h264_amf" => $"-c:v h264_amf -usage ultralowlatency -quality balanced -rc cbr -b:v {b} -maxrate {b} -bufsize {buf} {gop} -profile:v high",
            "h264_qsv" => $"-c:v h264_qsv -preset veryfast -b:v {b} -maxrate {b} -bufsize {buf} {gop} -async_depth 1",
            _ => $"-c:v libx264 -preset veryfast -tune zerolatency -b:v {b} -maxrate {b} -bufsize {buf} {gop} -profile:v high",
        };
    }

    void OnLine(object sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Data)) return;
        var m = FpsRx.Match(e.Data);
        if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var fps))
        {
            FpsChanged?.Invoke(fps);
            return;
        }
        // FFmpeg's last line ("Nothing was written...") hides the cause; keep the GPU one, which users can act on.
        if (e.Data.Contains("Failed to create Direct3D device"))
            lastError = "the graphics card couldn't start screen capture (out of video memory, or the driver is stuck). " +
                        "Close heavy apps or press Win+Ctrl+Shift+B to restart the graphics driver, then reopen VRC Stream.";
        else if (!lastError.StartsWith("the graphics card")) lastError = e.Data.Trim();
        lock (gate) log?.WriteLine(e.Data);
    }

    public void Stop()
    {
        stopping = true;
        // Kill FFmpeg first: an audio write stuck on a full pipe then fails at once, instead of the capture
        // thread blocking forever while its Dispose waits for it (UI freeze).
        if (ff != null)
        {
            try { if (!ff.HasExited) { ff.Kill(); ff.WaitForExit(2000); } } catch { }
            ff.Dispose();
            ff = null;
        }
        StopAudio();
        lock (gate) { log?.Dispose(); log = null; }
        stopping = false;
    }

    void StopAudio()
    {
        lock (gate)
        {
            try { cap?.StopRecording(); } catch { }
            cap?.Dispose(); cap = null;
            pad?.Dispose(); pad = null;
        }
    }

    public void Dispose()
    {
        Stop();
        try { if (mtx is { HasExited: false }) mtx.Kill(); } catch { }
        mtx?.Dispose();
    }
}
