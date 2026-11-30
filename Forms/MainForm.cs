using System.Drawing.Drawing2D;
using System.Drawing.Text;
using Microsoft.Win32;
using MonitorProfileSwitcher.Models;
using MonitorProfileSwitcher.Services;

namespace MonitorProfileSwitcher.Forms;

/// <summary>
/// Profilkezelő ablak: profillista, vizuális elrendezés-előnézet és részletes monitortáblázat.
/// </summary>
internal sealed class MainForm : Form
{
    private const string CurrentStateKey = "\u0001__current__";

    private readonly TrayApplicationContext _context;
    private readonly ProfileRepository _repository;
    private readonly DisplayService _displayService;

    private readonly ListBox _profileList;
    private readonly Button _activateButton;
    private readonly Button _saveNewButton;
    private readonly Button _renameButton;
    private readonly Button _deleteButton;
    private readonly Button _openFolderButton;
    private readonly Button _refreshButton;
    private readonly Button _themeButton;
    private readonly MonitorLayoutPanel _preview;
    private readonly ListView _details;
    private readonly ToolStripStatusLabel _statusLabel;
    private readonly System.Windows.Forms.Timer _displayChangeTimer;

    private DisplayProfile? _currentState;
    private bool _busy;
    private bool _statusIsError;

    private sealed class ProfileListItem
    {
        public ProfileListItem(DisplayProfile profile, bool isCurrentState, bool isActive)
        {
            Profile = profile;
            IsCurrentState = isCurrentState;
            IsActive = isActive;
        }

        public DisplayProfile Profile { get; }
        public bool IsCurrentState { get; }
        public bool IsActive { get; }
        public string Key => IsCurrentState ? CurrentStateKey : Profile.ProfileName;

        public override string ToString() => IsCurrentState
            ? "◆ Jelenlegi állapot (élő)"
            : (IsActive ? "✔ " : "     ") + Profile.ProfileName;
    }

    public MainForm(TrayApplicationContext context, ProfileRepository repository, DisplayService displayService)
    {
        _context = context;
        _repository = repository;
        _displayService = displayService;

        SuspendLayout();

        Text = "Monitor profilkezelő";
        Icon = TrayApplicationContext.AppIcon;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 11F);
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1320, 900);
        MinimumSize = new Size(920, 620);
        KeyPreview = true;

        // --- Bal oldali panel: profillista és gombok ---
        _profileList = new ListBox
        {
            Dock = DockStyle.Fill,
            IntegralHeight = false,
            Font = new Font("Segoe UI", 12F),
            BorderStyle = BorderStyle.FixedSingle,
        };
        _profileList.SelectedIndexChanged += (_, _) => UpdateSelection();
        _profileList.DoubleClick += async (_, _) => await ActivateSelectedAsync();

        _activateButton = CreateButton("Aktiválás", async (_, _) => await ActivateSelectedAsync());
        _activateButton.Font = new Font(_activateButton.Font, FontStyle.Bold);
        _saveNewButton = CreateButton("Új mentése a jelenlegi állapotból", (_, _) => SaveNewProfile());
        _renameButton = CreateButton("Átnevezés", (_, _) => RenameSelected());
        _deleteButton = CreateButton("Törlés", (_, _) => DeleteSelected());
        _openFolderButton = CreateButton("Profilok mappa megnyitása", (_, _) => OpenProfilesFolder());
        _refreshButton = CreateButton("Frissítés (F5)", (_, _) => RefreshAll());
        _themeButton = CreateButton(string.Empty, (_, _) => ThemeManager.Toggle());
        _themeButton.Margin = new Padding(0, 12, 0, 6);

        var buttonPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(0, 6, 0, 0),
        };
        buttonPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        foreach (var button in new[] { _activateButton, _saveNewButton, _renameButton, _deleteButton, _openFolderButton, _refreshButton, _themeButton })
        {
            buttonPanel.Controls.Add(button);
        }

        var leftLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(6) };
        leftLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        leftLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        leftLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        leftLayout.Controls.Add(new Label
        {
            Text = "Mentett profilok",
            AutoSize = true,
            Font = new Font("Segoe UI", 12F, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 6),
        }, 0, 0);
        leftLayout.Controls.Add(_profileList, 0, 1);
        leftLayout.Controls.Add(buttonPanel, 0, 2);

        // --- Jobb oldali panel: előnézet ---
        _preview = new MonitorLayoutPanel { Dock = DockStyle.Fill };
        var previewGroup = new GroupBox { Text = "Elrendezés előnézet", Dock = DockStyle.Fill, Padding = new Padding(6) };
        previewGroup.Controls.Add(_preview);

        var topSplit = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            FixedPanel = FixedPanel.Panel1,
        };
        topSplit.Panel1.Controls.Add(leftLayout);
        topSplit.Panel2.Controls.Add(previewGroup);

        // --- Alsó információs sáv ---
        _details = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            MultiSelect = false,
            OwnerDraw = true, // a fejléc sötét témában saját rajzolású
        };
        _details.DrawColumnHeader += OnDetailsDrawColumnHeader;
        _details.DrawItem += (_, e) => e.DrawDefault = true;
        _details.DrawSubItem += (_, e) => e.DrawDefault = true;
        AddColumn("#", 40);
        AddColumn("Állapot", 110);
        AddColumn("Név", 200);
        AddColumn("Elsődleges", 95);
        AddColumn("Felbontás", 110);
        AddColumn("Pozíció", 120);
        AddColumn("Frissítés", 90);
        AddColumn("DPI", 65);
        AddColumn("Elforgatás", 95);
        AddColumn("EDID", 100);
        AddColumn("Csatlakoztatva", 120);
        AddColumn("Eszköz-útvonal", 480);

        var detailsGroup = new GroupBox { Text = "Monitorok adatai", Dock = DockStyle.Fill, Padding = new Padding(6) };
        detailsGroup.Controls.Add(_details);

        var mainSplit = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            FixedPanel = FixedPanel.Panel2,
        };
        mainSplit.Panel1.Controls.Add(topSplit);
        mainSplit.Panel2.Controls.Add(detailsGroup);

        var statusStrip = new StatusStrip();
        _statusLabel = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        statusStrip.Items.Add(_statusLabel);

        Controls.Add(mainSplit);
        Controls.Add(statusStrip);

        _displayChangeTimer = new System.Windows.Forms.Timer { Interval = 1500 };
        _displayChangeTimer.Tick += (_, _) =>
        {
            _displayChangeTimer.Stop();
            if (!_busy && !_context.IsSwitchInProgress)
            {
                RefreshAll();
            }
        };

        ResumeLayout(false);
        PerformLayout();

        // A SplitContainer méreteit a végleges ablakméret ismeretében állítjuk be.
        Load += (_, _) =>
        {
            mainSplit.SplitterDistance = Math.Max(200, mainSplit.Height - LogicalToDeviceUnits(250));
            topSplit.SplitterDistance = LogicalToDeviceUnits(340);
            ApplyTheme();
            RefreshAll();
        };

        ThemeManager.ThemeChanged += OnThemeChanged;
        _context.ProfilesChanged += OnProfilesChanged;
        _context.DisplayConfigurationChanged += OnDisplayConfigurationChanged;
        SystemEvents.DisplaySettingsChanged += OnSystemDisplaySettingsChanged;

        Button CreateButton(string text, EventHandler handler)
        {
            var button = new Button
            {
                Text = text,
                Dock = DockStyle.Fill,
                Height = 38,
                Margin = new Padding(0, 0, 0, 6),
            };
            button.Click += handler;
            return button;
        }

        void AddColumn(string text, int width) => _details.Columns.Add(text, width);
    }

    private ProfileListItem? SelectedItem => _profileList.SelectedItem as ProfileListItem;

    #region Frissítés

    private void RefreshAll(string? selectKey = null)
    {
        selectKey ??= SelectedItem?.Key;
        var messages = new List<string>();

        try
        {
            _currentState = _displayService.GetCurrentProfile();
        }
        catch (DisplayConfigException ex)
        {
            _currentState = null;
            messages.Add($"A jelenlegi állapot nem olvasható ki: {ex.Message}");
        }

        var profiles = _repository.LoadAll(out var errors);
        if (errors.Count > 0)
        {
            messages.Add($"{errors.Count} hibás profilfájl kihagyva: {string.Join("; ", errors)}");
        }

        var activeName = _context.DetermineActiveProfileName(profiles, _currentState);

        _profileList.BeginUpdate();
        try
        {
            _profileList.Items.Clear();
            if (_currentState is not null)
            {
                _profileList.Items.Add(new ProfileListItem(_currentState, isCurrentState: true, isActive: false));
            }

            foreach (var profile in profiles)
            {
                var isActive = string.Equals(profile.ProfileName, activeName, StringComparison.CurrentCultureIgnoreCase);
                _profileList.Items.Add(new ProfileListItem(profile, isCurrentState: false, isActive));
            }

            var index = -1;
            if (selectKey is not null)
            {
                for (var i = 0; i < _profileList.Items.Count; i++)
                {
                    if (_profileList.Items[i] is ProfileListItem item &&
                        string.Equals(item.Key, selectKey, StringComparison.CurrentCultureIgnoreCase))
                    {
                        index = i;
                        break;
                    }
                }
            }

            if (index < 0 && _profileList.Items.Count > 0)
            {
                index = 0;
            }

            _profileList.SelectedIndex = index;
        }
        finally
        {
            _profileList.EndUpdate();
        }

        UpdateSelection();

        _statusLabel.Text = messages.Count > 0
            ? string.Join("  |  ", messages)
            : $"{profiles.Count} profil • {_currentState?.EnabledCount ?? 0} aktív / {_currentState?.Monitors.Count ?? 0} csatlakoztatott monitor • Mappa: {_repository.ProfilesDirectory}";
        _statusIsError = messages.Count > 0;
        _statusLabel.ForeColor = _statusIsError ? ThemeManager.Palette.Error : ThemeManager.Palette.Text;
    }

    private void UpdateSelection()
    {
        var item = SelectedItem;
        var isProfile = item is { IsCurrentState: false };

        _activateButton.Enabled = isProfile && !_busy;
        _renameButton.Enabled = isProfile && !_busy;
        _deleteButton.Enabled = isProfile && !_busy;
        _saveNewButton.Enabled = !_busy;
        _refreshButton.Enabled = !_busy;

        if (item is null)
        {
            _preview.SetProfile(null, null, string.Empty);
            _details.Items.Clear();
            return;
        }

        var missing = new HashSet<MonitorConfig>();
        if (!item.IsCurrentState)
        {
            foreach (var monitor in item.Profile.Monitors)
            {
                var match = _currentState is null ? null : DisplayService.FindMatchingMonitor(monitor, _currentState.Monitors);
                if (match is null)
                {
                    missing.Add(monitor);
                }
            }
        }

        var subtitle = item.IsCurrentState
            ? "Jelenlegi (élő) konfiguráció"
            : $"{item.Profile.ProfileName}  –  mentve: {item.Profile.CreatedAt:g}{(item.IsActive ? "  –  AKTÍV" : string.Empty)}";
        _preview.SetProfile(item.Profile, missing, subtitle);
        FillDetails(item.Profile, missing);
    }

    private void FillDetails(DisplayProfile profile, HashSet<MonitorConfig> missing)
    {
        _details.BeginUpdate();
        try
        {
            _details.Items.Clear();
            for (var i = 0; i < profile.Monitors.Count; i++)
            {
                var m = profile.Monitors[i];
                var isMissing = missing.Contains(m);
                var item = new ListViewItem((i + 1).ToString());
                item.SubItems.Add(m.IsEnabled ? "Aktív" : "Kikapcsolva");
                item.SubItems.Add(m.DisplayName);
                item.SubItems.Add(m.IsEnabled && m.IsPrimary ? "Igen" : string.Empty);
                item.SubItems.Add(m.ResolutionText);
                item.SubItems.Add(m.IsEnabled ? $"({m.PositionX}, {m.PositionY})" : "-");
                item.SubItems.Add(m.RefreshRateText);
                item.SubItems.Add(m.IsEnabled ? $"{m.DpiScalePercent}%" : "-");
                item.SubItems.Add($"{m.Rotation}°");
                item.SubItems.Add(string.IsNullOrEmpty(m.EdidId) ? "-" : m.EdidId);
                item.SubItems.Add(isMissing ? "Nem" : "Igen");
                item.SubItems.Add(m.DevicePath);

                if (isMissing)
                {
                    item.ForeColor = ThemeManager.Palette.Error;
                }
                else if (!m.IsEnabled)
                {
                    item.ForeColor = ThemeManager.Palette.MutedText;
                }
                else if (m.IsPrimary)
                {
                    item.Font = new Font(_details.Font, FontStyle.Bold);
                }

                item.ToolTipText = m.DevicePath;
                _details.Items.Add(item);
            }
        }
        finally
        {
            _details.EndUpdate();
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        UseWaitCursor = busy;
        _profileList.Enabled = !busy;
        UpdateSelection();
    }

    #endregion

    #region Műveletek

    private async Task ActivateSelectedAsync()
    {
        if (_busy || SelectedItem is not { IsCurrentState: false } item)
        {
            return;
        }

        var key = item.Key;
        SetBusy(true);
        _statusLabel.Text = $"„{item.Profile.ProfileName}” alkalmazása...";
        try
        {
            await _context.ActivateProfileAsync(item.Profile, this);
        }
        finally
        {
            SetBusy(false);
            RefreshAll(key);
        }
    }

    private void SaveNewProfile()
    {
        var name = _context.SaveCurrentLayout(this);
        if (name is not null)
        {
            RefreshAll(name);
        }
    }

    private void RenameSelected()
    {
        if (SelectedItem is not { IsCurrentState: false } item)
        {
            return;
        }

        using var dialog = new SaveProfileDialog("Profil átnevezése", "A profil új neve:", item.Profile.ProfileName);
        if (dialog.ShowDialog(this) != DialogResult.OK || dialog.ProfileName == item.Profile.ProfileName)
        {
            return;
        }

        try
        {
            _repository.Rename(item.Profile, dialog.ProfileName);
            _context.NotifyProfilesChanged();
            RefreshAll(dialog.ProfileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            MessageHelper.Error(this, $"Az átnevezés sikertelen:\n\n{ex.Message}");
        }
    }

    private void DeleteSelected()
    {
        if (SelectedItem is not { IsCurrentState: false } item)
        {
            return;
        }

        if (MessageHelper.Ask(this, $"Biztosan törli a(z) „{item.Profile.ProfileName}” profilt?", MessageBoxIcon.Warning) != DialogResult.Yes)
        {
            return;
        }

        try
        {
            _repository.Delete(item.Profile);
            _context.NotifyProfilesChanged();
            RefreshAll();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageHelper.Error(this, $"A törlés sikertelen:\n\n{ex.Message}");
        }
    }

    private void OpenProfilesFolder()
    {
        try
        {
            _repository.OpenProfilesFolder();
        }
        catch (Exception ex)
        {
            MessageHelper.Error(this, $"A mappa nem nyitható meg:\n{_repository.ProfilesDirectory}\n\n{ex.Message}");
        }
    }

    #endregion

    #region Események

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_busy)
        {
            return;
        }

        switch (e.KeyCode)
        {
            case Keys.F5:
                e.Handled = true;
                RefreshAll();
                break;
            case Keys.F2 when _profileList.Focused:
                e.Handled = true;
                RenameSelected();
                break;
            case Keys.Delete when _profileList.Focused:
                e.Handled = true;
                DeleteSelected();
                break;
            case Keys.Enter when _profileList.Focused:
                e.Handled = true;
                await ActivateSelectedAsync();
                break;
        }
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (IsHandleCreated && !IsDisposed)
        {
            ApplyTheme();
        }
    }

    private void ApplyTheme()
    {
        ThemeManager.Apply(this);
        _themeButton.Text = ThemeManager.IsDark ? "☀  Világos téma" : "☾  Sötét téma";
        _details.GridLines = !ThemeManager.IsDark; // a rácsvonalak színe nem állítható, sötétben zavaró
        _statusLabel.ForeColor = _statusIsError ? ThemeManager.Palette.Error : ThemeManager.Palette.Text;
        UpdateSelection(); // a táblázat sorainak színei a témától függenek
        _details.Invalidate();
        _preview.Invalidate();
    }

    private void OnDetailsDrawColumnHeader(object? sender, DrawListViewColumnHeaderEventArgs e)
    {
        if (!ThemeManager.IsDark)
        {
            e.DrawDefault = true;
            return;
        }

        var palette = ThemeManager.Palette;
        using (var back = new SolidBrush(palette.HeaderBack))
        {
            e.Graphics.FillRectangle(back, e.Bounds);
        }

        using (var border = new Pen(palette.Border))
        {
            e.Graphics.DrawLine(border, e.Bounds.Right - 1, e.Bounds.Top, e.Bounds.Right - 1, e.Bounds.Bottom - 1);
            e.Graphics.DrawLine(border, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        }

        var textBounds = Rectangle.Inflate(e.Bounds, -6, 0);
        TextRenderer.DrawText(e.Graphics, e.Header?.Text, _details.Font, textBounds, palette.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
    }

    private void OnProfilesChanged(object? sender, EventArgs e)
    {
        if (!_busy && IsHandleCreated && !IsDisposed)
        {
            RefreshAll();
        }
    }

    private void OnDisplayConfigurationChanged(object? sender, EventArgs e)
    {
        if (!_busy && IsHandleCreated && !IsDisposed)
        {
            RefreshAll();
        }
    }

    private void OnSystemDisplaySettingsChanged(object? sender, EventArgs e)
    {
        // A SystemEvents más szálon is érkezhet; késleltetve, a UI szálon frissítünk.
        if (IsHandleCreated && !IsDisposed)
        {
            BeginInvoke(() =>
            {
                _displayChangeTimer.Stop();
                _displayChangeTimer.Start();
            });
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
        SystemEvents.DisplaySettingsChanged -= OnSystemDisplaySettingsChanged;
        _context.ProfilesChanged -= OnProfilesChanged;
        _context.DisplayConfigurationChanged -= OnDisplayConfigurationChanged;
        _displayChangeTimer.Stop();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
            SystemEvents.DisplaySettingsChanged -= OnSystemDisplaySettingsChanged;
            _displayChangeTimer.Dispose();
        }

        base.Dispose(disposing);
    }

    #endregion
}

/// <summary>
/// GDI+ rajzoló vezérlő: a monitorok méretarányos elrendezése a valós koordináták és felbontások alapján.
/// Az aktív monitorok kiemelt színnel, a kikapcsoltak szaggatott kerettel egy külön alsó sávban jelennek meg.
/// </summary>
internal sealed class MonitorLayoutPanel : Panel
{
    private static readonly Color PrimaryFill = Color.FromArgb(0, 120, 215);
    private static readonly Color ActiveFill = Color.FromArgb(52, 101, 150);
    private static readonly Color MissingBorder = Color.FromArgb(235, 80, 70);

    private DisplayProfile? _profile;
    private HashSet<MonitorConfig> _missing = new();
    private string _subtitle = string.Empty;

    public MonitorLayoutPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        DoubleBuffered = true;
        BackColor = ThemeManager.Palette.PreviewBack;
    }

    public void SetProfile(DisplayProfile? profile, HashSet<MonitorConfig>? missing, string subtitle)
    {
        _profile = profile;
        _missing = missing ?? new HashSet<MonitorConfig>();
        _subtitle = subtitle;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        var palette = ThemeManager.Palette;
        BackColor = palette.PreviewBack;
        g.Clear(palette.PreviewBack);

        var area = Rectangle.Inflate(ClientRectangle, -Px(12), -Px(10));
        if (area.Width < 40 || area.Height < 40)
        {
            return;
        }

        using var subtitleFont = new Font("Segoe UI", Px(15), FontStyle.Bold, GraphicsUnit.Pixel);
        if (!string.IsNullOrEmpty(_subtitle))
        {
            using var subtitleBrush = new SolidBrush(palette.PreviewTitle);
            g.DrawString(_subtitle, subtitleFont, subtitleBrush, area.Location);
            var h = (int)Math.Ceiling(subtitleFont.GetHeight(g)) + Px(8);
            area = Rectangle.FromLTRB(area.Left, area.Top + h, area.Right, area.Bottom);
        }

        if (_profile is null || _profile.Monitors.Count == 0)
        {
            DrawCenteredText(g, area, "Nincs megjeleníthető monitor.");
            return;
        }

        var monitors = _profile.Monitors;
        var active = monitors.Where(m => m.IsEnabled && m.Width > 0 && m.Height > 0).ToList();
        var inactive = monitors.Where(m => !m.IsEnabled).ToList();

        var stripHeight = inactive.Count > 0 ? Math.Clamp(area.Height / 4, Px(80), Px(160)) : 0;
        var layoutArea = Rectangle.FromLTRB(area.Left, area.Top, area.Right, area.Bottom - (stripHeight > 0 ? stripHeight + Px(10) : 0));

        if (active.Count > 0 && layoutArea.Height > 20)
        {
            DrawActiveLayout(g, layoutArea, active, monitors);
        }
        else
        {
            DrawCenteredText(g, layoutArea, "Ebben a profilban nincs aktív monitor.");
        }

        if (stripHeight > 0)
        {
            var strip = Rectangle.FromLTRB(area.Left, area.Bottom - stripHeight, area.Right, area.Bottom);
            DrawInactiveStrip(g, strip, inactive, monitors);
        }
    }

    private void DrawActiveLayout(Graphics g, Rectangle area, List<MonitorConfig> active, List<MonitorConfig> all)
    {
        var minX = active.Min(m => m.PositionX);
        var minY = active.Min(m => m.PositionY);
        var maxX = active.Max(m => m.PositionX + m.Width);
        var maxY = active.Max(m => m.PositionY + m.Height);
        var boundsW = Math.Max(1, maxX - minX);
        var boundsH = Math.Max(1, maxY - minY);

        var scale = Math.Min(area.Width / (double)boundsW, area.Height / (double)boundsH) * 0.96;
        var drawW = boundsW * scale;
        var drawH = boundsH * scale;
        var offsetX = area.Left + (area.Width - drawW) / 2;
        var offsetY = area.Top + (area.Height - drawH) / 2;

        // A nem elsődlegeseket rajzoljuk előbb, hogy átfedés (klón) esetén az elsődleges legyen felül.
        foreach (var m in active.OrderBy(m => m.IsPrimary))
        {
            var rect = new RectangleF(
                (float)(offsetX + (m.PositionX - minX) * scale),
                (float)(offsetY + (m.PositionY - minY) * scale),
                (float)(m.Width * scale),
                (float)(m.Height * scale));
            rect.Inflate(-Px(2), -Px(2));
            DrawMonitor(g, rect, m, all.IndexOf(m) + 1);
        }
    }

    private void DrawInactiveStrip(Graphics g, Rectangle strip, List<MonitorConfig> inactive, List<MonitorConfig> all)
    {
        using (var separator = new Pen(ThemeManager.Palette.PreviewSeparator, 1f) { DashStyle = DashStyle.Dot })
        {
            g.DrawLine(separator, strip.Left, strip.Top, strip.Right, strip.Top);
        }

        using var labelFont = new Font("Segoe UI", Px(13), FontStyle.Regular, GraphicsUnit.Pixel);
        using var labelBrush = new SolidBrush(ThemeManager.Palette.PreviewMuted);
        const string label = "Kikapcsolt monitorok – fizikailag csatlakoztatva, de ebben a profilban letiltva";
        g.DrawString(label, labelFont, labelBrush, strip.Left, strip.Top + Px(4));

        var labelHeight = (int)Math.Ceiling(labelFont.GetHeight(g)) + Px(10);
        var boxArea = Rectangle.FromLTRB(strip.Left, strip.Top + labelHeight, strip.Right, strip.Bottom);
        if (boxArea.Height < 16)
        {
            return;
        }

        var gap = Px(12);
        var boxHeight = (float)boxArea.Height;
        var widths = inactive.Select(m => boxHeight * AspectRatio(m)).ToList();
        var totalWidth = widths.Sum() + gap * (inactive.Count - 1);
        if (totalWidth > boxArea.Width)
        {
            var factor = (boxArea.Width - gap * (inactive.Count - 1)) / (float)widths.Sum();
            factor = Math.Max(0.1f, factor);
            boxHeight *= factor;
            widths = widths.Select(w => w * factor).ToList();
            totalWidth = widths.Sum() + gap * (inactive.Count - 1);
        }

        var x = boxArea.Left + (boxArea.Width - totalWidth) / 2f;
        for (var i = 0; i < inactive.Count; i++)
        {
            var rect = new RectangleF(x, boxArea.Top + (boxArea.Height - boxHeight) / 2f, widths[i], boxHeight);
            DrawMonitor(g, rect, inactive[i], all.IndexOf(inactive[i]) + 1);
            x += widths[i] + gap;
        }
    }

    private void DrawMonitor(Graphics g, RectangleF rect, MonitorConfig m, int number)
    {
        if (rect.Width < 4 || rect.Height < 4)
        {
            return;
        }

        var isMissing = _missing.Contains(m);
        var radius = Math.Min(Px(6), Math.Min(rect.Width, rect.Height) / 4f);
        using var path = RoundedRectangle(rect, radius);

        if (m.IsEnabled)
        {
            var baseColor = m.IsPrimary ? PrimaryFill : ActiveFill;
            using var fill = new LinearGradientBrush(rect, ControlPaint.Light(baseColor, 0.15f), baseColor, LinearGradientMode.Vertical);
            g.FillPath(fill, path);
            using var border = new Pen(m.IsPrimary ? Color.FromArgb(150, 205, 255) : Color.FromArgb(120, 160, 200), m.IsPrimary ? Px(2.5f) : Px(1.5f));
            g.DrawPath(border, path);
        }
        else
        {
            using var fill = new SolidBrush(Color.FromArgb(140, ThemeManager.Palette.InactiveFill));
            g.FillPath(fill, path);
            using var border = new Pen(ThemeManager.Palette.InactiveBorder, Px(1.5f)) { DashStyle = DashStyle.Dash };
            g.DrawPath(border, path);
        }

        if (isMissing)
        {
            using var missingPen = new Pen(MissingBorder, Px(2.5f)) { DashStyle = DashStyle.Dash };
            g.DrawPath(missingPen, path);
        }

        // Sorszám-jelvény (a táblázat # oszlopával egyezik)
        var badgeSize = Math.Min(Px(20), Math.Min(rect.Width, rect.Height) / 3f);
        if (badgeSize >= 10)
        {
            var badge = new RectangleF(rect.Left + Px(5), rect.Top + Px(5), badgeSize, badgeSize);
            using var badgeBrush = new SolidBrush(Color.FromArgb(m.IsEnabled ? 220 : 120, 255, 255, 255));
            g.FillEllipse(badgeBrush, badge);
            using var badgeFont = new Font("Segoe UI", badgeSize * 0.55f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var badgeTextBrush = new SolidBrush(m.IsEnabled ? Color.FromArgb(20, 40, 70) : Color.FromArgb(60, 60, 60));
            using var centered = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(number.ToString(), badgeFont, badgeTextBrush, badge, centered);
        }

        // Feliratok
        var lines = new List<(string Text, bool Bold)> { (m.DisplayName, true) };
        lines.Add(($"{m.ResolutionText}{(m.RefreshRate > 0 ? $" @ {m.RefreshRate:0.##} Hz" : string.Empty)}", false));
        if (m.IsEnabled)
        {
            lines.Add(($"Nagyítás: {m.DpiScalePercent}%", false));
            if (m.IsPrimary)
            {
                lines.Add(("★ Elsődleges (Primary)", true));
            }
        }
        else
        {
            lines.Add(("Kikapcsolva", false));
        }

        if (isMissing)
        {
            lines.Add(("⚠ Nincs csatlakoztatva", true));
        }

        var textArea = RectangleF.Inflate(rect, -Px(6), -Px(4));
        var fontPx = Math.Min(textArea.Height / (lines.Count * 1.45f), textArea.Width / 13f);
        fontPx = Math.Clamp(fontPx, 7f, Px(19));
        if (textArea.Height < fontPx * 1.2f)
        {
            return;
        }

        using var regular = new Font("Segoe UI", fontPx, FontStyle.Regular, GraphicsUnit.Pixel);
        using var bold = new Font("Segoe UI", fontPx, FontStyle.Bold, GraphicsUnit.Pixel);
        using var textBrush = new SolidBrush(m.IsEnabled ? Color.White : ThemeManager.Palette.InactiveText);
        using var warnBrush = new SolidBrush(Color.FromArgb(255, 200, 190));
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Near,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap,
        };

        var lineHeight = fontPx * 1.35f;
        var visibleLines = Math.Max(1, Math.Min(lines.Count, (int)(textArea.Height / lineHeight)));
        var y = textArea.Top + (textArea.Height - visibleLines * lineHeight) / 2f;
        var state = g.Save();
        g.SetClip(rect);
        for (var i = 0; i < visibleLines; i++)
        {
            var (text, isBold) = lines[i];
            var brush = text.StartsWith('⚠') ? warnBrush : textBrush;
            g.DrawString(text, isBold ? bold : regular, brush, new RectangleF(textArea.Left, y, textArea.Width, lineHeight), format);
            y += lineHeight;
        }

        g.Restore(state);
    }

    private void DrawCenteredText(Graphics g, Rectangle area, string text)
    {
        using var font = new Font("Segoe UI", Px(15), FontStyle.Italic, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(ThemeManager.Palette.PreviewMuted);
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(text, font, brush, area, format);
    }

    private static float AspectRatio(MonitorConfig m) =>
        m.Width > 0 && m.Height > 0 ? m.Width / (float)m.Height : 16f / 9f;

    private static GraphicsPath RoundedRectangle(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        if (radius <= 0.5f)
        {
            path.AddRectangle(rect);
            return path;
        }

        var d = radius * 2;
        path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private int Px(int value) => LogicalToDeviceUnits(value);

    private float Px(float value) => value * DeviceDpi / 96f;
}
