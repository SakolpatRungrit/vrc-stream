using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VRCStream;

public class Settings
{
    public static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VRCStream");
    static string FilePath => Path.Combine(Dir, "settings.json");

    public string SourceKey { get; set; } = "";
    public string Resolution { get; set; } = "1080p";
    public int Fps { get; set; } = 60;
    public int BitrateMbps { get; set; } = 8;   // each viewer pulls this much upload
    public string AudioApp { get; set; } = "*";   // "" = off, "*" = all PC audio, else a process name
    public string Mode { get; set; } = "Fast";   // Fast | Compatible | CPU
    public string PublicHost { get; set; } = "";   // e.g. a 3BB DDNS domain; empty = detect public IP
    public int PublicPort { get; set; } = 8554;
    public bool FirewallRuleAdded { get; set; }
    public string StreamKey { get; set; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(5)).ToLowerInvariant();

    [JsonIgnore] public string StreamPath => $"live/{StreamKey}";

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); }
        catch { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
