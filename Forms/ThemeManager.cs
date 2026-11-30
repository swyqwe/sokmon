using Microsoft.Win32;
using MonitorProfileSwitcher.Native;
using MonitorProfileSwitcher.Services;

namespace MonitorProfileSwitcher.Forms;

public enum AppTheme
{
    Light,
    Dark,
}

/// <summary>Egy téma színei.</summary>
internal sealed class ThemePalette
{
    public required Color Window { get; init; }
    public required Color Surface { get; init; }
    public required Color Text { get; init; }
    public required Color MutedText { get; init; }
    public required Color Border { get; init; }
    public required Color ButtonBack { get; init; }
    public required Color ButtonHover { get; init; }
    public required Color ButtonPressed { get; init; }
    public required Color HeaderBack { get; init; }
    public required Color Error { get; init; }
    public required Color Warning { get; init; }
    public required Color WarningBack { get; init; }

    // Előnézet
    public required Color PreviewBack { get; init; }
    public required Color PreviewTitle { get; init; }
    public required Color PreviewMuted { get; init; }
    public required Color PreviewSeparator { get; init; }
    public required Color InactiveFill { get; init; }
    public required Color InactiveBorder { get; init; }
    public required Color InactiveText { get; init; }

    public static ThemePalette Light { get; } = new()
    {
        Window = SystemColors.Control,
        Surface = SystemColors.Window,
        Text = SystemColors.ControlText,
        MutedText = Color.Gray,
        Border = Color.FromArgb(200, 200, 200),
        ButtonBack = SystemColors.Control,
        ButtonHover = SystemColors.ControlLight,
        ButtonPressed = SystemColors.ControlDark,
        HeaderBack = SystemColors.Control,
        Error = Color.Firebrick,
        Warning = Color.FromArgb(160, 60, 0),
        WarningBack = Color.FromArgb(255, 248, 225),
        PreviewBack = Color.FromArgb(236, 239, 244),
        PreviewTitle = Color.FromArgb(40, 50, 65),
        PreviewMuted = Color.FromArgb(100, 108, 120),
        PreviewSeparator = Color.FromArgb(180, 186, 196),
        InactiveFill = Color.FromArgb(205, 208, 214),
        InactiveBorder = Color.FromArgb(120, 125, 135),
        InactiveText = Color.FromArgb(70, 75, 85),
    };

    public static ThemePalette Dark { get; } = new()
    {
        Window = Color.FromArgb(32, 32, 32),
        Surface = Color.FromArgb(43, 43, 43),
        Text = Color.FromArgb(235, 235, 235),
        MutedText = Color.FromArgb(150, 150, 150),
        Border = Color.FromArgb(70, 70, 70),
        ButtonBack = Color.FromArgb(55, 55, 55),
        ButtonHover = Color.FromArgb(70, 70, 70),
        ButtonPressed = Color.FromArgb(85, 85, 85),
        HeaderBack = Color.FromArgb(50, 50, 50),
        Error = Color.FromArgb(255, 120, 110),
        Warning = Color.FromArgb(255, 180, 90),
        WarningBack = Color.FromArgb(60, 50, 30),
        PreviewBack = Color.FromArgb(30, 33, 40),
        PreviewTitle = Color.FromArgb(200, 210, 225),
        PreviewMuted = Color.FromArgb(150, 155, 165),
        PreviewSeparator = Color.FromArgb(70, 75, 85),
        InactiveFill = Color.FromArgb(70, 72, 78),
        InactiveBorder = Color.FromArgb(150, 150, 150),
        InactiveText = Color.FromArgb(200, 200, 200),
    };
}

/// <summary>
/// Világos/sötét téma kezelése: a kiválasztás mentése, és a színek alkalmazása az ablakokra.
/// </summary>
internal static class ThemeManager
{
    /// <summary>Ezzel a Tag értékkel jelölt TextBox figyelmeztető (sárgás) hátteret kap.</summary>
    public const string WarningTag = "theme:warning";

    private static ProfileRepository? _repository;

    public static event EventHandler? ThemeChanged;

    public static AppTheme Current { get; private set; } = AppTheme.Light;

    public static bool IsDark => Current == AppTheme.Dark;

    public static ThemePalette Palette => IsDark ? ThemePalette.Dark : ThemePalette.Light;

    /// <summary>Betölti a mentett témát; ha nincs, a Windows alkalmazás-témáját követi.</summary>
    public static void Initialize(ProfileRepository repository)
    {
        _repository = repository;
        var saved = repository.LoadSettings().Theme;
        Current = Enum.TryParse<AppTheme>(saved, ignoreCase: true, out var theme) ? theme : DetectSystemTheme();
    }

    public static void SetTheme(AppTheme theme)
    {
        if (theme == Current)
        {
            return;
        }

        Current = theme;
        _repository?.UpdateSettings(s => s.Theme = theme.ToString());
        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    public static void Toggle() => SetTheme(IsDark ? AppTheme.Light : AppTheme.Dark);

    /// <summary>Az aktuális téma alkalmazása az ablakra és minden vezérlőjére.</summary>
    public static void Apply(Form form)
    {
        var palette = Palette;
        form.BackColor = palette.Window;
        form.ForeColor = palette.Text;
        ApplyTitleBar(form);
        ApplyChildren(form, palette);
        form.Invalidate(invalidateChildren: true);
    }

    private static void ApplyChildren(Control parent, ThemePalette palette)
    {
        foreach (Control control in parent.Controls)
        {
            ApplyControl(control, palette);
            ApplyChildren(control, palette);
        }
    }

    private static void ApplyControl(Control control, ThemePalette palette)
    {
        switch (control)
        {
            case Button button:
                if (IsDark)
                {
                    button.FlatStyle = FlatStyle.Flat;
                    button.UseVisualStyleBackColor = false;
                    button.BackColor = palette.ButtonBack;
                    button.ForeColor = palette.Text;
                    button.FlatAppearance.BorderColor = palette.Border;
                    button.FlatAppearance.MouseOverBackColor = palette.ButtonHover;
                    button.FlatAppearance.MouseDownBackColor = palette.ButtonPressed;
                }
                else
                {
                    button.FlatStyle = FlatStyle.Standard;
                    button.BackColor = SystemColors.Control;
                    button.ForeColor = SystemColors.ControlText;
                    button.UseVisualStyleBackColor = true;
                }

                break;

            case TextBox { Tag: WarningTag }:
                control.BackColor = palette.WarningBack;
                control.ForeColor = palette.Text;
                ApplyScrollBarTheme(control);
                break;

            case ListBox or ListView or TextBox:
                control.BackColor = palette.Surface;
                control.ForeColor = palette.Text;
                ApplyScrollBarTheme(control);
                break;

            case StatusStrip strip:
                strip.BackColor = palette.Window;
                strip.ForeColor = palette.Text;
                strip.Renderer = IsDark ? new FlatToolStripRenderer() : new ToolStripProfessionalRenderer();
                break;

            case SplitContainer split:
                // A SplitContainer háttere az elválasztó sáv színe; a paneljei külön kapják az ablak színét.
                split.BackColor = palette.Border;
                split.Panel1.BackColor = palette.Window;
                split.Panel2.BackColor = palette.Window;
                break;

            case GroupBox group:
                // Vizuális stílusok mellett a GroupBox csak explicit beállított ForeColor-t használ a címhez.
                group.ForeColor = palette.Text;
                break;

            case MonitorLayoutPanel preview:
                preview.Invalidate();
                break;
        }
    }

    private static void ApplyScrollBarTheme(Control control)
    {
        void Apply() => DisplayConfigInterop.SetWindowTheme(control.Handle, IsDark ? "DarkMode_Explorer" : "Explorer", null);

        if (control.IsHandleCreated)
        {
            Apply();
        }
        else
        {
            control.HandleCreated += (_, _) => Apply();
        }
    }

    private static void ApplyTitleBar(Form form)
    {
        void Apply()
        {
            var value = IsDark ? 1 : 0;
            if (DisplayConfigInterop.DwmSetWindowAttribute(form.Handle, DisplayConfigInterop.DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int)) != 0)
            {
                DisplayConfigInterop.DwmSetWindowAttribute(form.Handle, DisplayConfigInterop.DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref value, sizeof(int));
            }
        }

        if (form.IsHandleCreated)
        {
            Apply();
        }
        else
        {
            form.HandleCreated += (_, _) => Apply();
        }
    }

    private static AppTheme DetectSystemTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0 ? AppTheme.Dark : AppTheme.Light;
        }
        catch (Exception)
        {
            return AppTheme.Light;
        }
    }

    /// <summary>Egyszínű háttér keret nélkül (sötét téma állapotsorához).</summary>
    private sealed class FlatToolStripRenderer : ToolStripSystemRenderer
    {
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using var brush = new SolidBrush(e.ToolStrip.BackColor);
            e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
        }
    }
}
