using System.Text.Json.Serialization;

namespace MonitorProfileSwitcher.Models;

/// <summary>
/// Egy monitor beállításai egy profilon belül.
/// </summary>
public sealed class MonitorConfig
{
    /// <summary>A monitor eszköz-útvonala (monitorDevicePath) – elsődleges, stabil azonosító.</summary>
    public string DevicePath { get; set; } = string.Empty;

    /// <summary>A monitor barátságos neve (monitorFriendlyDeviceName).</summary>
    public string FriendlyName { get; set; } = string.Empty;

    /// <summary>EDID gyártó + termékkód, pl. "DEL41A8".</summary>
    public string EdidId { get; set; } = string.Empty;

    public bool IsEnabled { get; set; }

    public bool IsPrimary { get; set; }

    public int PositionX { get; set; }

    public int PositionY { get; set; }

    public int Width { get; set; }

    public int Height { get; set; }

    /// <summary>Frissítési frekvencia Hz-ben (pl. 59.94, 144).</summary>
    public double RefreshRate { get; set; }

    /// <summary>DPI nagyítás százalékban (100, 125, 150, 175, 200, 225, 250, 300, ...).</summary>
    public int DpiScalePercent { get; set; } = 100;

    /// <summary>
    /// Elforgatás fokban (0, 90, 180, 270). Kiegészítő mező: álló helyzetű monitoroknál
    /// e nélkül a Width/Height felcserélése hibás módot eredményezne.
    /// </summary>
    public int Rotation { get; set; }

    [JsonIgnore]
    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(FriendlyName))
            {
                return FriendlyName;
            }

            return string.IsNullOrWhiteSpace(EdidId) ? "Ismeretlen monitor" : $"Monitor ({EdidId})";
        }
    }

    [JsonIgnore]
    public string ResolutionText => $"{Width}x{Height}";

    [JsonIgnore]
    public string RefreshRateText => RefreshRate > 0 ? $"{RefreshRate:0.##} Hz" : "-";

    public MonitorConfig Clone() => (MonitorConfig)MemberwiseClone();

    public override string ToString() => $"{DisplayName} {ResolutionText} ({(IsEnabled ? "aktív" : "kikapcsolva")})";
}
