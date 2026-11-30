namespace ReShadeCentralized;

internal sealed class HelpDialog : Form {
    private static readonly Lazy<string> helpText = new(() => {
        using var reader = new StreamReader(
            typeof(HelpDialog).Assembly.GetManifestResourceStream("ReShadeCentralized.Help.txt")!);
        return reader.ReadToEnd().ReplaceLineEndings(Environment.NewLine);
    });

    public HelpDialog() {
        Text = "Help";
        ClientSize = new Size(780, 600);
        MinimumSize = new Size(600, 460);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        Font = DarkTheme.BodyFont;
        AutoScaleMode = AutoScaleMode.Dpi;

        TextBox instructions = DialogLayout.ReadOnlyText("Quick guide");
        instructions.Text = helpText.Value;
        instructions.Select(0, 0);

        TableLayoutPanel layout = DialogLayout.FillColumn(new(SizeType.Percent, 100), new(SizeType.AutoSize));
        layout.Padding = new Padding(20);
        layout.Controls.Add(instructions, 0, 0);

        var closeButton = new FlatButton("Close") {
            DialogResult = DialogResult.OK,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0, 16, 0, 0)
        };
        layout.Controls.Add(closeButton, 0, 1);

        Controls.Add(layout);
        AcceptButton = closeButton;
        CancelButton = closeButton;
        DarkTheme.Apply(this);
    }
}
