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

    public string StreamKey { get; set; } = NewKey();
    public string PublicHost { get; set; } = "";   // e.g. a 3BB DDNS domain; empty = detect public IP
    public int PublicPort { get; set; } = 8554;
    public bool FirewallRuleAdded { get; set; }
    public string ObsPassword { get; set; } = "";  // OBS keeps this in plain text in its own config too

    [JsonIgnore] public string StreamPath => $"live/{StreamKey}";

    public static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(5)).ToLowerInvariant();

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
