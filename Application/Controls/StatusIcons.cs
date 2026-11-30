using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace ReShadeCentralized;

internal enum ApiCheckState {
    Ready,
    Checking,
    Detected,
    Warning
}

internal sealed class ApiCheckIcon : AnimatedControl {
    private int angle;
    private ApiCheckState state;

    [DefaultValue(ApiCheckState.Ready)]
    public ApiCheckState State {
        get => state;
        set {
            state = value;
            angle = 0;
            UpdateAnimation();

            AccessibleDescription = state switch {
                ApiCheckState.Ready => "Ready to check",
                ApiCheckState.Checking => "Checking graphics API",
                ApiCheckState.Detected => "Graphics API recommendation available",
                _ => "Graphics API check warning"
            };
            Invalidate();
        }
    }

    public ApiCheckIcon() : base(80, ControlStyles.SupportsTransparentBackColor) {
        Size = new Size(16, 16);
        AccessibleName = "Graphics API check status";
        AccessibleRole = AccessibleRole.Graphic;
        BackColor = Color.Transparent;
        State = ApiCheckState.Ready;
    }

    protected override bool WantsAnimation => state == ApiCheckState.Checking;
    protected override void AdvanceAnimation() => angle = (angle + 30) % 360;

    protected override void OnPaint(PaintEventArgs e) {
        base.OnPaint(e);
        StatusIcon.Draw(e.Graphics, ClientRectangle, ForeColor, state, angle);
    }
}

internal static class StatusIcon {
    private static readonly PointF[] triangle = [new(8, 1.5f), new(14.5f, 13.5f), new(1.5f, 13.5f)];

    public static void Draw(Graphics graphics, Rectangle bounds, Color color, ApiCheckState state, int angle = 0) {
        float scale = Math.Min(bounds.Width, bounds.Height) / 16f;
        if (scale <= 0)
            return;

        GraphicsState saved = graphics.Save();
        try {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.TranslateTransform(
                bounds.Left + ((bounds.Width - (16 * scale)) / 2),
                bounds.Top + ((bounds.Height - (16 * scale)) / 2));
            graphics.ScaleTransform(scale, scale);
            using Pen pen = DarkTheme.RoundedPen(color, 1.5f);
            using var fill = new SolidBrush(color);
            switch (state) {
                case ApiCheckState.Ready:
                    graphics.FillEllipse(fill, 6, 6, 4, 4);
                    break;
                case ApiCheckState.Checking:
                    graphics.DrawArc(pen, 2, 2, 12, 12, angle, 250);
                    break;
                case ApiCheckState.Detected:
                    graphics.DrawEllipse(pen, 1.5f, 1.5f, 13, 13);
                    graphics.FillEllipse(fill, 7.2f, 4, 1.6f, 1.6f);
                    graphics.DrawLine(pen, 8, 7, 8, 11.5f);
                    break;
                case ApiCheckState.Warning:
                    graphics.DrawPolygon(pen, triangle);
                    graphics.DrawLine(pen, 8, 5.5f, 8, 8.5f);
                    graphics.FillEllipse(fill, 7.2f, 10.5f, 1.6f, 1.6f);
                    break;
            }
        } finally {
            graphics.Restore(saved);
        }
    }
}
