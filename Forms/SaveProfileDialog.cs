namespace MonitorProfileSwitcher.Forms;

/// <summary>Profilnév bekérése (mentéshez és átnevezéshez).</summary>
internal sealed class SaveProfileDialog : Form
{
    private const int MaxNameLength = 100;

    private readonly TextBox _nameTextBox;
    private readonly Label _errorLabel;

    public SaveProfileDialog(string title, string prompt, string initialName)
    {
        SuspendLayout();

        Text = title;
        Icon = TrayApplicationContext.AppIcon;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 11F);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);

        var layout = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Dock = DockStyle.Fill,
        };

        var promptLabel = new Label { Text = prompt, AutoSize = true, Margin = new Padding(0, 0, 0, 6) };

        _nameTextBox = new TextBox
        {
            Text = initialName,
            Width = 420,
            MaxLength = MaxNameLength,
            Margin = new Padding(0, 0, 0, 4),
        };
        _nameTextBox.TextChanged += (_, _) => _errorLabel!.Text = string.Empty;

        _errorLabel = new Label
        {
            AutoSize = true,
            ForeColor = ThemeManager.Palette.Error,
            Margin = new Padding(0, 0, 0, 8),
        };

        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0),
        };

        var cancelButton = new Button { Text = "Mégse", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(90, 0) };
        var okButton = new Button { Text = "OK", AutoSize = true, MinimumSize = new Size(90, 0) };
        okButton.Click += OnOkClick;
        buttons.Controls.Add(cancelButton);
        buttons.Controls.Add(okButton);

        layout.Controls.Add(promptLabel);
        layout.Controls.Add(_nameTextBox);
        layout.Controls.Add(_errorLabel);
        layout.Controls.Add(buttons);
        Controls.Add(layout);

        AcceptButton = okButton;
        CancelButton = cancelButton;

        ThemeManager.Apply(this);
        ResumeLayout(false);
        PerformLayout();
    }

    public string ProfileName => _nameTextBox.Text.Trim();

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _nameTextBox.Focus();
        _nameTextBox.SelectAll();
    }

    private void OnOkClick(object? sender, EventArgs e)
    {
        var name = ProfileName;
        if (string.IsNullOrWhiteSpace(name))
        {
            _errorLabel.Text = "Adjon meg egy nevet.";
            _nameTextBox.Focus();
            return;
        }

        if (name.Length > MaxNameLength)
        {
            _errorLabel.Text = $"A név legfeljebb {MaxNameLength} karakter lehet.";
            return;
        }

        DialogResult = DialogResult.OK;
        Close();
    }
}
