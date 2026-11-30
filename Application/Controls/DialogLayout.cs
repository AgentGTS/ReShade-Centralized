namespace ReShadeCentralized;

internal static class DialogLayout {
    public static TableLayoutPanel FillTable(int columns, params RowStyle[] rows) {
        var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = columns, RowCount = rows.Length };
        foreach (RowStyle row in rows)
            table.RowStyles.Add(row);
        return table;
    }

    public static TableLayoutPanel FillColumn(params RowStyle[] rows) {
        TableLayoutPanel table = FillTable(1, rows);
        table.ColumnStyles.Add(new(SizeType.Percent, 100));
        return table;
    }

    public static TextBox ReadOnlyText(string? accessibleName = null) => new() {
        AccessibleName = accessibleName,
        Multiline = true,
        ReadOnly = true,
        WordWrap = true,
        ScrollBars = ScrollBars.Vertical,
        Dock = DockStyle.Fill,
        Margin = Padding.Empty
    };

    public static TableLayoutPanel Table(Form form, bool attach = true) {
        form.StartPosition = FormStartPosition.CenterParent;
        form.MinimizeBox = false;
        form.MaximizeBox = false;
        form.FormBorderStyle = FormBorderStyle.FixedDialog;
        form.AutoScaleMode = AutoScaleMode.Dpi;
        form.Font = DarkTheme.BodyFont;

        TableLayoutPanel table = FillTable(2);
        table.Padding = new Padding(24);
        table.AutoSize = true;
        table.ColumnStyles.Add(new(SizeType.Absolute, 145));
        table.ColumnStyles.Add(new(SizeType.Percent, 100));
        if (attach)
            form.Controls.Add(table);
        return table;
    }

    public static Label? Row(
        TableLayoutPanel table,
        string label,
        Control control,
        bool fullWidth = true,
        Padding? margin = null) {
        int row = table.RowCount++;
        table.RowStyles.Add(new(SizeType.AutoSize));
        Padding rowMargin = margin ?? new Padding(0, 4, 0, 9);
        Label? fieldLabel = null;

        if (label.Length > 0) {
            fieldLabel = new Label {
                Text = label,
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(0, rowMargin.Top, 8, rowMargin.Bottom)
            };
            table.Controls.Add(fieldLabel, 0, row);
        }

        control.Dock = DockStyle.Fill;
        control.Margin = rowMargin;
        bool spanColumns = fieldLabel == null && fullWidth;
        table.Controls.Add(control, spanColumns ? 0 : 1, row);

        if (spanColumns)
            table.SetColumnSpan(control, 2);

        return fieldLabel;
    }

    public static Control Browse(
        TextBox box,
        bool file,
        Func<Task>? fileSelected = null) {
        var panel = new TableLayoutPanel {
            ColumnCount = 2,
            Height = box.PreferredHeight,
            Margin = Padding.Empty
        };

        panel.ColumnStyles.Add(new(SizeType.Percent, 100));
        panel.ColumnStyles.Add(new(SizeType.Absolute, 42));
        box.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        box.Margin = new Padding(0, 0, 8, 0);
        panel.Controls.Add(box);

        var button = new FlatButton("...") {
            Dock = DockStyle.Fill,
            AutoSize = false,
            MinimumSize = Size.Empty,
            Size = new Size(42, box.Height),
            Padding = Padding.Empty,
            Margin = Padding.Empty,
            AccessibleName = file ? "Browse for a file" : "Browse for a folder"
        };
        panel.Controls.Add(button);

        box.SizeChanged += (_, _) => {
            button.Height = box.Height;
            panel.Height = box.Height;
        };

        button.Click += async (_, _) => {
            if (file) {
                string? selectedFile = PickFile(box.FindForm(), "Executables|*.exe");
                if (selectedFile == null)
                    return;

                box.Text = selectedFile;
                if (fileSelected != null)
                    await fileSelected();
            } else {
                using var dialog = new FolderBrowserDialog {
                    SelectedPath = box.Text,
                    UseDescriptionForTitle = true,
                    Description = "Select central storage"
                };

                if (dialog.ShowDialog(box.FindForm()) == DialogResult.OK)
                    box.Text = dialog.SelectedPath;
            }
        };

        return panel;
    }

    public static string? PickFile(IWin32Window? owner, string filter, string title = "") {
        using var dialog = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true };
        return dialog.ShowDialog(owner) == DialogResult.OK ? dialog.FileName : null;
    }

    public static FlowLayoutPanel CommandBar(params Control[] controls) {
        var buttons = new FlowLayoutPanel {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Dock = DockStyle.Fill,
            Margin = Padding.Empty
        };
        buttons.Controls.AddRange(controls);
        return buttons;
    }

    public static FlowLayoutPanel Buttons(Form form, string accept) {
        var ok = new FlatButton(accept, primary: true) { DialogResult = DialogResult.OK };
        var cancel = new FlatButton("Cancel") { DialogResult = DialogResult.Cancel };
        FlowLayoutPanel buttons = CommandBar(ok, cancel);
        buttons.FlowDirection = FlowDirection.RightToLeft;
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        return buttons;
    }

    public static Button Buttons(TableLayoutPanel table, Form form, string accept) {
        Row(table, "", Buttons(form, accept));
        DarkTheme.Apply(form);
        return (Button)form.AcceptButton!;
    }
}
