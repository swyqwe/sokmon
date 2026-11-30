using System.ComponentModel;
using System.Runtime.InteropServices;
using MonitorProfileSwitcher.Models;
using MonitorProfileSwitcher.Native;
using static MonitorProfileSwitcher.Native.DisplayConfigInterop;

namespace MonitorProfileSwitcher.Services;

/// <summary>Kijelző-konfigurációs hiba (CCD API hibakóddal).</summary>
public sealed class DisplayConfigException : Exception
{
    public DisplayConfigException(string message, int errorCode = 0, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }

    public int ErrorCode { get; }
}

/// <summary>Egy profil alkalmazásának eredménye (nem végzetes figyelmeztetésekkel).</summary>
public sealed class ApplyResult
{
    public List<string> Warnings { get; } = new();

    public bool HasWarnings => Warnings.Count > 0;
}

/// <summary>
/// Memóriabeli pillanatkép a váltás előtti állapotról: a pontos CCD útvonal/mód tömbök
/// és a logikai (profil) leírás, amely tartalék visszaállításra és a DPI visszaállítására szolgál.
/// </summary>
public sealed class DisplaySnapshot
{
    internal DisplaySnapshot(DISPLAYCONFIG_PATH_INFO[] paths, DISPLAYCONFIG_MODE_INFO[] modes, DisplayProfile profile)
    {
        Paths = paths;
        Modes = modes;
        Profile = profile;
    }

    internal DISPLAYCONFIG_PATH_INFO[] Paths { get; }

    internal DISPLAYCONFIG_MODE_INFO[] Modes { get; }

    public DisplayProfile Profile { get; }

    public DateTime CapturedAt { get; } = DateTime.Now;
}

/// <summary>
/// Kijelzők lekérdezése és beállítása a CCD API-val, DPI skálázás kezelése.
/// </summary>
public sealed class DisplayService
{
    /// <summary>A Windows DPI-lépcsői; a relatív DPI index ebben a tömbben értendő.</summary>
    public static readonly int[] DpiScaleSteps = { 100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500 };

    private const int SettleDelayMs = 300;

    private readonly object _sync = new();

    #region Belső típusok

    private sealed class TargetDescriptor
    {
        public LUID AdapterId;
        public uint TargetId;
        public DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY OutputTechnology;
        public string DevicePath = string.Empty;
        public string FriendlyName = string.Empty;
        public string EdidId = string.Empty;
        public bool IsAvailable;
        public bool IsActive;
        public int ActivePathIndex = -1;
        public readonly List<int> PathIndices = new();

        public string Key => $"{AdapterId}:{TargetId}";
    }

    private sealed class PlannedMonitor
    {
        public PlannedMonitor(MonitorConfig monitor, TargetDescriptor target, int x, int y)
        {
            Monitor = monitor;
            Target = target;
            X = x;
            Y = y;
        }

        public MonitorConfig Monitor { get; }
        public TargetDescriptor Target { get; }
        public int X { get; }
        public int Y { get; }
        public int PathIndex { get; set; } = -1;
    }

    /// <summary>Egy forrás (asztal) és a rá kötött célok (klón módban több monitor).</summary>
    private sealed class SourceGroup
    {
        public readonly List<PlannedMonitor> Members = new();
        public LUID TargetAdapter;
        public LUID SourceAdapter;
        public uint SourceId;
        public int X;
        public int Y;
        public int Width;
        public int Height;
    }

    private readonly record struct DpiInfo(int MinRel, int CurRel, int MaxRel)
    {
        public int RecommendedIndex => Math.Abs(MinRel);

        public int CurrentPercent => PercentFromIndex(RecommendedIndex + CurRel);

        public int RecommendedPercent => PercentFromIndex(RecommendedIndex);
    }

    #endregion

    #region Publikus API

    /// <summary>Kiolvassa a jelenlegi állapotot (aktív és csatlakoztatott, de kikapcsolt monitorok).</summary>
    public DisplayProfile GetCurrentProfile(string profileName = "Jelenlegi állapot")
    {
        lock (_sync)
        {
            var (paths, modes) = Query(QueryDisplayConfigFlags.QDC_ALL_PATHS);
            var targets = BuildTargets(paths);

            var profile = new DisplayProfile { ProfileName = profileName, CreatedAt = DateTime.Now };
            foreach (var target in targets)
            {
                profile.Monitors.Add(DescribeMonitor(target, paths, modes));
            }

            var enabled = profile.Monitors.Where(m => m.IsEnabled).ToList();
            if (enabled.Count > 0 && !enabled.Any(m => m.IsPrimary))
            {
                enabled.OrderBy(m => Math.Abs(m.PositionX) + Math.Abs(m.PositionY)).First().IsPrimary = true;
            }

            profile.Monitors = profile.Monitors
                .OrderByDescending(m => m.IsEnabled)
                .ThenBy(m => m.IsEnabled ? m.PositionX : 0)
                .ThenBy(m => m.IsEnabled ? m.PositionY : 0)
                .ThenBy(m => m.FriendlyName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            return profile;
        }
    }

    /// <summary>Pillanatkép a jelenlegi aktív konfigurációról (failsafe visszaállításhoz).</summary>
    public DisplaySnapshot CaptureSnapshot()
    {
        lock (_sync)
        {
            var (paths, modes) = Query(QueryDisplayConfigFlags.QDC_ONLY_ACTIVE_PATHS);
            var profile = GetCurrentProfile("Visszaállítási pont");
            return new DisplaySnapshot(paths, modes, profile);
        }
    }

    /// <summary>
    /// A profil azon bekapcsolandó monitorai, amelyek jelenleg nincsenek fizikailag csatlakoztatva.
    /// </summary>
    public List<MonitorConfig> GetMissingMonitors(DisplayProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        lock (_sync)
        {
            var (paths, _) = Query(QueryDisplayConfigFlags.QDC_ALL_PATHS);
            var targets = BuildTargets(paths);
            var enabled = profile.Monitors.Where(m => m.IsEnabled).ToList();
            var resolved = ResolveMonitors(enabled, targets);
            return enabled.Where(m => !resolved.TryGetValue(m, out var t) || !t.IsAvailable).ToList();
        }
    }

    /// <summary>
    /// Profil alkalmazása: SetDisplayConfig, majd DPI beállítás az aktív monitorokra.
    /// Ha a SetDisplayConfig sikertelen, a konfiguráció nem változik és <see cref="DisplayConfigException"/> keletkezik.
    /// </summary>
    public ApplyResult ApplyProfile(DisplayProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        lock (_sync)
        {
            var result = new ApplyResult();
            var (allPaths, allModes) = Query(QueryDisplayConfigFlags.QDC_ALL_PATHS);
            var targets = BuildTargets(allPaths);

            var enabled = profile.Monitors.Where(m => m.IsEnabled).ToList();
            if (enabled.Count == 0)
            {
                throw new DisplayConfigException(
                    $"A(z) „{profile.ProfileName}” profilban egyetlen monitor sincs bekapcsolva – legalább egy aktív kijelző szükséges.");
            }

            var resolved = ResolveMonitors(enabled, targets);
            var usable = new List<MonitorConfig>();
            foreach (var monitor in enabled)
            {
                if (!resolved.TryGetValue(monitor, out var target) || !target.IsAvailable)
                {
                    result.Warnings.Add(
                        $"A(z) „{monitor.DisplayName}” monitor ({FormatIdentity(monitor)}) nincs csatlakoztatva, ezért kimaradt az elrendezésből.");
                    continue;
                }

                if (monitor.Width <= 0 || monitor.Height <= 0)
                {
                    throw new DisplayConfigException(
                        $"A(z) „{monitor.DisplayName}” monitor felbontása érvénytelen a profilban ({monitor.Width}x{monitor.Height}).");
                }

                usable.Add(monitor);
            }

            if (usable.Count == 0)
            {
                throw new DisplayConfigException(
                    $"A(z) „{profile.ProfileName}” profil egyetlen bekapcsolandó monitora sincs jelenleg csatlakoztatva, ezért a profil nem alkalmazható.");
            }

            var primary = usable.FirstOrDefault(m => m.IsPrimary);
            if (primary is null)
            {
                primary = usable.OrderBy(m => Math.Abs(m.PositionX) + Math.Abs(m.PositionY)).First();
                result.Warnings.Add(
                    $"A profil elsődleges monitora nem érhető el, ezért „{primary.DisplayName}” lett az elsődleges kijelző.");
            }

            // Az elsődleges monitor mindig (0,0)-ra kerül, a többi ehhez képest tolódik (negatív is lehet).
            var offsetX = primary.PositionX;
            var offsetY = primary.PositionY;
            var planned = usable
                .Select(m => new PlannedMonitor(m, resolved[m], m.PositionX - offsetX, m.PositionY - offsetY))
                .ToList();

            var groups = BuildSourceGroups(planned, allPaths);
            var activeKeys = planned.Select(p => p.Target.Key).ToHashSet();
            var toDisable = targets.Where(t => t.IsAvailable && !activeKeys.Contains(t.Key)).ToList();

            // Fokozatos próbálkozás: (1) teljes konfiguráció a letiltott útvonalakkal együtt,
            // (2) csak aktív útvonalak, (3) frissítési frekvencia megadása nélkül.
            var attempts = new (bool IncludeInactive, bool ExactRefresh)[] { (true, true), (false, true), (false, false) };
            var lastError = ERROR_SUCCESS;
            var applied = false;

            foreach (var attempt in attempts)
            {
                var (paths, modes) = BuildConfiguration(groups, toDisable, allPaths, allModes, attempt.IncludeInactive, attempt.ExactRefresh);

                var error = SetDisplayConfig((uint)paths.Length, paths, (uint)modes.Length, modes,
                    SetDisplayConfigFlags.SDC_VALIDATE |
                    SetDisplayConfigFlags.SDC_USE_SUPPLIED_DISPLAY_CONFIG |
                    SetDisplayConfigFlags.SDC_ALLOW_CHANGES);
                if (error != ERROR_SUCCESS)
                {
                    lastError = error;
                    continue;
                }

                error = SetDisplayConfig((uint)paths.Length, paths, (uint)modes.Length, modes,
                    SetDisplayConfigFlags.SDC_APPLY |
                    SetDisplayConfigFlags.SDC_USE_SUPPLIED_DISPLAY_CONFIG |
                    SetDisplayConfigFlags.SDC_SAVE_TO_DATABASE |
                    SetDisplayConfigFlags.SDC_ALLOW_CHANGES);
                if (error != ERROR_SUCCESS)
                {
                    lastError = error;
                    continue;
                }

                if (!attempt.ExactRefresh)
                {
                    result.Warnings.Add("A frissítési frekvenciát nem sikerült pontosan beállítani; a Windows által választott értékek lettek alkalmazva.");
                }

                applied = true;
                break;
            }

            if (!applied)
            {
                throw new DisplayConfigException(
                    $"A(z) „{profile.ProfileName}” profil alkalmazása sikertelen: {DescribeError(lastError)}", lastError);
            }

            Thread.Sleep(SettleDelayMs);
            ApplyDpiSettings(usable, result.Warnings);
            VerifyResolutions(usable, result.Warnings);
            return result;
        }
    }

    /// <summary>Visszaállítja a pillanatképet. Ha a pontos visszaállítás nem megy, a logikai profil alapján próbálkozik.</summary>
    public ApplyResult RestoreSnapshot(DisplaySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        lock (_sync)
        {
            var result = new ApplyResult();
            var paths = (DISPLAYCONFIG_PATH_INFO[])snapshot.Paths.Clone();
            var modes = (DISPLAYCONFIG_MODE_INFO[])snapshot.Modes.Clone();

            var error = SetDisplayConfig((uint)paths.Length, paths, (uint)modes.Length, modes,
                SetDisplayConfigFlags.SDC_APPLY |
                SetDisplayConfigFlags.SDC_USE_SUPPLIED_DISPLAY_CONFIG |
                SetDisplayConfigFlags.SDC_SAVE_TO_DATABASE |
                SetDisplayConfigFlags.SDC_ALLOW_CHANGES);

            if (error == ERROR_SUCCESS)
            {
                Thread.Sleep(SettleDelayMs);
                ApplyDpiSettings(snapshot.Profile.Monitors, result.Warnings);
                return result;
            }

            result.Warnings.Add($"A pontos pillanatkép visszaállítása nem sikerült ({DescribeError(error)}), visszaállítás a mentett elrendezés alapján.");
            var fallback = ApplyProfile(snapshot.Profile);
            result.Warnings.AddRange(fallback.Warnings);
            return result;
        }
    }

    /// <summary>Vészhelyzeti tartalék: kiterjesztett topológia az összes csatlakoztatott monitorral.</summary>
    public void ApplyExtendTopology()
    {
        lock (_sync)
        {
            var error = SetDisplayConfig(0, null, 0, null,
                SetDisplayConfigFlags.SDC_APPLY | SetDisplayConfigFlags.SDC_TOPOLOGY_EXTEND);
            if (error != ERROR_SUCCESS)
            {
                throw new DisplayConfigException($"A kiterjesztett mód beállítása sikertelen: {DescribeError(error)}", error);
            }
        }
    }

    /// <summary>Igaz, ha a profil elrendezése megegyezik a jelenlegi állapottal.</summary>
    public static bool IsProfileActive(DisplayProfile profile, DisplayProfile current)
    {
        var profileEnabled = profile.Monitors.Where(m => m.IsEnabled).ToList();
        var currentEnabled = current.Monitors.Where(m => m.IsEnabled).ToList();
        if (profileEnabled.Count == 0 || profileEnabled.Count != currentEnabled.Count)
        {
            return false;
        }

        var pPrimary = profileEnabled.FirstOrDefault(m => m.IsPrimary) ?? profileEnabled[0];
        var cPrimary = currentEnabled.FirstOrDefault(m => m.IsPrimary) ?? currentEnabled[0];

        var matches = ResolveGeneric(profileEnabled, currentEnabled, c => c.DevicePath, c => c.EdidId, c => c.FriendlyName);
        foreach (var pm in profileEnabled)
        {
            if (!matches.TryGetValue(pm, out var cm))
            {
                return false;
            }

            if (pm.Width != cm.Width || pm.Height != cm.Height ||
                pm.PositionX - pPrimary.PositionX != cm.PositionX - cPrimary.PositionX ||
                pm.PositionY - pPrimary.PositionY != cm.PositionY - cPrimary.PositionY ||
                pm.IsPrimary != cm.IsPrimary ||
                NormalizeDegrees(pm.Rotation) != NormalizeDegrees(cm.Rotation) ||
                (pm.DpiScalePercent > 0 && cm.DpiScalePercent > 0 && pm.DpiScalePercent != cm.DpiScalePercent))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Megkeresi a <paramref name="monitor"/>-nak megfelelő monitort a jelöltek között (eszköz-útvonal, majd EDID alapján).</summary>
    public static MonitorConfig? FindMatchingMonitor(MonitorConfig monitor, IEnumerable<MonitorConfig> candidates)
    {
        var matches = ResolveGeneric(new[] { monitor }, candidates.ToList(), c => c.DevicePath, c => c.EdidId, c => c.FriendlyName);
        return matches.TryGetValue(monitor, out var match) ? match : null;
    }

    public static string DescribeError(int errorCode)
    {
        var text = errorCode switch
        {
            ERROR_INVALID_PARAMETER => "érvénytelen paraméter – a kért elrendezést a videokártya/illesztőprogram nem támogatja (pl. átfedő vagy nem összefüggő monitorok, nem támogatott felbontás, túl sok egyidejű kijelző)",
            ERROR_NOT_SUPPORTED => "a művelet nem támogatott (WDDM illesztőprogram szükséges)",
            ERROR_ACCESS_DENIED => "hozzáférés megtagadva (pl. távoli asztali munkamenet, zárolt képernyő vagy UAC asztal)",
            ERROR_GEN_FAILURE => "általános hiba a videó-illesztőprogramban",
            ERROR_BAD_CONFIGURATION => "a konfiguráció érvénytelen",
            ERROR_INSUFFICIENT_BUFFER => "elégtelen puffer (a konfiguráció közben megváltozott)",
            _ => new Win32Exception(errorCode).Message,
        };
        return $"{text} [hibakód: {errorCode}]";
    }

    public static int NearestDpiPercent(int percent) => DpiScaleSteps[NearestDpiIndex(percent)];

    #endregion

    #region Lekérdezés

    private static (DISPLAYCONFIG_PATH_INFO[] Paths, DISPLAYCONFIG_MODE_INFO[] Modes) Query(QueryDisplayConfigFlags flags)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var error = GetDisplayConfigBufferSizes(flags, out var numPaths, out var numModes);
            if (error != ERROR_SUCCESS)
            {
                throw new DisplayConfigException($"GetDisplayConfigBufferSizes sikertelen: {DescribeError(error)}", error);
            }

            var paths = new DISPLAYCONFIG_PATH_INFO[numPaths];
            var modes = new DISPLAYCONFIG_MODE_INFO[numModes];
            error = QueryDisplayConfig(flags, ref numPaths, paths, ref numModes, modes, IntPtr.Zero);

            if (error == ERROR_INSUFFICIENT_BUFFER)
            {
                // A konfiguráció a két hívás között megváltozott – újrapróbálkozás.
                continue;
            }

            if (error != ERROR_SUCCESS)
            {
                throw new DisplayConfigException($"QueryDisplayConfig sikertelen: {DescribeError(error)}", error);
            }

            Array.Resize(ref paths, (int)numPaths);
            Array.Resize(ref modes, (int)numModes);
            return (paths, modes);
        }

        throw new DisplayConfigException("A kijelző-konfiguráció lekérdezése ismételten sikertelen (a konfiguráció folyamatosan változik).",
            ERROR_INSUFFICIENT_BUFFER);
    }

    private static List<TargetDescriptor> BuildTargets(DISPLAYCONFIG_PATH_INFO[] paths)
    {
        var map = new Dictionary<(uint, int, uint), TargetDescriptor>();
        var order = new List<TargetDescriptor>();

        for (var i = 0; i < paths.Length; i++)
        {
            var targetInfo = paths[i].targetInfo;
            var key = (targetInfo.adapterId.LowPart, targetInfo.adapterId.HighPart, targetInfo.id);
            if (!map.TryGetValue(key, out var descriptor))
            {
                descriptor = new TargetDescriptor
                {
                    AdapterId = targetInfo.adapterId,
                    TargetId = targetInfo.id,
                    OutputTechnology = targetInfo.outputTechnology,
                };
                map[key] = descriptor;
                order.Add(descriptor);
            }

            descriptor.PathIndices.Add(i);
            if (targetInfo.targetAvailable != 0)
            {
                descriptor.IsAvailable = true;
            }

            if ((paths[i].flags & DISPLAYCONFIG_PATH_ACTIVE) != 0 && descriptor.ActivePathIndex < 0)
            {
                descriptor.IsActive = true;
                descriptor.ActivePathIndex = i;
            }
        }

        var result = order.Where(d => d.IsAvailable || d.IsActive).ToList();
        foreach (var descriptor in result)
        {
            FillTargetName(descriptor);
        }

        return result;
    }

    private static void FillTargetName(TargetDescriptor descriptor)
    {
        var packet = new DISPLAYCONFIG_TARGET_DEVICE_NAME
        {
            header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                size = (uint)Marshal.SizeOf<DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                adapterId = descriptor.AdapterId,
                id = descriptor.TargetId,
            },
            monitorFriendlyDeviceName = string.Empty,
            monitorDevicePath = string.Empty,
        };

        var error = DisplayConfigGetDeviceInfo(ref packet);
        if (error == ERROR_SUCCESS)
        {
            descriptor.DevicePath = packet.monitorDevicePath ?? string.Empty;
            descriptor.FriendlyName = packet.monitorFriendlyDeviceName ?? string.Empty;
            if ((packet.flags & DISPLAYCONFIG_TARGET_NAME_FLAG_EDID_IDS_VALID) != 0)
            {
                descriptor.EdidId = FormatEdidId(packet.edidManufactureId, packet.edidProductCodeId);
            }
        }

        if (string.IsNullOrWhiteSpace(descriptor.FriendlyName))
        {
            descriptor.FriendlyName = descriptor.OutputTechnology is DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY.DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INTERNAL
                or DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY.DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DISPLAYPORT_EMBEDDED
                or DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY.DISPLAYCONFIG_OUTPUT_TECHNOLOGY_LVDS
                ? "Beépített kijelző"
                : $"Kijelző #{descriptor.TargetId}";
        }

        if (string.IsNullOrWhiteSpace(descriptor.DevicePath))
        {
            // Végső tartalék azonosító, ha a meghajtó nem ad eszköz-útvonalat.
            descriptor.DevicePath = $"TARGET:{descriptor.AdapterId}:{descriptor.TargetId}";
        }
    }

    /// <summary>EDID gyártókód (3 betűs PnP ID, big-endian tárolva) + termékkód hexában, pl. "DEL41A8".</summary>
    private static string FormatEdidId(ushort manufacturer, ushort product)
    {
        var value = ((manufacturer & 0xFF) << 8) | (manufacturer >> 8);
        var c1 = (char)('A' - 1 + ((value >> 10) & 0x1F));
        var c2 = (char)('A' - 1 + ((value >> 5) & 0x1F));
        var c3 = (char)('A' - 1 + (value & 0x1F));

        return char.IsAsciiLetterUpper(c1) && char.IsAsciiLetterUpper(c2) && char.IsAsciiLetterUpper(c3)
            ? $"{c1}{c2}{c3}{product:X4}"
            : $"{manufacturer:X4}{product:X4}";
    }

    private static MonitorConfig DescribeMonitor(TargetDescriptor target, DISPLAYCONFIG_PATH_INFO[] paths, DISPLAYCONFIG_MODE_INFO[] modes)
    {
        var monitor = new MonitorConfig
        {
            DevicePath = target.DevicePath,
            FriendlyName = target.FriendlyName,
            EdidId = target.EdidId,
            IsEnabled = target.IsActive,
            DpiScalePercent = 100,
        };

        if (target.IsActive)
        {
            var path = paths[target.ActivePathIndex];
            if (TryGetMode(modes, path.sourceInfo.modeInfoIdx, DISPLAYCONFIG_MODE_INFO_TYPE.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE, out var source))
            {
                monitor.PositionX = source.sourceMode.position.x;
                monitor.PositionY = source.sourceMode.position.y;
                monitor.Width = (int)source.sourceMode.width;
                monitor.Height = (int)source.sourceMode.height;
            }

            double refresh = 0;
            if (TryGetMode(modes, path.targetInfo.modeInfoIdx, DISPLAYCONFIG_MODE_INFO_TYPE.DISPLAYCONFIG_MODE_INFO_TYPE_TARGET, out var targetMode))
            {
                refresh = ToHz(targetMode.targetMode.targetVideoSignalInfo.vSyncFreq);
            }

            monitor.RefreshRate = refresh > 0 ? refresh : ToHz(path.targetInfo.refreshRate);
            monitor.Rotation = ToDegrees(path.targetInfo.rotation);
            monitor.IsPrimary = monitor.PositionX == 0 && monitor.PositionY == 0;

            if (TryGetDpiInfo(path.sourceInfo.adapterId, path.sourceInfo.id, out var dpi))
            {
                monitor.DpiScalePercent = dpi.CurrentPercent;
            }
        }
        else if (TryGetPreferredMode(target.AdapterId, target.TargetId, out var width, out var height, out var hz))
        {
            monitor.Width = width;
            monitor.Height = height;
            monitor.RefreshRate = hz;
        }

        return monitor;
    }

    private static bool TryGetMode(DISPLAYCONFIG_MODE_INFO[] modes, uint index, DISPLAYCONFIG_MODE_INFO_TYPE type, out DISPLAYCONFIG_MODE_INFO mode)
    {
        if (index != DISPLAYCONFIG_PATH_MODE_IDX_INVALID && index < modes.Length && modes[index].infoType == type)
        {
            mode = modes[index];
            return true;
        }

        mode = default;
        return false;
    }

    private static bool TryGetPreferredMode(LUID adapterId, uint targetId, out int width, out int height, out double refreshHz)
    {
        var packet = new DISPLAYCONFIG_TARGET_PREFERRED_MODE
        {
            header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_PREFERRED_MODE,
                size = (uint)Marshal.SizeOf<DISPLAYCONFIG_TARGET_PREFERRED_MODE>(),
                adapterId = adapterId,
                id = targetId,
            },
        };

        if (DisplayConfigGetDeviceInfo(ref packet) == ERROR_SUCCESS && packet.width > 0 && packet.height > 0)
        {
            width = (int)packet.width;
            height = (int)packet.height;
            refreshHz = ToHz(packet.targetMode.targetVideoSignalInfo.vSyncFreq);
            return true;
        }

        width = height = 0;
        refreshHz = 0;
        return false;
    }

    #endregion

    #region Monitor-azonosítás

    private static Dictionary<MonitorConfig, TargetDescriptor> ResolveMonitors(IReadOnlyList<MonitorConfig> monitors, List<TargetDescriptor> targets) =>
        ResolveGeneric(monitors, targets, t => t.DevicePath, t => t.EdidId, t => t.FriendlyName);

    /// <summary>
    /// Párosítás: (1) pontos eszköz-útvonal, (2) egyedi EDID + név, (3) egyedi EDID,
    /// (4) azonos EDID-csoportok sorrendi párosítása, ha a darabszám egyezik.
    /// Egy jelölt legfeljebb egy monitorhoz rendelhető.
    /// </summary>
    private static Dictionary<MonitorConfig, T> ResolveGeneric<T>(
        IReadOnlyList<MonitorConfig> monitors,
        IReadOnlyList<T> candidates,
        Func<T, string> devicePath,
        Func<T, string> edidId,
        Func<T, string> friendlyName)
        where T : class
    {
        var result = new Dictionary<MonitorConfig, T>();
        var used = new HashSet<T>(ReferenceEqualityComparer.Instance);

        static bool Eq(string? a, string? b) =>
            !string.IsNullOrEmpty(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        void Assign(MonitorConfig m, T c)
        {
            result[m] = c;
            used.Add(c);
        }

        foreach (var m in monitors)
        {
            var match = candidates.FirstOrDefault(c => !used.Contains(c) && Eq(m.DevicePath, devicePath(c)));
            if (match is not null)
            {
                Assign(m, match);
            }
        }

        foreach (var m in monitors.Where(m => !result.ContainsKey(m) && !string.IsNullOrEmpty(m.EdidId)))
        {
            var list = candidates.Where(c => !used.Contains(c) && Eq(m.EdidId, edidId(c)) && Eq(m.FriendlyName, friendlyName(c))).ToList();
            if (list.Count == 1)
            {
                Assign(m, list[0]);
            }
        }

        foreach (var m in monitors.Where(m => !result.ContainsKey(m) && !string.IsNullOrEmpty(m.EdidId)))
        {
            var list = candidates.Where(c => !used.Contains(c) && Eq(m.EdidId, edidId(c))).ToList();
            if (list.Count == 1)
            {
                Assign(m, list[0]);
            }
        }

        var remainingGroups = monitors
            .Where(m => !result.ContainsKey(m) && !string.IsNullOrEmpty(m.EdidId))
            .GroupBy(m => m.EdidId, StringComparer.OrdinalIgnoreCase);
        foreach (var group in remainingGroups)
        {
            var pending = group.ToList();
            var free = candidates.Where(c => !used.Contains(c) && Eq(group.Key, edidId(c))).ToList();
            if (pending.Count == free.Count)
            {
                for (var i = 0; i < pending.Count; i++)
                {
                    Assign(pending[i], free[i]);
                }
            }
        }

        return result;
    }

    private static string FormatIdentity(MonitorConfig monitor) =>
        string.IsNullOrEmpty(monitor.EdidId) ? monitor.DevicePath : $"EDID: {monitor.EdidId}";

    #endregion

    #region Konfiguráció összeállítása

    private static List<SourceGroup> BuildSourceGroups(List<PlannedMonitor> planned, DISPLAYCONFIG_PATH_INFO[] allPaths)
    {
        // Azonos pozíciójú és méretű monitorok ugyanazon az adapteren = klón csoport (egy forrás).
        var groups = new List<SourceGroup>();
        foreach (var p in planned)
        {
            var group = groups.FirstOrDefault(g =>
                g.X == p.X && g.Y == p.Y && g.Width == p.Monitor.Width && g.Height == p.Monitor.Height &&
                g.TargetAdapter.Equals(p.Target.AdapterId));
            if (group is null)
            {
                group = new SourceGroup
                {
                    TargetAdapter = p.Target.AdapterId,
                    X = p.X,
                    Y = p.Y,
                    Width = p.Monitor.Width,
                    Height = p.Monitor.Height,
                };
                groups.Add(group);
            }

            group.Members.Add(p);
        }

        var used = new HashSet<(uint, int, uint)>();
        foreach (var group in groups.OrderByDescending(g => g.Members.Any(m => m.Target.IsActive)))
        {
            HashSet<(uint, int, uint)>? candidates = null;
            foreach (var member in group.Members)
            {
                var sources = member.Target.PathIndices
                    .Select(i => allPaths[i].sourceInfo)
                    .Select(s => (s.adapterId.LowPart, s.adapterId.HighPart, s.id))
                    .ToHashSet();
                if (candidates is null)
                {
                    candidates = sources;
                }
                else
                {
                    candidates.IntersectWith(sources);
                }
            }

            candidates ??= new HashSet<(uint, int, uint)>();
            candidates.ExceptWith(used);

            (uint, int, uint)? chosen = null;
            foreach (var member in group.Members.Where(m => m.Target.IsActive))
            {
                var s = allPaths[member.Target.ActivePathIndex].sourceInfo;
                var key = (s.adapterId.LowPart, s.adapterId.HighPart, s.id);
                if (candidates.Contains(key))
                {
                    chosen = key;
                    break;
                }
            }

            if (chosen is null && candidates.Count > 0)
            {
                chosen = candidates.OrderBy(c => c.Item3).First();
            }

            if (chosen is null)
            {
                var names = string.Join(", ", group.Members.Select(m => $"„{m.Monitor.DisplayName}”"));
                throw new DisplayConfigException(
                    $"Nem található szabad videoforrás a(z) {names} monitor számára. Valószínűleg a videokártya nem képes ennyi kijelzőt egyszerre meghajtani, vagy a klónozott monitorok különböző videokártyán vannak.");
            }

            used.Add(chosen.Value);
            var (low, high, id) = chosen.Value;
            group.SourceAdapter = new LUID { LowPart = low, HighPart = high };
            group.SourceId = id;

            foreach (var member in group.Members)
            {
                member.PathIndex = member.Target.PathIndices.First(i =>
                    allPaths[i].sourceInfo.id == id && allPaths[i].sourceInfo.adapterId.Equals(group.SourceAdapter));
            }
        }

        return groups;
    }

    private static (DISPLAYCONFIG_PATH_INFO[] Paths, DISPLAYCONFIG_MODE_INFO[] Modes) BuildConfiguration(
        List<SourceGroup> groups,
        List<TargetDescriptor> toDisable,
        DISPLAYCONFIG_PATH_INFO[] allPaths,
        DISPLAYCONFIG_MODE_INFO[] allModes,
        bool includeInactive,
        bool exactRefresh)
    {
        var paths = new List<DISPLAYCONFIG_PATH_INFO>();
        var modes = new List<DISPLAYCONFIG_MODE_INFO>();

        foreach (var group in groups)
        {
            var sourceModeIndex = (uint)modes.Count;
            modes.Add(new DISPLAYCONFIG_MODE_INFO
            {
                infoType = DISPLAYCONFIG_MODE_INFO_TYPE.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE,
                id = group.SourceId,
                adapterId = group.SourceAdapter,
                sourceMode = new DISPLAYCONFIG_SOURCE_MODE
                {
                    width = (uint)group.Width,
                    height = (uint)group.Height,
                    pixelFormat = DISPLAYCONFIG_PIXELFORMAT.DISPLAYCONFIG_PIXELFORMAT_32BPP,
                    position = new POINTL { x = group.X, y = group.Y },
                },
            });

            foreach (var member in group.Members)
            {
                var path = allPaths[member.PathIndex];
                path.flags = DISPLAYCONFIG_PATH_ACTIVE;
                path.sourceInfo.modeInfoIdx = sourceModeIndex;
                path.sourceInfo.statusFlags = 0;
                path.targetInfo.statusFlags = 0;
                path.targetInfo.rotation = FromDegrees(member.Monitor.Rotation);
                if (path.targetInfo.scaling == 0)
                {
                    path.targetInfo.scaling = DISPLAYCONFIG_SCALING.DISPLAYCONFIG_SCALING_PREFERRED;
                }

                if (TryGetReusableTargetMode(member, allPaths, allModes, out var targetMode))
                {
                    // A jelenlegi célmód pontosan megfelel – újrahasznosítjuk (pontos frissítési frekvencia).
                    path.targetInfo.modeInfoIdx = (uint)modes.Count;
                    modes.Add(targetMode);
                }
                else
                {
                    // Célmód nélkül: a Windows választ (SDC_ALLOW_CHANGES), a kért frekvenciát a path-ban adjuk meg.
                    path.targetInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                    path.targetInfo.refreshRate = exactRefresh && member.Monitor.RefreshRate > 0
                        ? ToRational(member.Monitor.RefreshRate)
                        : default;
                    path.targetInfo.scanLineOrdering = DISPLAYCONFIG_SCANLINE_ORDERING.DISPLAYCONFIG_SCANLINE_ORDERING_UNSPECIFIED;
                }

                paths.Add(path);
            }
        }

        if (includeInactive)
        {
            foreach (var target in toDisable)
            {
                var index = target.ActivePathIndex >= 0 ? target.ActivePathIndex : target.PathIndices[0];
                var path = allPaths[index];
                path.flags &= ~DISPLAYCONFIG_PATH_ACTIVE;
                path.sourceInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                path.targetInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                path.sourceInfo.statusFlags = 0;
                path.targetInfo.statusFlags = 0;
                paths.Add(path);
            }
        }

        return (paths.ToArray(), modes.ToArray());
    }

    private static bool TryGetReusableTargetMode(
        PlannedMonitor member,
        DISPLAYCONFIG_PATH_INFO[] allPaths,
        DISPLAYCONFIG_MODE_INFO[] allModes,
        out DISPLAYCONFIG_MODE_INFO targetMode)
    {
        targetMode = default;
        var target = member.Target;
        if (!target.IsActive)
        {
            return false;
        }

        var current = allPaths[target.ActivePathIndex];
        if (!TryGetMode(allModes, current.targetInfo.modeInfoIdx, DISPLAYCONFIG_MODE_INFO_TYPE.DISPLAYCONFIG_MODE_INFO_TYPE_TARGET, out var mode) ||
            !TryGetMode(allModes, current.sourceInfo.modeInfoIdx, DISPLAYCONFIG_MODE_INFO_TYPE.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE, out var source))
        {
            return false;
        }

        if (source.sourceMode.width != member.Monitor.Width ||
            source.sourceMode.height != member.Monitor.Height ||
            ToDegrees(current.targetInfo.rotation) != NormalizeDegrees(member.Monitor.Rotation))
        {
            return false;
        }

        var hz = ToHz(mode.targetMode.targetVideoSignalInfo.vSyncFreq);
        if (member.Monitor.RefreshRate > 0 && Math.Abs(hz - member.Monitor.RefreshRate) > 0.5)
        {
            return false;
        }

        targetMode = mode;
        return true;
    }

    private void VerifyResolutions(List<MonitorConfig> monitors, List<string> warnings)
    {
        try
        {
            var current = GetCurrentProfile();
            foreach (var monitor in monitors)
            {
                var actual = FindMatchingMonitor(monitor, current.Monitors);
                if (actual is null || !actual.IsEnabled)
                {
                    warnings.Add($"A(z) „{monitor.DisplayName}” monitor nem kapcsolt be.");
                }
                else if (actual.Width != monitor.Width || actual.Height != monitor.Height)
                {
                    warnings.Add($"A(z) „{monitor.DisplayName}” felbontása {actual.ResolutionText} lett a kért {monitor.ResolutionText} helyett.");
                }
            }
        }
        catch (DisplayConfigException ex)
        {
            warnings.Add($"Az új állapot ellenőrzése sikertelen: {ex.Message}");
        }
    }

    #endregion

    #region DPI

    private void ApplyDpiSettings(IEnumerable<MonitorConfig> monitors, List<string> warnings)
    {
        DISPLAYCONFIG_PATH_INFO[] paths;
        try
        {
            (paths, _) = Query(QueryDisplayConfigFlags.QDC_ONLY_ACTIVE_PATHS);
        }
        catch (DisplayConfigException ex)
        {
            warnings.Add($"A DPI beállítás kimaradt, mert az aktív kijelzők nem kérdezhetők le: {ex.Message}");
            return;
        }

        var targets = BuildTargets(paths);
        var list = monitors.Where(m => m.IsEnabled && m.DpiScalePercent > 0).ToList();
        var resolved = ResolveMonitors(list, targets);

        foreach (var monitor in list)
        {
            if (!resolved.TryGetValue(monitor, out var target) || !target.IsActive)
            {
                continue;
            }

            var source = paths[target.ActivePathIndex].sourceInfo;
            SetDpiScale(source.adapterId, source.id, monitor.DpiScalePercent, monitor.DisplayName, warnings);
        }
    }

    private static void SetDpiScale(LUID adapterId, uint sourceId, int percent, string monitorName, List<string> warnings)
    {
        if (!TryGetDpiInfo(adapterId, sourceId, out var info))
        {
            warnings.Add($"A(z) „{monitorName}” DPI nagyítása nem olvasható ki, a beállítás kimaradt.");
            return;
        }

        var desiredIndex = NearestDpiIndex(percent);
        var relative = desiredIndex - info.RecommendedIndex;
        if (relative < info.MinRel || relative > info.MaxRel)
        {
            var clamped = Math.Clamp(relative, info.MinRel, info.MaxRel);
            warnings.Add(
                $"A(z) „{monitorName}” nem támogatja a(z) {percent}% nagyítást, helyette {PercentFromIndex(info.RecommendedIndex + clamped)}% lett beállítva.");
            relative = clamped;
        }

        if (relative == info.CurRel)
        {
            return;
        }

        var packet = new DISPLAYCONFIG_SOURCE_DPI_SCALE_SET
        {
            header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_SET_DPI_SCALE,
                size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DPI_SCALE_SET>(),
                adapterId = adapterId,
                id = sourceId,
            },
            scaleRel = relative,
        };

        var error = DisplayConfigSetDeviceInfo(ref packet);
        if (error != ERROR_SUCCESS)
        {
            warnings.Add($"A(z) „{monitorName}” DPI nagyításának beállítása ({percent}%) sikertelen: {DescribeError(error)}");
        }
    }

    private static bool TryGetDpiInfo(LUID adapterId, uint sourceId, out DpiInfo info)
    {
        var packet = new DISPLAYCONFIG_SOURCE_DPI_SCALE_GET
        {
            header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_DPI_SCALE,
                size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DPI_SCALE_GET>(),
                adapterId = adapterId,
                id = sourceId,
            },
        };

        if (DisplayConfigGetDeviceInfo(ref packet) != ERROR_SUCCESS)
        {
            info = default;
            return false;
        }

        // Védekezés a furcsa meghajtói értékek ellen.
        var min = Math.Min(packet.minScaleRel, 0);
        var max = Math.Max(packet.maxScaleRel, 0);
        var cur = Math.Clamp(packet.curScaleRel, min, max);
        info = new DpiInfo(min, cur, max);
        return true;
    }

    private static int PercentFromIndex(int index) => DpiScaleSteps[Math.Clamp(index, 0, DpiScaleSteps.Length - 1)];

    private static int NearestDpiIndex(int percent)
    {
        var best = 0;
        for (var i = 1; i < DpiScaleSteps.Length; i++)
        {
            if (Math.Abs(DpiScaleSteps[i] - percent) < Math.Abs(DpiScaleSteps[best] - percent))
            {
                best = i;
            }
        }

        return best;
    }

    #endregion

    #region Konverziók

    private static double ToHz(DISPLAYCONFIG_RATIONAL rational) =>
        rational.Denominator == 0 ? 0 : Math.Round(rational.Numerator / (double)rational.Denominator, 2);

    private static DISPLAYCONFIG_RATIONAL ToRational(double hz)
    {
        var rounded = Math.Round(hz);
        return Math.Abs(hz - rounded) < 0.01
            ? new DISPLAYCONFIG_RATIONAL { Numerator = (uint)rounded, Denominator = 1 }
            : new DISPLAYCONFIG_RATIONAL { Numerator = (uint)Math.Round(hz * 1000), Denominator = 1000 };
    }

    private static int NormalizeDegrees(int degrees)
    {
        var normalized = ((degrees % 360) + 360) % 360;
        return (int)(Math.Round(normalized / 90.0) * 90) % 360;
    }

    private static int ToDegrees(DISPLAYCONFIG_ROTATION rotation) => rotation switch
    {
        DISPLAYCONFIG_ROTATION.DISPLAYCONFIG_ROTATION_ROTATE90 => 90,
        DISPLAYCONFIG_ROTATION.DISPLAYCONFIG_ROTATION_ROTATE180 => 180,
        DISPLAYCONFIG_ROTATION.DISPLAYCONFIG_ROTATION_ROTATE270 => 270,
        _ => 0,
    };

    private static DISPLAYCONFIG_ROTATION FromDegrees(int degrees) => NormalizeDegrees(degrees) switch
    {
        90 => DISPLAYCONFIG_ROTATION.DISPLAYCONFIG_ROTATION_ROTATE90,
        180 => DISPLAYCONFIG_ROTATION.DISPLAYCONFIG_ROTATION_ROTATE180,
        270 => DISPLAYCONFIG_ROTATION.DISPLAYCONFIG_ROTATION_ROTATE270,
        _ => DISPLAYCONFIG_ROTATION.DISPLAYCONFIG_ROTATION_IDENTITY,
    };

    #endregion
}
