using System.Diagnostics;
using System.IO;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;

namespace VRCStream;

/// Checks GitHub for a newer release and installs it: download zip, then a small script swaps the files
/// after this app has exited and starts the new version. Settings live in %AppData%, so they survive.
public static class Updater
{
    const string LatestApi = "https://api.github.com/repos/SakolpatRungrit/vrc-stream/releases/latest";

    public record Release(Version Version, string Tag, string ZipUrl);

    static string AssetName => OperatingSystem.IsWindows() ? "VRCStream.zip" : "VRCStream-linux-x64.tar.gz";
    static string ExeName => OperatingSystem.IsWindows() ? "VRCStream.exe" : "VRCStream";

    public static Version Current
    {
        get { var v = typeof(App).Assembly.GetName().Version!; return new Version(v.Major, v.Minor, v.Build); }
    }

    /// The newer release, or null when up to date or offline.
    public static async Task<Release?> CheckAsync(HttpClient http)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestApi);
            request.Headers.UserAgent.ParseAdd("VRCStream");   // GitHub's API rejects requests without one
            using var response = await http.SendAsync(request);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v'), out var version) || version <= Current) return null;
            var zip = doc.RootElement.GetProperty("assets").EnumerateArray()
                .FirstOrDefault(a => a.GetProperty("name").GetString() == AssetName);
            return zip.ValueKind == JsonValueKind.Undefined ? null
                : new Release(version, tag, zip.GetProperty("browser_download_url").GetString()!);
        }
        catch { return null; }
    }

    /// Downloads and unpacks the release, then starts the swap script. Call Close() on the window right after.
    public static async Task InstallAsync(Release release)
    {
        var work = Path.Combine(Path.GetTempPath(), "vrcstream-update");
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work);

        var archive = Path.Combine(work, AssetName);
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
        {
            await using var download = await http.GetStreamAsync(release.ZipUrl);
            await using var file = File.Create(archive);
            await download.CopyToAsync(file);
        }

        var unpacked = Path.Combine(work, "new");
        Directory.CreateDirectory(unpacked);
        if (OperatingSystem.IsWindows()) ZipFile.ExtractToDirectory(archive, unpacked);
        else
        {
            await using var gz = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
            await TarFile.ExtractToDirectoryAsync(gz, unpacked, overwriteFiles: true);   // keeps the executable bits
        }
        // The archive holds a VRCStream folder; fall back to the root if that ever changes.
        var source = Directory.Exists(Path.Combine(unpacked, "VRCStream")) ? Path.Combine(unpacked, "VRCStream") : unpacked;
        if (!File.Exists(Path.Combine(source, ExeName))) throw new InvalidDataException($"the download has no {ExeName}");

        var appDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var pid = Environment.ProcessId;
        if (OperatingSystem.IsWindows())
        {
            // Wait for this app to exit (the job object also ends MediaMTX, so nothing is locked), copy, restart.
            // chcp 65001: the script is UTF-8, so folder names with Thai or other non-ASCII letters survive.
            var script = Path.Combine(work, "update.cmd");
            File.WriteAllText(script, $"""
                @echo off
                chcp 65001 >nul
                :wait
                tasklist /fi "PID eq {pid}" | find "{pid}" >nul && (ping -n 2 127.0.0.1 >nul & goto wait)
                robocopy "{source}" "{appDir}" /E /R:3 /W:1 /NFL /NDL /NJH /NJS >nul
                start "" "{Path.Combine(appDir, ExeName)}"
                """);
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"") { UseShellExecute = false, CreateNoWindow = true });
        }
        else
        {
            var script = Path.Combine(work, "update.sh");
            File.WriteAllText(script, $"""
                #!/bin/sh
                while kill -0 {pid} 2>/dev/null; do sleep 1; done
                cp -rf "{source}/." "{appDir}/"
                nohup "{Path.Combine(appDir, ExeName)}" >/dev/null 2>&1 &
                """);
            Process.Start(new ProcessStartInfo("/bin/sh", $"\"{script}\"") { UseShellExecute = false });
        }
    }
}
