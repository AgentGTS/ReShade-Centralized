using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace ReShadeCentralized;

internal sealed record StorageLoadProgress(string Phase, int Completed = 0, int Total = 0);

internal sealed class StorageLoadingIndicator : Control {
    private static readonly StorageLoadProgress opening = new("Opening saved state");
    private readonly System.Windows.Forms.Timer animation = new() { Interval = 40 };
    private readonly Stopwatch elapsed = new();
    private StorageLoadProgress progress = opening;
    private bool busy;

    public StorageLoadingIndicator() {
        Visible = false;
        TabStop = false;
        AccessibleRole = AccessibleRole.ProgressBar;
        AccessibleDescription = opening.Phase;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        animation.Tick += (_, _) => Invalidate();
    }

    internal void BeginLoading() {
        busy = true;
        Text = "Loading central storage";
        AccessibleName = Text;
        progress = opening;
        AccessibleDescription = opening.Phase;
        elapsed.Restart();
        Visible = true;
        UpdateAnimation();
        Invalidate();
    }

    internal void Report(StorageLoadProgress value) {
        if (!busy)
            return;

        progress = value;
        AccessibleDescription = value.Total > 0
            ? $"{value.Phase} ({value.Completed:N0} / {value.Total:N0})"
            : value.Phase;
        Invalidate();
    }

    internal void EndLoading(string? failure = null) {
        busy = false;
        elapsed.Stop();
        animation.Stop();
        Visible = failure != null;
        Text = failure ?? "";
        AccessibleName = Text;
        AccessibleDescription = failure == null ? "" : "Choose Retry to load central storage.";
        Invalidate();
    }

    private void UpdateAnimation() =>
        animation.Enabled = busy && Visible && SystemInformation.UIEffectsEnabled;

    protected override void OnVisibleChanged(EventArgs e) {
        base.OnVisibleChanged(e);
        UpdateAnimation();
    }

    protected override void OnPaint(PaintEventArgs e) {
        e.Graphics.Clear(DarkTheme.Input);
        float scale = DeviceDpi / 96f;
        float center = Width / 2f;
        float top = (Height / 2f) - (70 * scale);
        bool animated = busy && SystemInformation.UIEffectsEnabled;
        long elapsedMilliseconds = animated ? elapsed.ElapsedMilliseconds : 0;

        if (busy) {
            var ring = new RectangleF(center - (20 * scale), top, 40 * scale, 40 * scale);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var track = new Pen(DarkTheme.Border, 3 * scale);
            using var accent = new Pen(DarkTheme.Accent, 3 * scale) {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            e.Graphics.DrawEllipse(track, ring);
            float angle = animated ? (elapsedMilliseconds % 1200) * 0.3f : -90;
            e.Graphics.DrawArc(accent, ring, angle, 250);
        }

        var title = new Rectangle(12, (int)(top + (56 * scale)), Width - 24, (int)(32 * scale));
        TextRenderer.DrawText(
            e.Graphics, Text, DarkTheme.HeadingFont, title, DarkTheme.Text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        var phase = new Rectangle(12, title.Bottom + (int)(6 * scale), Width - 24, (int)(26 * scale));
        TextRenderer.DrawText(
            e.Graphics, AccessibleDescription, Font, phase, DarkTheme.Muted,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

        if (!busy)
            return;

        int width = Math.Min((int)(300 * scale), Math.Max(1, Width - (int)(64 * scale)));
        var bar = new Rectangle((Width - width) / 2, phase.Bottom + (int)(18 * scale), width, (int)(5 * scale));
        using var background = new SolidBrush(DarkTheme.Border);
        using var fill = new SolidBrush(DarkTheme.Accent);
        e.Graphics.FillRectangle(background, bar);

        if (progress.Total > 0) {
            float fraction = Math.Clamp((float)progress.Completed / progress.Total, 0, 1);
            e.Graphics.FillRectangle(fill, bar.X, bar.Y, bar.Width * fraction, bar.Height);
        } else {
            int segment = Math.Max(1, width / 4);
            double cycle = animated ? (elapsedMilliseconds % 1600) / 1600.0 : 0.4;
            int rightEdge = bar.Left + (int)((width + segment) * cycle);
            int left = Math.Max(bar.Left, rightEdge - segment);
            int right = Math.Min(bar.Right, rightEdge);
            e.Graphics.FillRectangle(fill, left, bar.Top, Math.Max(1, right - left), bar.Height);
        }
    }

    protected override void Dispose(bool disposing) {
        if (disposing)
            animation.Dispose();

        base.Dispose(disposing);
    }
}

internal sealed class SetupDialog : Form {
    private readonly TextBox root = new() {
        Text = StateStore.DefaultDirectory
    };

    public string CentralRoot => root.Text;

    public SetupDialog() {
        Text = "Setup \u2014 choose new or existing central storage";
        ClientSize = new(720, 160);

        TableLayoutPanel table = DialogLayout.Table(this);
        DialogLayout.Row(table, "Central folder", DialogLayout.Browse(root, false));
        DialogLayout.Buttons(table, this, "Continue");
    }
}
