using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace ReShadeCentralized;

internal sealed record StorageLoadProgress(string Phase, int Completed = 0, int Total = 0) {
    internal static Action<int, int>? ThrottledReporter(IProgress<StorageLoadProgress>? progress, string phase) {
        if (progress == null)
            return null;

        var watch = Stopwatch.StartNew();
        return (completed, total) => {
            if (watch.ElapsedMilliseconds < 100 && completed != total)
                return;

            progress.Report(new(phase, completed, total));
            watch.Restart();
        };
    }
}

internal sealed class StorageLoadingIndicator : AnimatedControl {
    internal const string Description = "Loading central storage";
    private static readonly StorageLoadProgress opening = new("Opening saved state");
    private readonly Stopwatch elapsed = new();
    private StorageLoadProgress progress = opening;
    private bool busy;

    public StorageLoadingIndicator() : base(40, ControlStyles.ResizeRedraw) {
        Visible = false;
        AccessibleRole = AccessibleRole.ProgressBar;
        AccessibleDescription = opening.Phase;
    }

    internal void BeginLoading() {
        busy = true;
        AccessibleName = Text = Description;
        Report(opening);
        elapsed.Restart();
        Visible = true;
        UpdateAnimation();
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
        UpdateAnimation();
        Visible = failure != null;
        AccessibleName = Text = failure ?? "";
        AccessibleDescription = failure == null ? "" : "Choose Retry to load central storage.";
        Invalidate();
    }

    protected override bool WantsAnimation => busy && SystemInformation.UIEffectsEnabled;

    protected override void OnPaint(PaintEventArgs e) {
        e.Graphics.Clear(DarkTheme.Input);
        float scale = DeviceDpi / 96f;
        float center = Width / 2f;
        float top = (Height / 2f) - (70 * scale);
        bool animated = WantsAnimation;
        long elapsedMilliseconds = animated ? elapsed.ElapsedMilliseconds : 0;

        if (busy) {
            var ring = new RectangleF(center - (20 * scale), top, 40 * scale, 40 * scale);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var track = new Pen(DarkTheme.Border, 3 * scale);
            using Pen accent = DarkTheme.RoundedPen(DarkTheme.Accent, 3 * scale);
            e.Graphics.DrawEllipse(track, ring);
            float angle = animated ? (elapsedMilliseconds % 1200) * 0.3f : -90;
            e.Graphics.DrawArc(accent, ring, angle, 250);
        }

        Rectangle title = DrawLine(Text, DarkTheme.HeadingFont, DarkTheme.Text, (int)(top + 56 * scale), 32);
        Rectangle phase = DrawLine(AccessibleDescription, Font, DarkTheme.Muted, title.Bottom + (int)(6 * scale), 26);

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

        Rectangle DrawLine(string? text, Font font, Color color, int y, int height) {
            var bounds = new Rectangle(12, y, Width - 24, (int)(height * scale));
            TextRenderer.DrawText(e.Graphics, text, font, bounds, color,
                DarkTheme.CenteredText | TextFormatFlags.EndEllipsis);
            return bounds;
        }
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
