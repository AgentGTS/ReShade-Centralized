using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace ReShadeCentralized;

internal static class DarkTheme {
    private const int ImmersiveDarkModeAttribute = 20;
    private const int WindowCornerPreferenceAttribute = 33;
    private const int CaptionColorAttribute = 35;
    private const int CaptionTextColorAttribute = 36;

    public const ControlStyles OwnerPaint = ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
        | ControlStyles.OptimizedDoubleBuffer;
    public const TextFormatFlags CenteredText = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter;
    public const TextFormatFlags ItemText = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;

    public static Color Background => Palette(SystemColors.Control, 19, 22, 27);
    public static Color Surface => Palette(SystemColors.Window, 27, 32, 39);
    public static Color Raised => Palette(SystemColors.Control, 35, 42, 51);
    public static Color Input => Palette(SystemColors.Window, 22, 27, 33);
    public static Color Border => Palette(SystemColors.WindowText, 55, 65, 78);
    public static Color Text => Palette(SystemColors.WindowText, 232, 237, 243);
    public static Color Muted => Palette(SystemColors.WindowText, 162, 175, 191);
    public static Color Accent => Palette(SystemColors.Highlight, 104, 221, 192);
    public static Color Warning => Palette(SystemColors.WindowText, 242, 199, 91);
    public static Color Danger => Palette(SystemColors.WindowText, 255, 113, 113);
    public static Color OnAccent => Palette(SystemColors.HighlightText, 15, 35, 32);
    public static Color Hover => Palette(SystemColors.Highlight, 49, 61, 73);
    public static Color Selection => Palette(SystemColors.Highlight, 40, 69, 69);

    private static Color Palette(Color highContrast, int red, int green, int blue) =>
        SystemInformation.HighContrast ? highContrast : Color.FromArgb(red, green, blue);

    public static Font BodyFont { get; } = new("Segoe UI", 10);
    public static Font HeadingFont { get; } = new("Segoe UI", 15, FontStyle.Bold);
    public static Font MonospaceFont { get; } = new("Consolas", 10);

    public static void Apply(Form form) {
        form.Font = BodyFont;
        form.BackColor = Background;
        form.ForeColor = Text;
        ApplyControls(form);
        form.HandleCreated += (_, _) => ApplyWindowChrome(form);

        if (form.IsHandleCreated)
            ApplyWindowChrome(form);
    }

    private static void ApplyControls(Control parent) {
        foreach (Control control in parent.Controls) {
            if (control is TextBox or ComboBox or ListBox) {
                control.BackColor = Input;
                control.ForeColor = Text;
            }

            switch (control) {
                case TabPage page:
                    page.BackColor = Surface;
                    page.ForeColor = Text;
                    break;
                case TextBox textBox:
                    textBox.BorderStyle = BorderStyle.FixedSingle;
                    break;
                case ComboBox comboBox:
                    comboBox.FlatStyle = FlatStyle.Flat;
                    break;
                case ListBox listBox:
                    listBox.BorderStyle = BorderStyle.FixedSingle;
                    break;
                case DataGridView grid:
                    ApplyGrid(grid);
                    break;
                case Label label:
                    label.UseMnemonic = false;
                    label.ForeColor = label.Font.Bold ? Text : Muted;
                    break;
            }

            ApplyControls(control);
        }
    }

    private static void ApplyGrid(DataGridView grid) {
        grid.BackgroundColor = Input;
        grid.BorderStyle = BorderStyle.None;
        grid.GridColor = Border;
        grid.EnableHeadersVisualStyles = false;
        grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        grid.ColumnHeadersHeight = 42;
        grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle {
            BackColor = Raised,
            ForeColor = Muted,
            SelectionBackColor = Raised,
            SelectionForeColor = Text,
            Font = BodyFont,
            Padding = new Padding(12, 0, 8, 0)
        };
        grid.DefaultCellStyle = new DataGridViewCellStyle {
            BackColor = Input,
            ForeColor = Text,
            SelectionBackColor = Selection,
            SelectionForeColor = SystemInformation.HighContrast ? SystemColors.HighlightText : Text,
            Padding = new Padding(12, 2, 8, 2)
        };
        grid.AlternatingRowsDefaultCellStyle.BackColor = Surface;
        grid.RowTemplate.Height = grid.LogicalToDeviceUnits(30);
        grid.AllowUserToResizeRows = false;
    }

    public static void DrawCheckBox(Graphics graphics, Rectangle bounds, bool selected, bool locked, int strokeWidth) {
        Color fill = selected ? (locked ? Raised : Accent) : Input;
        using var background = new SolidBrush(fill);
        graphics.FillRectangle(background, bounds);
        DrawBorder(graphics, bounds, locked ? Muted : Accent);
        if (selected) {
            int size = bounds.Width;
            using var tick = new Pen(locked ? Muted : OnAccent, strokeWidth);
            ReadOnlySpan<Point> points = [
                new(bounds.Left + (size / 4), bounds.Top + (size / 2)),
                new(bounds.Left + ((size * 7) / 16), bounds.Top + ((size * 11) / 16)),
                new(bounds.Left + ((size * 3) / 4), bounds.Top + (size / 3))
            ];
            graphics.DrawLines(tick, points);
        }
    }

    public static void DrawListItem(DrawItemEventArgs e, string? text, Rectangle textBounds,
        Color foreground, Color background, TextFormatFlags flags) {
        using var fill = new SolidBrush(background);
        e.Graphics.FillRectangle(fill, e.Bounds);
        TextRenderer.DrawText(e.Graphics, text, e.Font, textBounds, foreground, ItemText | flags);
        if ((e.State & DrawItemState.Focus) != 0)
            ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(e.Bounds, -1, -1), foreground, background);
    }

    public static void DrawBorder(Graphics graphics, Rectangle bounds, Color color) {
        using var border = new Pen(color);
        graphics.DrawRectangle(border, bounds.X, bounds.Y, bounds.Width - 1, bounds.Height - 1);
    }

    public static Pen RoundedPen(Color color, float width) => new(color, width) {
        StartCap = LineCap.Round,
        EndCap = LineCap.Round,
        LineJoin = LineJoin.Round
    };

    private static void ApplyWindowChrome(Form form) {
        bool highContrast = SystemInformation.HighContrast;
        SetAttribute(ImmersiveDarkModeAttribute, highContrast ? 0 : 1);
        SetAttribute(WindowCornerPreferenceAttribute, 1);

        if (!highContrast) {
            SetAttribute(CaptionColorAttribute, ToColorRef(Background));
            SetAttribute(CaptionTextColorAttribute, ToColorRef(Text));
        }

        void SetAttribute(int attribute, int value) =>
            DwmSetWindowAttribute(form.Handle, attribute, ref value, sizeof(int));
    }

    private static int ToColorRef(Color color) => color.R | (color.G << 8) | (color.B << 16);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
