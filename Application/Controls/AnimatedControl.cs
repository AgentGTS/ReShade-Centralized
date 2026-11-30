namespace ReShadeCentralized;

internal abstract class AnimatedControl : Control {
    private readonly System.Windows.Forms.Timer animation = new();

    protected AnimatedControl(int interval, ControlStyles styles) {
        TabStop = false;
        SetStyle(DarkTheme.OwnerPaint | styles, true);
        animation.Interval = interval;
        animation.Tick += (_, _) => {
            AdvanceAnimation();
            Invalidate();
        };
    }

    protected abstract bool WantsAnimation { get; }
    protected virtual void AdvanceAnimation() { }
    protected void UpdateAnimation() => animation.Enabled = Visible && WantsAnimation;

    protected override void OnVisibleChanged(EventArgs e) {
        base.OnVisibleChanged(e);
        UpdateAnimation();
    }

    protected override void Dispose(bool disposing) {
        if (disposing)
            animation.Dispose();
        base.Dispose(disposing);
    }
}
