using System.Drawing.Drawing2D;

namespace ReShadeCentralized;

internal class FlatButton : Button {
    private bool hovered;
    private bool pressed;

    public FlatButton(string text, bool primary = false) {
        Text = text;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        MinimumSize = new Size(0, 36);
        Padding = new Padding(12, 6, 12, 6);
        Margin = new Padding(0, 0, 8, 8);
        FlatStyle = FlatStyle.Flat;
        UseVisualStyleBackColor = false;
        SetStyle(
            ControlStyles.UserPaint
            | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer,
            true);
        ApplyTheme(primary);

        MouseEnter += (_, _) => SetInteraction(hovered: true, pressed);
        MouseLeave += (_, _) => SetInteraction(hovered: false, pressed: false);
        MouseDown += (_, e) => SetInteraction(hovered, pressed: e.Button == MouseButtons.Left);
        MouseUp += (_, _) => SetInteraction(hovered, pressed: false);
        KeyDown += (_, e) => {
            if (e.KeyCode == Keys.Space)
                SetInteraction(hovered, pressed: true);
        };
        KeyUp += (_, _) => SetInteraction(hovered, pressed: false);
        GotFocus += (_, _) => Invalidate();
        LostFocus += (_, _) => SetInteraction(hovered, pressed: false);
        EnabledChanged += (_, _) => SetInteraction(hovered, pressed: false);
    }

    private void ApplyTheme(bool primary) {
        bool highContrast = SystemInformation.HighContrast;
        BackColor = primary ? DarkTheme.Accent : DarkTheme.Raised;
        ForeColor = primary ? DarkTheme.OnAccent : DarkTheme.Text;
        FlatAppearance.BorderSize = primary ? 0 : 1;
        FlatAppearance.BorderColor = DarkTheme.Border;
        FlatAppearance.MouseOverBackColor = highContrast ? BackColor
            : primary ? Color.FromArgb(138, 235, 211) : DarkTheme.Hover;
        FlatAppearance.MouseDownBackColor = highContrast || primary ? BackColor : DarkTheme.Selection;
    }

    protected override void OnPaint(PaintEventArgs e) {
        bool enabled = Enabled;
        bool showFocus = Focused && ShowFocusCues;
        Color background = enabled ? BackColor : DarkTheme.Raised;
        if (enabled && pressed)
            background = FlatAppearance.MouseDownBackColor;
        else if (enabled && hovered)
            background = FlatAppearance.MouseOverBackColor;

        Color foreground = enabled ? ForeColor
            : SystemInformation.HighContrast ? SystemColors.GrayText : DarkTheme.Muted;
        using var fill = new SolidBrush(background);
        e.Graphics.FillRectangle(fill, ClientRectangle);

        if (FlatAppearance.BorderSize > 0 || showFocus) {
            using var border = new Pen(showFocus ? DarkTheme.Accent : DarkTheme.Border);
            e.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
        }

        TextFormatFlags flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
            | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
        if (!ShowKeyboardCues)
            flags |= TextFormatFlags.HidePrefix;

        TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, foreground, flags);

        if (showFocus) {
            ControlPaint.DrawFocusRectangle(
                e.Graphics,
                Rectangle.Inflate(ClientRectangle, -4, -4),
                foreground,
                background);
        }
    }

    private void SetInteraction(bool hovered, bool pressed) {
        this.hovered = hovered;
        this.pressed = pressed;
        Invalidate();
    }
}

internal sealed class RefreshButton : FlatButton {
    private static readonly PointF[] arrow = [new(1, -5), new(6, -4), new(6, -9)];

    public RefreshButton() : base("") {
        AutoSize = false;
        Size = new Size(36, 36);
        Padding = Padding.Empty;
        Margin = new Padding(8, 0, 0, 0);
        Dock = DockStyle.Fill;
    }

    protected override void OnPaint(PaintEventArgs e) {
        base.OnPaint(e);
        GraphicsState state = e.Graphics.Save();
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        float scale = DeviceDpi / 96f;
        e.Graphics.TranslateTransform(Width / 2f, Height / 2f);
        e.Graphics.ScaleTransform(scale, scale);
        using var pen = new Pen(Enabled ? ForeColor : DarkTheme.Muted, 1.7f) {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        e.Graphics.DrawArc(pen, -7, -7, 14, 14, 35, 290);
        e.Graphics.DrawLines(pen, arrow);
        e.Graphics.Restore(state);
    }
}
