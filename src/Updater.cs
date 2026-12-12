using System.Diagnostics;
using System.IO;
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
                .FirstOrDefault(a => a.GetProperty("name").GetString() == "VRCStream.zip");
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

        var zipPath = Path.Combine(work, "VRCStream.zip");
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
        {
            await using var download = await http.GetStreamAsync(release.ZipUrl);
            await using var file = File.Create(zipPath);
            await download.CopyToAsync(file);
        }

        var unpacked = Path.Combine(work, "new");
        ZipFile.ExtractToDirectory(zipPath, unpacked);
        // The release zip holds a VRCStream folder; fall back to the root if that ever changes.
        var source = Directory.Exists(Path.Combine(unpacked, "VRCStream")) ? Path.Combine(unpacked, "VRCStream") : unpacked;
        if (!File.Exists(Path.Combine(source, "VRCStream.exe"))) throw new InvalidDataException("the download has no VRCStream.exe");

        var appDir = AppContext.BaseDirectory.TrimEnd('\\');
        var script = Path.Combine(work, "update.cmd");
        // Wait for this app to exit (the job object also ends MediaMTX, so nothing is locked), copy, restart.
        // chcp 65001: the script is UTF-8, so folder names with Thai or other non-ASCII letters survive.
        File.WriteAllText(script, $"""
            @echo off
            chcp 65001 >nul
            :wait
            tasklist /fi "PID eq {Environment.ProcessId}" | find "{Environment.ProcessId}" >nul && (ping -n 2 127.0.0.1 >nul & goto wait)
            robocopy "{source}" "{appDir}" /E /R:3 /W:1 /NFL /NDL /NJH /NJS >nul
            start "" "{Path.Combine(appDir, "VRCStream.exe")}"
            """);
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"") { UseShellExecute = false, CreateNoWindow = true });
    }
}
