using System.ComponentModel;

namespace ReShadeCentralized;

internal sealed class GameDialog : Form {
    private readonly IReadOnlyList<OwnedLink> managedLinks;
    private readonly ManagerState state;

    public InstallationPlan? ReviewedPlan { get; private set; }
    public bool ReplacementConfirmed => replaceConfirmation.Checked;

    private readonly GameProfile original;
    private CancellationTokenSource? detectionCancellation;
    private RuntimeBuild? nonVulkanBuild;
    private bool sizingDialog;
    private Font? confirmationFont;

    private const string ApiPlaceholder = "-- Select graphics API --";
    private const string BuildPlaceholder = "-- Select ReShade build --";
    private const int MinimumClientWidth = 760;
    private const int MinimumClientHeight = 320;
    private const int MaximumWarningLines = 10;
    private readonly LinkLabel detectionHint = new() {
        AutoSize = true,
        Anchor = AnchorStyles.Top | AnchorStyles.Left,
        Margin = Padding.Empty,
        AccessibleName = "Graphics API detection",
        LinkBehavior = LinkBehavior.HoverUnderline,
        LinkColor = DarkTheme.Muted,
        ActiveLinkColor = DarkTheme.Accent,
        VisitedLinkColor = DarkTheme.Muted
    };
    private readonly ApiCheckIcon detectionIcon = new() {
        Margin = new Padding(0, 1, 8, 0)
    };
    private readonly TableLayoutPanel detectionPanel = NoticePanel();
    private readonly TextBox executable = new() {
        AccessibleName = "Game executable"
    };
    private readonly DarkComboBox api = Choices<RenderApi>(ApiPlaceholder);
    private readonly DarkComboBox build = Choices<RuntimeBuild>(BuildPlaceholder);

    private readonly TableLayoutPanel layout;
    private readonly TableLayoutPanel frame;
    private readonly Panel contentViewport;
    private readonly Control buttons;
    private readonly Label buildLabel;
    private readonly Button installButton;
    private readonly ThemedCheckBox replaceConfirmation = new() {
        Text = "Replace the listed files or links; keep existing link targets",
        AccessibleDescription = GameFiles.ReplacementWarning,
        ForeColor = DarkTheme.Text,
        CheckAlign = ContentAlignment.MiddleRight,
        AutoSize = true,
        Visible = false,
        Margin = new Padding(0, 0, 24, 0)
    };
    private readonly Label replacementWarning = new() {
        Text = GameFiles.ReplacementWarning,
        AutoSize = true,
        Dock = DockStyle.Fill,
        Margin = new Padding(0, 16, 0, 0),
        Visible = false
    };
    private readonly TableLayoutPanel warningPanel = NoticePanel();
    private readonly TextBox warningText = DialogLayout.ReadOnlyText("Installation changes");

    public GameDialog(ManagerState state, GameProfile? game = null) {
        original = game ?? new();
        this.state = state;
        managedLinks = state.Games.SelectMany(profile => profile.Links).ToArray();
        bool editing = game != null && state.Games.Any(profile => profile.Id == game.Id);
        Text = editing ? "Repair / edit game" : game == null ? "Install game" : "Manage Vulkan game";
        ClientSize = new(MinimumClientWidth, MinimumClientHeight);
        layout = DialogLayout.Table(this, attach: false);
        SizeGripStyle = SizeGripStyle.Hide;
        layout.Dock = DockStyle.Top;
        layout.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        layout.Padding = Padding.Empty;
        frame = DialogLayout.FillColumn(new(SizeType.Percent, 100), new(SizeType.AutoSize), new(SizeType.AutoSize));
        frame.Padding = new Padding(24);
        contentViewport = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        contentViewport.Controls.Add(layout);
        frame.Controls.Add(contentViewport, 0, 0);
        Controls.Add(frame);
        executable.Text = original.Executable;
        api.SelectedItem = !string.IsNullOrWhiteSpace(game?.Executable) ? original.Api : ApiPlaceholder;
        build.SelectedItem = game == null ? BuildPlaceholder :
            api.SelectedItem is RenderApi.Vulkan ? state.VulkanBuild : original.Build;
        build.Format += (_, e) => {
            if (api.SelectedItem is RenderApi.Vulkan && e.ListItem is RuntimeBuild runtimeBuild)
                e.Value = $"{DisplayNames.For(runtimeBuild)} (app-owned layers)";
        };

        AddNotice(detectionPanel, detectionIcon, detectionHint, Padding.Empty);
        Control browse = DialogLayout.Browse(executable, true, fileSelected: DetectApiAsync);
        DialogLayout.Row(layout, "Executable", browse, margin: new Padding(0, 8, 0, 0));
        var warningIcon = new Panel {
            Size = new Size(16, 16),
            Margin = new Padding(0, 2, 8, 0),
            AccessibleName = "Installation information",
            AccessibleRole = AccessibleRole.Graphic
        };
        warningIcon.Paint += (_, e) => {
            Color color = warningText.ForeColor == DarkTheme.Warning ? DarkTheme.Warning : DarkTheme.Accent;
            StatusIcon.Draw(e.Graphics, warningIcon.ClientRectangle, color, ApiCheckState.Detected);
        };
        AddNotice(warningPanel, warningIcon, warningText, new Padding(0, 8, 0, 0));
        DialogLayout.Row(layout, "Graphics API", api, margin: new Padding(0, 16, 0, 0));
        buildLabel = DialogLayout.Row(layout, "Build", build, margin: new Padding(0, 16, 0, 0))!;
        buttons = DialogLayout.Buttons(this, editing ? "Repair" : game == null ? "Install" : "Manage");
        installButton = (Button)AcceptButton!;
        frame.Controls.Add(replacementWarning, 0, 1);
        frame.Controls.Add(buttons, 0, 2);
        foreach (Control button in buttons.Controls) {
            button.Margin = button == installButton ? Padding.Empty : new Padding(0, 0, 8, 0);
        }
        buttons.Controls.Add(replaceConfirmation);
        buttons.Layout += (_, _) => {
            int top = Math.Max(0, (installButton.Height - replaceConfirmation.PreferredSize.Height) / 2);
            var margin = new Padding(0, top, LogicalToDeviceUnits(24), 0);
            if (replaceConfirmation.Margin != margin)
                replaceConfirmation.Margin = margin;
        };
        DarkTheme.Apply(this);
        replacementWarning.ForeColor = DarkTheme.Warning;
        warningText.BorderStyle = BorderStyle.None;
        warningText.BackColor = BackColor;
        Shown += (_, _) => UpdateDialogSize();
        ResizeEnd += (_, _) => UpdateDialogSize();
        detectionHint.LinkClicked += async (_, _) => await DetectApiAsync();
        detectionHint.MouseEnter += (_, _) => HighlightCheckLink(true);
        detectionHint.MouseLeave += (_, _) => HighlightCheckLink(false);
        api.SelectedIndexChanged += (_, _) => UpdateBuild();
        build.SelectedIndexChanged += (_, _) => {
            if (build.Enabled)
                UpdateInstallationNotice();
        };
        replaceConfirmation.CheckedChanged += (_, _) => UpdateInstallButton();
        executable.TextChanged += (_, _) => {
            detectionCancellation?.Cancel();
            SetDetectionHint("Check graphics API", ApiCheckState.Ready, resizeDialog: false);
            UpdateInstallationNotice();
        };
        SetDetectionHint("Check graphics API", ApiCheckState.Ready, resizeDialog: false);
        UpdateBuild();
    }

    private static DarkComboBox Choices<T>(string placeholder) where T : struct, Enum {
        var choices = new DarkComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        choices.Items.Add(placeholder);
        choices.Items.AddRange(Enum.GetValues<T>().Cast<object>().ToArray());
        return choices;
    }

    private static TableLayoutPanel NoticePanel() => new() {
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        ColumnCount = 2,
        Visible = false
    };

    private void AddNotice(TableLayoutPanel panel, Control icon, Control message, Padding margin) {
        panel.ColumnStyles.Add(new(SizeType.Absolute, 24));
        panel.ColumnStyles.Add(new(SizeType.Percent, 100));
        panel.Controls.Add(icon, 0, 0);
        panel.Controls.Add(message, 1, 0);
        DialogLayout.Row(layout, "", panel, fullWidth: false, margin: margin);
    }

    public GameProfile Result() {
        if (api.SelectedItem is not RenderApi selectedApi || build.SelectedItem is not RuntimeBuild selectedBuild)
            throw new InvalidOperationException("Select a graphics API and ReShade build before installing.");

        return new() {
            Id = original.Id,
            Executable = executable.Text.Trim(),
            Api = selectedApi,
            Build = selectedBuild
        };
    }

    private void UpdateBuild() {
        bool vulkan = api.SelectedItem is RenderApi.Vulkan;
        if (vulkan && build.Enabled) {
            nonVulkanBuild = build.SelectedItem as RuntimeBuild?;
            build.Enabled = false;
            build.SelectedItem = state.VulkanBuild;
        } else if (!vulkan && !build.Enabled)
            build.SelectedItem = nonVulkanBuild.HasValue ? nonVulkanBuild.Value : BuildPlaceholder;

        build.Enabled = !vulkan;
        buildLabel.Text = vulkan ? "Preferred build" : "Build";
        UpdateInstallationNotice();
    }

    private async Task DetectApiAsync() {
        detectionCancellation?.Cancel();
        string path = executable.Text.Trim();
        if (path.Length == 0) {
            SetDetectionHint(
                "Choose the game's executable, then check again.",
                ApiCheckState.Warning);
            return;
        }

        using var cancellation = new CancellationTokenSource();
        detectionCancellation = cancellation;
        SetDetectionHint("Checking graphics API...", ApiCheckState.Checking);
        try {
            RenderApi? detected = await Task.Run(
                () => GraphicsApiDetector.Detect(path, cancellation.Token),
                cancellation.Token);
            if (cancellation.IsCancellationRequested)
                return;

            if (detected is { } api)
                SetDetectionHint($"Recommended API: {DisplayNames.For(api)}.", ApiCheckState.Detected);
            else
                SetDetectionHint("No API recommendation from this executable. Select it below.", ApiCheckState.Warning);
        } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
        } finally {
            if (ReferenceEquals(detectionCancellation, cancellation))
                detectionCancellation = null;
        }
    }

    private void HighlightCheckLink(bool highlighted) {
        if (detectionIcon.State != ApiCheckState.Ready)
            return;

        Color color = highlighted ? DarkTheme.Accent : DarkTheme.Muted;
        detectionHint.LinkColor = color;
        detectionIcon.ForeColor = color;
    }

    private void SetDetectionHint(string text, ApiCheckState state, bool resizeDialog = true) {
        detectionHint.Links.Clear();
        detectionHint.Text = text;
        if (state == ApiCheckState.Ready)
            detectionHint.Links.Add(0, text.Length);
        Color color = state switch {
            ApiCheckState.Detected => DarkTheme.Accent,
            ApiCheckState.Warning => DarkTheme.Warning,
            _ => DarkTheme.Muted
        };
        detectionHint.LinkColor = DarkTheme.Muted;
        detectionHint.ForeColor = color;
        detectionIcon.ForeColor = color;
        detectionIcon.State = state;
        detectionPanel.Visible = text.Length > 0;
        if (resizeDialog)
            UpdateDialogSize();
    }

    private void UpdateInstallationNotice() {
        string path = executable.Text.Trim();
        ExistingInstallationNotice? notice = null;
        InstallationPlan? plan = null;
        bool confirm = false;
        try {
            if (path.Length > 0 && api.SelectedItem is RenderApi && build.SelectedItem is RuntimeBuild) {
                plan = InstallationPlanner.CreatePlan(state, Result());
                confirm = plan.RequiresConfirmation && plan.Conflict == null;
                notice = new(plan.Describe(includeReplacementWarning: !confirm), plan.Conflict != null);
            } else if (PortableExecutable.GetValidatedGamePath(path) is { } executablePath) {
                notice = InstallationInspection.InspectDirectory(Path.GetDirectoryName(executablePath)!,
                    api.SelectedItem as RenderApi?, managedLinks, file => new GameFileInspection(file));
            }
        } catch (Exception error) when (LocalFiles.IsPathError(error)
            || error is InvalidDataException or Win32Exception) {
            notice = new("Cannot review this installation. " + error.Message, true);
        }

        if (ReviewedPlan?.Matches(plan) != true)
            replaceConfirmation.Checked = false;

        ReviewedPlan = plan;
        replaceConfirmation.Visible = confirm;
        replacementWarning.Visible = confirm;
        buttons.Margin = new Padding(0, LogicalToDeviceUnits(confirm ? 8 : 24), 0, 0);
        UpdateInstallButton();
        warningText.Text = (notice?.Message ?? "").ReplaceLineEndings(Environment.NewLine);
        warningText.ForeColor = notice?.BlocksInstallation == true || confirm ?
            DarkTheme.Warning : DarkTheme.Muted;
        warningPanel.Visible = notice != null;
        warningPanel.Invalidate(true);
        UpdateDialogSize();
    }

    private void UpdateInstallButton() => installButton.Enabled = ReviewedPlan is { Conflict: null } plan
        && (!plan.RequiresConfirmation || ReplacementConfirmed);

    protected override void OnFormClosing(FormClosingEventArgs e) {
        base.OnFormClosing(e);
        if (!e.Cancel)
            detectionCancellation?.Cancel();
    }

    protected override bool ProcessDialogKey(Keys keyData) {
        if (keyData == Keys.Enter && (executable.ContainsFocus || warningText.ContainsFocus))
            return true;

        return base.ProcessDialogKey(keyData);
    }

    protected override void Dispose(bool disposing) {
        if (disposing) {
            detectionCancellation?.Cancel();
            confirmationFont?.Dispose();
        }
        base.Dispose(disposing);
    }

    private void UpdateDialogSize() {
        if (sizingDialog || buttons == null)
            return;

        sizingDialog = true;
        try {
            Rectangle workingArea = Screen.FromControl(this).WorkingArea;
            Size chrome = SizeFromClientSize(Size.Empty);
            int screenMargin = LogicalToDeviceUnits(16);
            int maxWidth = Math.Max(1, workingArea.Width - chrome.Width - (screenMargin * 2));
            int maxHeight = Math.Max(1, workingArea.Height - chrome.Height - (screenMargin * 2));
            int minimumWidth = Math.Min(LogicalToDeviceUnits(MinimumClientWidth), maxWidth);
            int minimumHeight = Math.Min(LogicalToDeviceUnits(MinimumClientHeight), maxHeight);
            MinimumSize = SizeFromClientSize(new Size(minimumWidth, minimumHeight));
            int labelWidth = layout.Controls.OfType<Label>()
                .Select(label => label.GetPreferredSize(Size.Empty).Width + label.Margin.Right)
                .DefaultIfEmpty(0).Max();
            layout.ColumnStyles[0].Width = Math.Max(LogicalToDeviceUnits(145), labelWidth);
            int choiceWidth = api.Items.Cast<object>().Select(api.GetItemText)
                .Concat(build.Items.Cast<object>().Select(build.GetItemText))
                .Select(text => TextRenderer.MeasureText(text, Font).Width).DefaultIfEmpty(0).Max();
            int preferredWidth = frame.Padding.Horizontal + (int)layout.ColumnStyles[0].Width +
                choiceWidth + LogicalToDeviceUnits(48);
            preferredWidth = Math.Max(preferredWidth, buttons.PreferredSize.Width + frame.Padding.Horizontal);
            int width = Math.Clamp(preferredWidth, minimumWidth, maxWidth);
            int preferredHeight;
            do {
                ClientSize = new Size(width, ClientSize.Height);
                frame.PerformLayout();
                SizeContent();
                preferredHeight = PreferredClientHeight();
                if (preferredHeight <= maxHeight || width == maxWidth)
                    break;

                width = Math.Min(width + LogicalToDeviceUnits(80), maxWidth);
            }
            while (true);

            if (preferredHeight > maxHeight && warningPanel.Visible) {
                int availableHeight = Math.Max(1, warningText.Height - (preferredHeight - maxHeight));
                SizeContent(availableHeight);
                preferredHeight = PreferredClientHeight();
            }

            ClientSize = new Size(width, Math.Clamp(preferredHeight, minimumHeight, maxHeight));
            frame.PerformLayout();
            contentViewport.PerformLayout();
            if (Visible) {
                Location = new Point(
                    Math.Clamp(Left, workingArea.Left, Math.Max(workingArea.Left, workingArea.Right - Width)),
                    Math.Clamp(Top, workingArea.Top, Math.Max(workingArea.Top, workingArea.Bottom - Height)));
            }
        } finally {
            sizingDialog = false;
        }
    }

    private int PreferredClientHeight() =>
        layout.PreferredSize.Height + buttons.PreferredSize.Height + buttons.Margin.Vertical + frame.Padding.Vertical
        + (replacementWarning.Visible ? replacementWarning.Height + replacementWarning.Margin.Vertical : 0);

    private void SizeContent(int? warningHeightLimit = null) {
        foreach (ComboBox selector in new ComboBox[] { api, build }) {
            selector.ItemHeight = Math.Max(LogicalToDeviceUnits(26), selector.Font.Height + LogicalToDeviceUnits(8));
            RowStyle row = layout.RowStyles[layout.GetRow(selector)];
            row.SizeType = SizeType.Absolute;
            row.Height = selector.Height + selector.Margin.Vertical;
        }

        int fieldWidth = Math.Max(1, contentViewport.ClientSize.Width - (int)layout.ColumnStyles[0].Width);
        int warningWidth = Math.Max(1, fieldWidth - (int)warningPanel.ColumnStyles[0].Width);
        int lineLimit = warningText.Font.Height * MaximumWarningLines;
        int maxWarningHeight = Math.Min(lineLimit, warningHeightLimit ?? lineLimit);
        int textHeight = TextRenderer.MeasureText(warningText.Text, warningText.Font, new Size(warningWidth, 0),
            TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix).Height;
        warningText.Height = Math.Min(textHeight, maxWarningHeight);
        warningText.ScrollBars = textHeight > maxWarningHeight ? ScrollBars.Vertical : ScrollBars.None;
        detectionHint.MaximumSize = new Size(
            Math.Max(1, fieldWidth - (int)detectionPanel.ColumnStyles[0].Width), 0);
        layout.Width = contentViewport.ClientSize.Width;
        layout.PerformLayout();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e) {
        base.OnDpiChanged(e);
        UpdateDialogSize();
    }

    protected override void OnFontChanged(EventArgs e) {
        base.OnFontChanged(e);
        if (replaceConfirmation != null) {
            Font? previousFont = confirmationFont;
            confirmationFont = new Font(Font, Font.Style | FontStyle.Bold);
            replaceConfirmation.Font = confirmationFont;
            previousFont?.Dispose();
        }
        UpdateDialogSize();
    }
}
