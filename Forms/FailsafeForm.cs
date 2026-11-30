using System.Diagnostics;
using System.Runtime.InteropServices;
using MonitorProfileSwitcher.Native;

namespace MonitorProfileSwitcher.Forms;

/// <summary>
/// Profilváltás utáni megerősítő ablak visszaszámlálóval.
/// DialogResult.OK = megtartás, DialogResult.Cancel = visszaállítás (időtúllépés vagy bezárás is).
/// </summary>
internal sealed class FailsafeForm : Form
{
    private readonly System.Windows.Forms.Timer _timer;
    private readonly Stopwatch _stopwatch = new();
    private readonly Label _countdownLabel;
    private readonly ProgressBar _progressBar;
    private readonly Button _keepButton;
    private readonly Button _revertButton;
    private readonly int _totalSeconds;
    private int _lastShownSeconds = -1;

    public FailsafeForm(string profileName, IReadOnlyList<string>? warnings = null, int seconds = 15)
    {
        _totalSeconds = Math.Max(1, seconds);

        SuspendLayout();

        Text = "Képernyőbeállítások megerősítése";
        Icon = TrayApplicationContext.AppIcon;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ControlBox = true;
        TopMost = true;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 11F);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);

        var layout = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Dock = DockStyle.Fill,
        };

        var titleLabel = new Label
        {
            Text = $"A(z) „{profileName}” profil alkalmazva.",
            AutoSize = true,
            MaximumSize = new Size(460, 0),
            Font = new Font("Segoe UI", 12.5F, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 8),
        };

        var questionLabel = new Label
        {
            Text = "Megtartja ezeket a képernyőbeállításokat?",
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 4),
        };

        _countdownLabel = new Label
        {
            AutoSize = true,
            ForeColor = ThemeManager.Palette.Warning,
            Margin = new Padding(0, 0, 0, 8),
        };

        _progressBar = new ProgressBar
        {
            Width = 500,
            Height = 14,
            Minimum = 0,
            Maximum = _totalSeconds * 1000,
            Value = _totalSeconds * 1000,
            Style = ProgressBarStyle.Continuous,
            Margin = new Padding(0, 0, 0, 12),
        };

        layout.Controls.Add(titleLabel);
        layout.Controls.Add(questionLabel);
        layout.Controls.Add(_countdownLabel);
        layout.Controls.Add(_progressBar);

        if (warnings is { Count: > 0 })
        {
            var warningBox = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Width = 500,
                Height = 90,
                Text = "Figyelmeztetések:\r\n• " + string.Join("\r\n• ", warnings),
                Tag = ThemeManager.WarningTag,
                Margin = new Padding(0, 0, 0, 12),
                TabStop = false,
            };
            layout.Controls.Add(warningBox);
        }

        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0),
        };

        _revertButton = new Button
        {
            Text = "Visszaállítás",
            AutoSize = true,
            MinimumSize = new Size(120, 32),
            DialogResult = DialogResult.Cancel,
        };
        _keepButton = new Button
        {
            Text = "Megtartás",
            AutoSize = true,
            MinimumSize = new Size(120, 32),
            DialogResult = DialogResult.OK,
        };
        buttons.Controls.Add(_revertButton);
        buttons.Controls.Add(_keepButton);
        layout.Controls.Add(buttons);

        Controls.Add(layout);
        CancelButton = _revertButton;

        _timer = new System.Windows.Forms.Timer { Interval = 100 };
        _timer.Tick += OnTimerTick;

        UpdateCountdown();
        ThemeManager.Apply(this);
        ResumeLayout(false);
        PerformLayout();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        CenterOnPrimaryMonitor();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        CenterOnPrimaryMonitor();
        Activate();
        _revertButton.Focus();
        _stopwatch.Restart();
        _timer.Start();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _timer.Stop();
        // Bezárás (X / Alt+F4) = visszaállítás.
        if (DialogResult != DialogResult.OK)
        {
            DialogResult = DialogResult.Cancel;
        }

        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
        }

        base.Dispose(disposing);
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        UpdateCountdown();
        if (_stopwatch.ElapsedMilliseconds >= _totalSeconds * 1000L)
        {
            _timer.Stop();
            DialogResult = DialogResult.Cancel;
            Close();
        }
    }

    private void UpdateCountdown()
    {
        var remainingMs = Math.Max(0, _totalSeconds * 1000 - (int)_stopwatch.ElapsedMilliseconds);
        _progressBar.Value = Math.Clamp(remainingMs, _progressBar.Minimum, _progressBar.Maximum);

        var remainingSeconds = (int)Math.Ceiling(remainingMs / 1000.0);
        if (remainingSeconds != _lastShownSeconds)
        {
            _lastShownSeconds = remainingSeconds;
            _countdownLabel.Text = $"Visszaállítás {remainingSeconds} másodperc múlva...";
        }
    }

    /// <summary>
    /// Az új elsődleges monitor közepére helyezi az ablakot. Közvetlenül a Win32 API-t kérdezi,
    /// mert a Screen osztály gyorsítótára a kijelzőváltás után még elavult lehet.
    /// </summary>
    private void CenterOnPrimaryMonitor()
    {
        Rectangle workArea;
        var monitor = DisplayConfigInterop.MonitorFromPoint(new POINT(0, 0), DisplayConfigInterop.MONITOR_DEFAULTTOPRIMARY);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (monitor != IntPtr.Zero && DisplayConfigInterop.GetMonitorInfo(monitor, ref info))
        {
            workArea = Rectangle.FromLTRB(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom);
        }
        else
        {
            workArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1024, 768);
        }

        Location = new Point(
            workArea.Left + Math.Max(0, (workArea.Width - Width) / 2),
            workArea.Top + Math.Max(0, (workArea.Height - Height) / 2));
    }
}
