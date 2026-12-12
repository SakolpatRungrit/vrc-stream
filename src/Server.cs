using System.Diagnostics;
using System.IO;

namespace VRCStream;

/// Runs MediaMTX: OBS publishes to rtmp://localhost/live/<key>, VRChat watches rtspt://<host>:<port>/live/<key>.
public sealed class Server : IDisposable
{
    static readonly string Tools = Path.Combine(AppContext.BaseDirectory, "tools");
    static readonly string Exe = Path.Combine(Tools, OperatingSystem.IsWindows() ? "mediamtx.exe" : "mediamtx");
    Process? mtx;

    public bool Died => mtx is { HasExited: true };
    public static string LogPath => Path.Combine(Settings.Dir, "mediamtx.log");

    public void Start()
    {
        foreach (var p in Process.GetProcessesByName("mediamtx"))   // leftover from a crashed session
            try { if (p.MainModule?.FileName.StartsWith(Tools, StringComparison.OrdinalIgnoreCase) == true) { p.Kill(); p.WaitForExit(2000); } }
            catch { }

        Directory.CreateDirectory(Settings.Dir);
        try { File.Delete(LogPath); } catch (IOException) { }   // one session per log; never block startup
        // Working directory = Settings.Dir, so the config's relative logFile lands in %AppData%\VRCStream.
        mtx = Process.Start(new ProcessStartInfo(Exe, $"\"{Path.Combine(Tools, "mediamtx.yml")}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Settings.Dir,
        });
        if (mtx != null) ChildProcesses.Add(mtx);
    }

    public void Dispose()
    {
        try { if (mtx is { HasExited: false }) mtx.Kill(); } catch { }
        mtx?.Dispose();
    }
}
