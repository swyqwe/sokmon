using System.Drawing.Drawing2D;
using MonitorProfileSwitcher.Forms;
using MonitorProfileSwitcher.Models;
using MonitorProfileSwitcher.Native;
using MonitorProfileSwitcher.Services;

namespace MonitorProfileSwitcher;

/// <summary>
/// A tálcaikonos alkalmazás-kontextus: helyi menü, ablakok megnyitása és a
/// profilváltás teljes folyamata (pillanatkép → alkalmazás → failsafe visszaszámláló).
/// </summary>
internal sealed class TrayApplicationContext : ApplicationContext
{
    private const int FailsafeSeconds = 15;

    private static Icon? _appIcon;

    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ProfileRepository _repository;
    private readonly DisplayService _displayService;
    private MainForm? _mainForm;
    private bool _switchInProgress;
    private bool _disposed;

    public TrayApplicationContext()
    {
        _repository = new ProfileRepository();
        _displayService = new DisplayService();
        ThemeManager.Initialize(_repository);

        _menu = new ContextMenuStrip { ShowCheckMargin = true, ShowImageMargin = false };
        _menu.Opening += (_, _) => RebuildMenu();

        _notifyIcon = new NotifyIcon
        {
            Icon = AppIcon,
            Text = "Monitor profilkezelő",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _notifyIcon.MouseClick += OnNotifyIconMouseClick;

        RebuildMenu();
        _notifyIcon.ShowBalloonTip(2500, "Monitor profilkezelő",
            "Az alkalmazás a háttérben fut. Bal klikk: kezelőfelület, jobb klikk: profilok.", ToolTipIcon.Info);
    }

    /// <summary>Profilok mentése/átnevezése/törlése után.</summary>
    public event EventHandler? ProfilesChanged;

    /// <summary>Sikeres vagy visszavont profilváltás után.</summary>
    public event EventHandler? DisplayConfigurationChanged;

    public static Icon AppIcon => _appIcon ??= CreateAppIcon();

    public bool IsSwitchInProgress => _switchInProgress;

    #region Ablakok

    public void ShowMainForm()
    {
        if (_mainForm is null || _mainForm.IsDisposed)
        {
            _mainForm = new MainForm(this, _repository, _displayService);
            _mainForm.FormClosed += (_, _) => _mainForm = null;
        }

        _mainForm.Show();
        if (_mainForm.WindowState == FormWindowState.Minimized)
        {
            _mainForm.WindowState = FormWindowState.Normal;
        }

        _mainForm.Activate();
        _mainForm.BringToFront();
    }

    /// <summary>Az aktuális elrendezés mentése új (vagy felülírt) profilba. Visszaadja a mentett profil nevét.</summary>
    public string? SaveCurrentLayout(IWin32Window? owner)
    {
        var suggested = $"Profil {DateTime.Now:yyyy-MM-dd HH.mm}";
        using var dialog = new SaveProfileDialog("Aktuális elrendezés mentése", "Az új profil neve:", suggested);
        if (owner is null)
        {
            dialog.TopMost = true;
            dialog.StartPosition = FormStartPosition.CenterScreen;
        }

        if (dialog.ShowDialog(owner) != DialogResult.OK)
        {
            return null;
        }

        var name = dialog.ProfileName;
        try
        {
            if (_repository.Exists(name) &&
                MessageHelper.Ask(owner, $"Már létezik „{name}” nevű profil.\n\nFelülírja a jelenlegi elrendezéssel?",
                    MessageBoxIcon.Warning) != DialogResult.Yes)
            {
                return null;
            }

            var profile = _displayService.GetCurrentProfile(name);
            profile.CreatedAt = DateTime.Now;
            _repository.Save(profile, overwrite: true);
            _repository.LastActiveProfileName = name;

            ProfilesChanged?.Invoke(this, EventArgs.Empty);
            _notifyIcon.ShowBalloonTip(2000, "Profil mentve",
                $"„{name}” – {profile.EnabledCount} aktív / {profile.Monitors.Count} monitor.", ToolTipIcon.Info);
            return name;
        }
        catch (DisplayConfigException ex)
        {
            MessageHelper.Error(owner, $"A jelenlegi kijelző-konfiguráció nem olvasható ki:\n\n{ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            MessageHelper.Error(owner, $"A profil mentése sikertelen:\n\n{ex.Message}");
        }

        return null;
    }

    public void NotifyProfilesChanged() => ProfilesChanged?.Invoke(this, EventArgs.Empty);

    #endregion

    #region Profilváltás

    /// <summary>
    /// Profil aktiválása failsafe védelemmel. Igazat ad vissza, ha a felhasználó megtartotta az új beállításokat.
    /// </summary>
    public async Task<bool> ActivateProfileAsync(DisplayProfile profile, IWin32Window? owner)
    {
        if (_switchInProgress)
        {
            MessageHelper.Info(owner, "Egy profilváltás már folyamatban van.");
            return false;
        }

        _switchInProgress = true;
        try
        {
            // 1. Hiányzó monitorok ellenőrzése
            List<MonitorConfig> missing;
            try
            {
                missing = await Task.Run(() => _displayService.GetMissingMonitors(profile));
            }
            catch (DisplayConfigException ex)
            {
                MessageHelper.Error(owner, $"A csatlakoztatott monitorok nem kérdezhetők le:\n\n{ex.Message}");
                return false;
            }

            if (missing.Count > 0)
            {
                var list = string.Join(Environment.NewLine, missing.Select(m =>
                    $"  • {m.DisplayName} ({(string.IsNullOrEmpty(m.EdidId) ? "nincs EDID" : m.EdidId)}, {m.ResolutionText})"));

                if (missing.Count >= profile.EnabledCount)
                {
                    MessageHelper.Error(owner,
                        $"A(z) „{profile.ProfileName}” profil egyik bekapcsolandó monitora sincs csatlakoztatva:\n\n{list}\n\nA profil nem alkalmazható.");
                    return false;
                }

                if (MessageHelper.Ask(owner,
                        $"A(z) „{profile.ProfileName}” profil alábbi monitorai jelenleg nincsenek fizikailag csatlakoztatva:\n\n{list}\n\nAlkalmazza a profilt a hiányzó monitorok nélkül?",
                        MessageBoxIcon.Warning) != DialogResult.Yes)
                {
                    return false;
                }
            }

            // 2. Pillanatkép a váltás előtti állapotról
            DisplaySnapshot snapshot;
            try
            {
                snapshot = await Task.Run(_displayService.CaptureSnapshot);
            }
            catch (DisplayConfigException ex)
            {
                MessageHelper.Error(owner,
                    $"Nem sikerült pillanatképet készíteni a jelenlegi állapotról, ezért a váltás biztonsági okból megszakadt.\n\n{ex.Message}");
                return false;
            }

            // 3. Profil alkalmazása
            ApplyResult result;
            try
            {
                result = await Task.Run(() => _displayService.ApplyProfile(profile));
            }
            catch (DisplayConfigException ex)
            {
                // A SetDisplayConfig hibája esetén a konfiguráció nem változott.
                MessageHelper.Error(owner, ex.Message);
                return false;
            }
            catch (Exception ex)
            {
                MessageHelper.Error(owner, $"Váratlan hiba a profil alkalmazása közben:\n\n{ex.Message}\n\nAz előző állapot visszaállítása következik.");
                await RevertAsync(snapshot, owner);
                return false;
            }

            // 4. Failsafe visszaszámláló
            bool keep;
            using (var failsafe = new FailsafeForm(profile.ProfileName, result.Warnings, FailsafeSeconds))
            {
                keep = failsafe.ShowDialog() == DialogResult.OK;
            }

            if (keep)
            {
                _repository.LastActiveProfileName = profile.ProfileName;
                _notifyIcon.ShowBalloonTip(2000, "Profil aktiválva", $"„{profile.ProfileName}”", ToolTipIcon.Info);
            }
            else
            {
                await RevertAsync(snapshot, owner);
            }

            return keep;
        }
        finally
        {
            _switchInProgress = false;
            DisplayConfigurationChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task RevertAsync(DisplaySnapshot snapshot, IWin32Window? owner)
    {
        try
        {
            var result = await Task.Run(() => _displayService.RestoreSnapshot(snapshot));
            _notifyIcon.ShowBalloonTip(2000, "Visszaállítva", "Az előző képernyőbeállítások visszaállítva.", ToolTipIcon.Info);
            if (result.HasWarnings)
            {
                MessageHelper.Warn(owner, "A visszaállítás figyelmeztetésekkel fejeződött be:\n\n• " + string.Join("\n• ", result.Warnings));
            }
        }
        catch (Exception restoreError)
        {
            try
            {
                await Task.Run(_displayService.ApplyExtendTopology);
                MessageHelper.Error(owner,
                    $"Az előző állapot visszaállítása nem sikerült:\n\n{restoreError.Message}\n\nVészmegoldásként minden csatlakoztatott monitor kiterjesztett módban lett bekapcsolva.");
            }
            catch (Exception extendError)
            {
                MessageHelper.Error(owner,
                    $"Az előző állapot visszaállítása nem sikerült:\n\n{restoreError.Message}\n\nA kiterjesztett mód sem állítható be: {extendError.Message}\n\nHasználja a Win+P billentyűkombinációt a kijelzők kezeléséhez.");
            }
        }
    }

    /// <summary>A jelenleg aktív profil neve: amelyik egyezik az élő állapottal, ennek hiányában az utoljára betöltött.</summary>
    public string? DetermineActiveProfileName(IReadOnlyList<DisplayProfile> profiles, DisplayProfile? current)
    {
        if (current is not null)
        {
            var matching = profiles.Where(p => DisplayService.IsProfileActive(p, current)).ToList();
            if (matching.Count > 0)
            {
                var last = _repository.LastActiveProfileName;
                return matching.FirstOrDefault(p => string.Equals(p.ProfileName, last, StringComparison.CurrentCultureIgnoreCase))?.ProfileName
                       ?? matching[0].ProfileName;
            }
        }

        return _repository.LastActiveProfileName;
    }

    #endregion

    #region Tálca menü

    private void OnNotifyIconMouseClick(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            ShowMainForm();
        }
    }

    private void RebuildMenu()
    {
        _menu.SuspendLayout();
        try
        {
            // A Dispose() kiveszi az elemet a gyűjteményből, ezért előbb másolatot készítünk.
            var oldItems = _menu.Items.Cast<ToolStripItem>().ToArray();
            _menu.Items.Clear();
            foreach (var item in oldItems)
            {
                item.Dispose();
            }

            var profiles = _repository.LoadAll(out var errors);
            DisplayProfile? current = null;
            try
            {
                current = _displayService.GetCurrentProfile();
            }
            catch (DisplayConfigException)
            {
                // A pipa ilyenkor az utoljára betöltött profilt jelöli.
            }

            var activeName = DetermineActiveProfileName(profiles, current);

            var header = new ToolStripMenuItem("Profilok") { Enabled = false };
            header.Font = new Font(header.Font, FontStyle.Bold);
            _menu.Items.Add(header);

            if (profiles.Count == 0)
            {
                _menu.Items.Add(new ToolStripMenuItem("(nincs mentett profil)") { Enabled = false });
            }

            foreach (var profile in profiles)
            {
                var item = new ToolStripMenuItem(EscapeMenuText(profile.ProfileName))
                {
                    Checked = string.Equals(profile.ProfileName, activeName, StringComparison.CurrentCultureIgnoreCase),
                    ToolTipText = $"{profile.EnabledCount} aktív / {profile.Monitors.Count} monitor – mentve: {profile.CreatedAt:g}",
                    Enabled = !_switchInProgress,
                };
                var captured = profile;
                item.Click += async (_, _) => await ActivateProfileAsync(captured, null);
                _menu.Items.Add(item);
            }

            if (errors.Count > 0)
            {
                _menu.Items.Add(new ToolStripMenuItem($"({errors.Count} hibás profilfájl kihagyva)") { Enabled = false });
            }

            _menu.Items.Add(new ToolStripSeparator());

            var open = new ToolStripMenuItem("Kezelőfelület megnyitása...");
            open.Font = new Font(open.Font, FontStyle.Bold);
            open.Click += (_, _) => ShowMainForm();
            _menu.Items.Add(open);

            var save = new ToolStripMenuItem("Aktuális elrendezés mentése...") { Enabled = !_switchInProgress };
            save.Click += (_, _) => SaveCurrentLayout(null);
            _menu.Items.Add(save);

            _menu.Items.Add(new ToolStripSeparator());

            var exit = new ToolStripMenuItem("Kilépés");
            exit.Click += (_, _) => ExitThread();
            _menu.Items.Add(exit);
        }
        finally
        {
            _menu.ResumeLayout();
        }
    }

    private static string EscapeMenuText(string text) => text.Replace("&", "&&");

    #endregion

    #region Ikon és életciklus

    private static Icon CreateAppIcon()
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var backFill = new SolidBrush(Color.FromArgb(90, 140, 190));
            using var frontFill = new SolidBrush(Color.FromArgb(0, 120, 215));
            using var border = new Pen(Color.FromArgb(20, 30, 45), 2f);
            using var stand = new SolidBrush(Color.FromArgb(20, 30, 45));

            g.FillRectangle(backFill, 2, 3, 17, 12);
            g.DrawRectangle(border, 2, 3, 17, 12);
            g.FillRectangle(frontFill, 11, 10, 19, 14);
            g.DrawRectangle(border, 11, 10, 19, 14);
            g.FillRectangle(stand, 18, 25, 5, 3);
            g.FillRectangle(stand, 15, 28, 11, 2);
        }

        var handle = bitmap.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(handle);
            return (Icon)temp.Clone();
        }
        finally
        {
            DisplayConfigInterop.DestroyIcon(handle);
        }
    }

    protected override void ExitThreadCore()
    {
        if (_mainForm is { IsDisposed: false })
        {
            _mainForm.Close();
        }

        _notifyIcon.Visible = false;
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            _disposed = true;
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _menu.Dispose();
            _mainForm?.Dispose();
        }

        base.Dispose(disposing);
    }

    #endregion
}

/// <summary>Üzenetablakok; tulajdonos nélkül (tálcáról indítva) is mindig legfelül jelennek meg.</summary>
internal static class MessageHelper
{
    public const string Caption = "Monitor profilkezelő";

    public static DialogResult Show(IWin32Window? owner, string text, MessageBoxButtons buttons, MessageBoxIcon icon,
        MessageBoxDefaultButton defaultButton = MessageBoxDefaultButton.Button1)
    {
        if (owner is Form { IsDisposed: false, Visible: true })
        {
            return MessageBox.Show(owner, text, Caption, buttons, icon, defaultButton);
        }

        using var host = new Form
        {
            TopMost = true,
            ShowInTaskbar = false,
            FormBorderStyle = FormBorderStyle.None,
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-32000, -32000),
            Size = new Size(1, 1),
            Opacity = 0,
        };
        host.Show();
        return MessageBox.Show(host, text, Caption, buttons, icon, defaultButton);
    }

    public static void Error(IWin32Window? owner, string text) => Show(owner, text, MessageBoxButtons.OK, MessageBoxIcon.Error);

    public static void Warn(IWin32Window? owner, string text) => Show(owner, text, MessageBoxButtons.OK, MessageBoxIcon.Warning);

    public static void Info(IWin32Window? owner, string text) => Show(owner, text, MessageBoxButtons.OK, MessageBoxIcon.Information);

    public static DialogResult Ask(IWin32Window? owner, string text, MessageBoxIcon icon = MessageBoxIcon.Question) =>
        Show(owner, text, MessageBoxButtons.YesNo, icon, MessageBoxDefaultButton.Button2);
}
