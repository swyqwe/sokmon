using System.Text.Json.Serialization;

namespace MonitorProfileSwitcher.Models;

/// <summary>
/// Egy mentett kijelző-elrendezés (profil).
/// </summary>
public sealed class DisplayProfile
{
    public string ProfileName { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public List<MonitorConfig> Monitors { get; set; } = new();

    /// <summary>A profil JSON fájljának teljes elérési útja (nem kerül mentésre).</summary>
    [JsonIgnore]
    public string? FilePath { get; set; }

    [JsonIgnore]
    public MonitorConfig? PrimaryMonitor => Monitors.FirstOrDefault(m => m.IsEnabled && m.IsPrimary);

    [JsonIgnore]
    public int EnabledCount => Monitors.Count(m => m.IsEnabled);

    public DisplayProfile Clone() => new()
    {
        ProfileName = ProfileName,
        CreatedAt = CreatedAt,
        FilePath = FilePath,
        Monitors = Monitors.Select(m => m.Clone()).ToList(),
    };

    public override string ToString() => ProfileName;
}
