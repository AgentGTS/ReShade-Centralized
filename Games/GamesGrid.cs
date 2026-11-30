using System.ComponentModel;

namespace ReShadeCentralized;

internal sealed class GamesGrid : AppGrid {
    public GamesGrid() {
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.DisplayedCells;
        ReadOnly = true;
        Margin = Padding.Empty;
        AddColumn("Id").Visible = false;
        AddWarningColumn("InstallationWarning", "Installation status");
        AddWarningColumn("ShaderWarning", "Preset shader status");
        ShowCellToolTips = true;
        DataGridViewColumn name = AddColumn("Name", "Game");
        name.DefaultCellStyle.Padding = new Padding(4, 2, 8, 2);
        name.HeaderCell.Style.Padding = new Padding(4, 0, 8, 0);
        AddColumn("API");
        AddColumn("Build");
        AddColumn("Architecture", "Arch.");
        AddColumn("Executable");
    }

    private void AddWarningColumn(string name, string description) {
        DataGridViewColumn status = AddColumn(name, "");
        status.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
        status.Width = LogicalToDeviceUnits(24);
        status.Resizable = DataGridViewTriState.False;
        status.SortMode = DataGridViewColumnSortMode.NotSortable;
        status.DefaultCellStyle.Padding = Padding.Empty;
        status.ToolTipText = description;
    }

    private DataGridViewColumn AddColumn(string name, string? heading = null) =>
        AddGridColumn(new DataGridViewTextBoxColumn { DataPropertyName = name }, name, heading);

    protected override void OnCellPainting(DataGridViewCellPaintingEventArgs e) {
        base.OnCellPainting(e);
        if (!IsWarningCell(e.RowIndex, e.ColumnIndex))
            return;

        e.Paint(e.ClipBounds, e.PaintParts & ~DataGridViewPaintParts.ContentForeground);
        if (e.Graphics != null && e.Value is string { Length: > 0 }) {
            Color color = Columns[e.ColumnIndex].Name == "InstallationWarning" ? DarkTheme.Danger : DarkTheme.Warning;
            if (SystemInformation.HighContrast) {
                color = (e.State & DataGridViewElementStates.Selected) != 0
                    ? SystemColors.HighlightText : SystemColors.WindowText;
            }
            StatusIcon.Draw(e.Graphics, CenterCell(e.CellBounds), color, ApiCheckState.Warning);
        }

        e.Handled = true;
    }

    protected override void OnDataBindingComplete(DataGridViewBindingCompleteEventArgs e) {
        if (e.ListChangedType == ListChangedType.Reset)
            ClearSelection();

        base.OnDataBindingComplete(e);
        foreach (DataGridViewRow row in Rows) {
            UpdateToolTip(row.Cells["InstallationWarning"]);
            UpdateToolTip(row.Cells["ShaderWarning"]);
        }
    }

    protected override void OnCellValueChanged(DataGridViewCellEventArgs e) {
        base.OnCellValueChanged(e);
        if (IsWarningCell(e.RowIndex, e.ColumnIndex))
            UpdateToolTip(Rows[e.RowIndex].Cells[e.ColumnIndex]);
    }

    private static void UpdateToolTip(DataGridViewCell cell) => cell.ToolTipText = cell.Value as string ?? "";

    private bool IsWarningCell(int row, int column) =>
        row >= 0 && column >= 0 && Columns[column].Name is "InstallationWarning" or "ShaderWarning";

    protected override void OnPaint(PaintEventArgs e) {
        base.OnPaint(e);
        if (RowCount != 0 || Controls.OfType<StorageLoadingIndicator>().Any(control => control.Visible))
            return;

        int center = ColumnHeadersHeight + ((Height - ColumnHeadersHeight) / 2);
        var titleBounds = new Rectangle(16, center - 16, Width - 32, 32);
        TextRenderer.DrawText(e.Graphics, "No games", DarkTheme.HeadingFont, titleBounds,
            DarkTheme.Text, DarkTheme.CenteredText);
    }
}
