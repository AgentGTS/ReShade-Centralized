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

        ListViewport.Replace(this, replacement, entry => entry.Executable, StringComparer.OrdinalIgnoreCase,
            updateExtent: UpdateHorizontalExtent);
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

        var textBounds = new Rectangle(e.Bounds.Left + LogicalToDeviceUnits(8), e.Bounds.Top,
            Math.Max(0, e.Bounds.Width - LogicalToDeviceUnits(16)), e.Bounds.Height);
        DarkTheme.DrawListItem(e, entry.ToString(), textBounds, foreground, background, TextFormatFlags.SingleLine);
    }
}
