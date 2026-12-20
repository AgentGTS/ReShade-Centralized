namespace ReShadeCentralized;

internal sealed class PackagesGrid : AppGrid {
    private bool refreshing;
    private string? previousSearch;
    private static readonly string[] statusLabels =
    [
        "Not installed (will be added)",
        "Installed (will be removed)",
        "Incomplete (will be removed)"
    ];

    public event Action<ShaderPackage, bool>? PackageChecked;

    public PackagesGrid() : base("Shader packages") {
        AddGridColumn(new DataGridViewCheckBoxColumn { SortMode = DataGridViewColumnSortMode.NotSortable }, "Selected");
        AddGridColumn(ReadOnlyTextColumn(), "Package");
        DataGridViewTextBoxColumn status = ReadOnlyTextColumn();
        status.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
        status.Resizable = DataGridViewTriState.False;
        AddGridColumn(status, "Status");

        CurrentCellDirtyStateChanged += (_, _) => {
            if (IsCurrentCellDirty)
                CommitEdit(DataGridViewDataErrorContexts.Commit);
        };

        CellValueChanged += (_, e) => {
            if (!refreshing && e.RowIndex >= 0 && e.ColumnIndex == Columns["Selected"]!.Index
                && Rows[e.RowIndex].Tag is ShaderPackage package)
                PackageChecked?.Invoke(package, Rows[e.RowIndex].Cells["Selected"].Value is true);
        };

        HandleCreated += UpdateStatusColumnWidth;
        FontChanged += UpdateStatusColumnWidth;
        DefaultCellStyleChanged += UpdateStatusColumnWidth;
        DpiChangedAfterParent += UpdateStatusColumnWidth;
    }

    private static DataGridViewTextBoxColumn ReadOnlyTextColumn() => new() {
        ReadOnly = true,
        SortMode = DataGridViewColumnSortMode.NotSortable
    };

    private void UpdateStatusColumnWidth(object? sender, EventArgs e) {
        if (Columns["Status"] is not DataGridViewColumn status)
            return;
        Font statusFont = DefaultCellStyle.Font ?? Font;
        int textWidth = statusLabels.Max(text => TextRenderer.MeasureText(text, statusFont).Width);
        status.Width = textWidth + DefaultCellStyle.Padding.Horizontal + LogicalToDeviceUnits(8);
    }

    protected override void OnCellPainting(DataGridViewCellPaintingEventArgs e) {
        base.OnCellPainting(e);
        if (e.RowIndex < 0 || e.ColumnIndex != Columns["Selected"]!.Index || e.Graphics == null)
            return;

        e.Paint(e.ClipBounds, e.PaintParts & ~DataGridViewPaintParts.ContentForeground);
        DataGridViewCell cell = Rows[e.RowIndex].Cells[e.ColumnIndex];
        Rectangle bounds = cell.ContentBounds;
        if (!bounds.IsEmpty) {
            bounds.Offset(e.CellBounds.Location);
            DarkTheme.DrawCheckBox(e.Graphics, bounds, e.Value is true,
                cell.ReadOnly || !Enabled, LogicalToDeviceUnits(2));
        }
        e.Handled = true;
    }

    public void SetPackages(
        IReadOnlyList<ShaderPackage> packages,
        string search,
        IReadOnlySet<string> selected,
        IReadOnlyDictionary<string, bool>? completeness) {
        HashSet<string> needed = ShaderDependencies.RequiredSelections(packages, selected);
        int packageColumn = Columns["Package"]!.Index;
        int statusColumn = Columns["Status"]!.Index;
        ShaderPackage[] shown = packages.Where(package => search.Length == 0 || $"{package.Name} {package.Description}"
            .Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
        bool sameRows = Rows.Count == shown.Length && Rows.Cast<DataGridViewRow>().Select(PackageId)
            .SequenceEqual(shown.Select(package => package.Id), StringComparer.OrdinalIgnoreCase);
        bool sameSearch = string.Equals(previousSearch, search, StringComparison.OrdinalIgnoreCase);
        previousSearch = search;

        refreshing = true;
        try {
            if (sameRows) {
                for (int index = 0; index < shown.Length; index++) {
                    SetRow(Rows[index], shown[index]);
                }
                return;
            }

            GridViewport viewport = GridViewport.Capture(this, PackageId);
            DataGridViewRow[] rows = shown.Select(CreateRow).ToArray();
            DataGridViewAutoSizeColumnsMode sizing = AutoSizeColumnsMode;
            SuspendLayout();
            try {
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
                Rows.Clear();
                if (rows.Length > 0)
                    Rows.AddRange(rows);
            } finally {
                AutoSizeColumnsMode = sizing;
                ResumeLayout();
            }
            if (viewport.TopIndex >= 0 || viewport.CurrentId != null)
                viewport.Restore(this, PackageId, preserveIndex: sameSearch);
        } finally {
            refreshing = false;
        }

        DataGridViewRow CreateRow(ShaderPackage package) {
            var row = (DataGridViewRow)RowTemplate.Clone();
            row.CreateCells(this);
            SetRow(row, package);
            return row;
        }

        void SetRow(DataGridViewRow row, ShaderPackage package) {
            row.Tag = package;
            DataGridViewCell name = row.Cells[packageColumn];
            string label = package.ToString();
            if (name.Value as string != label)
                name.Value = label;

            DataGridViewCell status = row.Cells[statusColumn];
            status.Tag = completeness?.TryGetValue(package.Id, out bool complete) == true
                ? complete ? "Installed" : "Incomplete"
                : null;
            status.ToolTipText = package.InstalledOnly
                ? "Unavailable from the loaded catalog. Keep it selected or uncheck it to remove."
                : "";
            UpdateRow(row, selected, needed);
        }
    }

    private static string? PackageId(DataGridViewRow row) => (row.Tag as ShaderPackage)?.Id;

    public void SetChecksWithRequired(IReadOnlySet<string> selected, IReadOnlySet<string> needed) {
        refreshing = true;
        try {
            foreach (DataGridViewRow row in Rows)
                UpdateRow(row, selected, needed);
        } finally {
            refreshing = false;
        }
    }

    private void UpdateRow(DataGridViewRow row, IReadOnlySet<string> selected, IReadOnlySet<string> required) {
        var package = (ShaderPackage)row.Tag!;
        DataGridViewCell checkBox = row.Cells[Columns["Selected"]!.Index];
        DataGridViewCell status = row.Cells[Columns["Status"]!.Index];
        bool isChecked = selected.Contains(package.Id);
        bool needed = required.Contains(package.Id);
        if (checkBox.Value is not bool prior || prior != isChecked)
            checkBox.Value = isChecked;
        checkBox.ReadOnly = needed;
        checkBox.ToolTipText = needed ? "Required by the selected packages" : "";

        Color statusColor = Color.Empty;
        string statusText = "Not installed";
        if (status.Tag is string installedStatus) {
            statusText = !isChecked ? $"{installedStatus} (will be removed)"
                : package.InstalledOnly ? $"{installedStatus} (local only)" : installedStatus;
            statusColor = isChecked ? Color.Empty : DarkTheme.Danger;
        } else if (isChecked) {
            statusText = "Not installed (will be added)";
            statusColor = DarkTheme.Warning;
        }

        if (status.Value as string != statusText)
            status.Value = statusText;
        if (status.HasStyle || statusColor != Color.Empty) {
            status.Style.ForeColor = statusColor;
            status.Style.SelectionForeColor = statusColor;
        }
    }
}
