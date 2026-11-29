namespace ReShadeCentralized;

internal sealed record VulkanGameEntry {
    public string Executable { get; }
    public bool IsManaged { get; }
    private readonly string displayText;

    public VulkanGameEntry(string executable, bool isManaged) {
        Executable = executable;
        IsManaged = isManaged;
        displayText = isManaged ? $"{executable} (Managed)" : executable;
    }

    public override string ToString() => displayText;
}

internal sealed class VulkanGamesList : ListBox {
    public VulkanGamesList() {
        DrawMode = DrawMode.OwnerDrawFixed;
        ItemHeight = 26;
        IntegralHeight = false;
        HorizontalScrollbar = true;
    }

    public void SetEntries(IEnumerable<VulkanGameEntry> entries) {
        VulkanGameEntry[] replacement = entries.ToArray();
        if (Items.Cast<VulkanGameEntry>().SequenceEqual(replacement))
            return;

        string? selected = (SelectedItem as VulkanGameEntry)?.Executable;
        int topIndex = TopIndex;
        string? top = topIndex >= 0 && topIndex < Items.Count
            ? ((VulkanGameEntry)Items[topIndex]!).Executable : null;

        BeginUpdate();
        try {
            Items.Clear();
            Items.AddRange(replacement);

            UpdateHorizontalExtent();
            SelectedIndex = Array.FindIndex(replacement, entry =>
                entry.Executable.Equals(selected, StringComparison.OrdinalIgnoreCase));

            if (replacement.Length > 0) {
                int restoredTop = Array.FindIndex(replacement, entry =>
                    entry.Executable.Equals(top, StringComparison.OrdinalIgnoreCase));
                TopIndex = restoredTop >= 0 ? restoredTop : Math.Clamp(topIndex, 0, replacement.Length - 1);
            }
        } finally {
            EndUpdate();
        }
    }

    protected override void OnFontChanged(EventArgs e) {
        base.OnFontChanged(e);
        UpdateHorizontalExtent();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e) {
        base.OnDpiChangedAfterParent(e);
        UpdateHorizontalExtent();
    }

    private void UpdateHorizontalExtent() {
        int padding = LogicalToDeviceUnits(16);
        int extent = Items.Cast<VulkanGameEntry>()
            .Select(entry => TextRenderer.MeasureText(entry.ToString(), Font).Width + padding)
            .DefaultIfEmpty(0)
            .Max();
        if (HorizontalExtent != extent)
            HorizontalExtent = extent;
    }

    protected override void OnDrawItem(DrawItemEventArgs e) {
        if (e.Index < 0 || e.Index >= Items.Count || Items[e.Index] is not VulkanGameEntry entry)
            return;

        bool selected = (e.State & DrawItemState.Selected) != 0;
        Color background = selected
            ? entry.IsManaged ? DarkTheme.Raised : DarkTheme.Selection
            : DarkTheme.Input;
        Color foreground = entry.IsManaged ? DarkTheme.Muted : DarkTheme.Text;
        if (SystemInformation.HighContrast) {
            foreground = entry.IsManaged ? SystemColors.GrayText :
                selected ? SystemColors.HighlightText : SystemColors.WindowText;
        }

        using var fill = new SolidBrush(background);
        e.Graphics.FillRectangle(fill, e.Bounds);
        var textBounds = new Rectangle(e.Bounds.Left + LogicalToDeviceUnits(8), e.Bounds.Top,
            Math.Max(0, e.Bounds.Width - LogicalToDeviceUnits(16)), e.Bounds.Height);
        TextRenderer.DrawText(e.Graphics, entry.ToString(), e.Font, textBounds, foreground,
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        if ((e.State & DrawItemState.Focus) != 0)
            ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(e.Bounds, -1, -1), foreground, background);
    }
}
