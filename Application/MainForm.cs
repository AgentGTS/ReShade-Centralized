namespace ReShadeCentralized;

public sealed partial class MainForm : Form {
    private const int GamesTabIndex = 0;
    private const int SettingsTabIndex = 2;
    private const int CreditsTabIndex = 4;

    private static readonly Font sectionTitleFont = new(DarkTheme.BodyFont, FontStyle.Bold);

    private readonly CentralStorage storage;
    private readonly Downloads downloads = new();
    private readonly VulkanService vulkan;
    private readonly GameLibrary games;
    private readonly RuntimeInstaller runtimes;
    private readonly ShaderCatalog shaderCatalog;
    private readonly ShaderLibrary shaders;
    private readonly NavigationTabs tabs = new() { Dock = DockStyle.Fill };

    private readonly TextBox activityLog = new() {
        Multiline = true,
        ReadOnly = true,
        Dock = DockStyle.Fill,
        Font = DarkTheme.MonospaceFont,
        WordWrap = false,
        ScrollBars = ScrollBars.Both
    };

    private readonly Label statusLabel = new() {
        Dock = DockStyle.Fill,
        AutoEllipsis = true,
        TextAlign = ContentAlignment.MiddleLeft,
        Margin = Padding.Empty
    };

    private readonly List<(Button Button, Func<bool> IsAvailable)> actionAvailability = [];
    private readonly IProgress<string> progress;
    private bool IsFormUnavailable => IsDisposed || Disposing;
    private bool IsClosing => closeAfterOperation || IsFormUnavailable;

    public MainForm(string applicationDirectory, ILayerRegistry registry) {
        storage = new(new StateStore(applicationDirectory), registry);
        vulkan = new(registry);
        games = new(storage, vulkan);
        runtimes = new(storage, vulkan, downloads);
        shaderCatalog = new(downloads, storage.Store);
        shaders = new(storage, downloads);

        using (Stream icon = typeof(MainForm).Assembly.GetManifestResourceStream("ReShadeCentralized.AppIcon.ico")!) {
            Icon = new Icon(icon);
        }

        Text = "ReShade Centralized";
        ClientSize = new(1080, 760);
        MinimumSize = new(900, 650);
        StartPosition = FormStartPosition.CenterScreen;
        Font = DarkTheme.BodyFont;
        AutoScaleMode = AutoScaleMode.Dpi;
        progress = new Progress<string>(WriteLog);
        storage.Warning += message => progress.Report(message);

        TableLayoutPanel root = DialogLayout.FillTable(1, new(SizeType.Percent, 100), new(SizeType.AutoSize));
        root.Padding = new Padding(24);
        Controls.Add(root);
        root.Controls.Add(tabs);

        TableLayoutPanel footer = DialogLayout.FillTable(6);
        footer.AutoSize = true;
        footer.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        footer.Margin = new Padding(0, 12, 0, 0);
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int column = 1; column < footer.ColumnCount; column++)
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        footer.Controls.Add(statusLabel, 0, 0);
        BuildRuntimeUpdateNotice(footer);
        footer.Controls.Add(runtimeStatusLabel, 2, 0);
        footer.Controls.Add(DialogLayout.CommandBar(cancelButton, chooseStorageButton), 3, 0);

        var helpButton = new FlatButton("?") {
            AutoSize = false,
            Size = new Size(36, 36),
            Padding = Padding.Empty,
            Margin = new Padding(8, 0, 0, 0),
            Dock = DockStyle.Fill,
            AccessibleName = "Help",
            AccessibleDescription = "Open the user guide. Shortcut: F1."
        };
        helpButton.Click += (_, _) => ShowHelp();
        footer.Controls.Add(runtimeUpdateButton, 4, 0);
        footer.Controls.Add(helpButton, 5, 0);

        HelpRequested += (_, e) => {
            ShowHelp();
            e.Handled = true;
        };
        root.Controls.Add(footer);

        cancelButton.Click += async (_, _) => {
            if (operationCancellation != null) {
                cancelButton.Enabled = false;
                operationCancellation.Cancel();
            } else if (!storageReady)
                await LoadStorageAsync();
            else if (viewRefreshPending)
                await RunOperationAsync("Refreshing view", _ => Task.CompletedTask);
        };
        chooseStorageButton.Click += async (_, _) => {
            if (ShowStorageSetup() is { } folder)
                await LoadStorageAsync(folder);
        };
        BuildGames();
        BuildPackages();
        BuildSettings();

        vulkanBuildSelector.SelectedIndexChanged += (_, _) => RefreshVulkanBuildStatus();
        TableLayoutPanel activity = CreatePage("Activity");
        activity.Controls.Add(activityLog, 0, 0);
        activity.SetRowSpan(activityLog, 3);
        BuildCredits();
        tabs.SelectedIndexChanged += OnSelectedTabChanged;
        Shown += async (_, _) => await LoadStorageAsync();

        FormClosing += CloseWhenIdle;
        DarkTheme.Apply(this);
        UpdateOperationControls(starting: true);
        statusLabel.Text = StorageLoadingIndicator.Description;
        storageLoading.BeginLoading();
    }

    protected override void Dispose(bool disposing) {
        if (disposing) {
            gameWarningRefreshCancellation?.Cancel();
            runtimeUpdateCancellation?.Cancel();
            runtimeUpdateToolTip.Dispose();
            shutdownDeadline.Dispose();
            downloads.Dispose();
            storage.Dispose();
            Icon?.Dispose();
        }
        base.Dispose(disposing);
    }

    private async void OnSelectedTabChanged(object? sender, EventArgs e) {
        if (tabs.SelectedIndex == GamesTabIndex) {
            await RefreshGameWarningsAsync();
            return;
        }

        gameWarningRefreshCancellation?.Cancel();
        if (tabs.SelectedIndex == SettingsTabIndex)
            await RefreshVulkanStatusAsync();
        else if (tabs.SelectedIndex == CreditsTabIndex)
            RefreshCredits();
    }

    private void ShowHelp() {
        if (closeAfterOperation)
            return;

        using var dialog = new HelpDialog();
        dialog.ShowDialog(this);
    }

    private Button CreateActionButton(
        string label,
        Func<Task> action,
        bool primary = false,
        Func<bool>? isAvailable = null) {
        var button = new FlatButton(label, primary);

        if (isAvailable != null) {
            actionAvailability.Add((button, isAvailable));
            button.Enabled = isAvailable();
        }

        button.Click += async (_, _) => await RunUiActionAsync(action);
        return button;
    }

    private async Task RunUiActionAsync(Func<Task> action) {
        try {
            await action();
        } catch (Exception error) {
            ReportError(error);
        }
    }

    private bool ConfirmWarning(string message, string title, MessageBoxButtons buttons = MessageBoxButtons.YesNo) =>
        MessageBox.Show(this, message, title, buttons, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2)
            is DialogResult.Yes or DialogResult.OK;

    private void UpdateActionAvailability() {
        if (operationCancellation != null || IsFormUnavailable)
            return;

        foreach ((Button button, Func<bool> isAvailable) in actionAvailability) {
            button.Enabled = isAvailable();
        }
    }

    private TableLayoutPanel CreatePage(string tabName) {
        var page = new TabPage(tabName) { Padding = new Padding(20) };
        tabs.TabPages.Add(page);

        TableLayoutPanel layout = DialogLayout.FillColumn(
            new(SizeType.AutoSize), new(SizeType.Percent, 100), new(SizeType.AutoSize));
        layout.Margin = Padding.Empty;
        page.Controls.Add(layout);
        return layout;
    }

    private static void CreateSection(TableLayoutPanel parent, string title, params Control[] content) {
        TableLayoutPanel section = DialogLayout.FillColumn();
        section.AutoSize = true;
        section.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        section.Padding = new Padding(18);
        section.Margin = new Padding(0, 0, 0, 16);
        section.BackColor = DarkTheme.Raised;
        section.Paint += (_, e) => DarkTheme.DrawBorder(e.Graphics, section.ClientRectangle, DarkTheme.Border);

        parent.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        parent.Controls.Add(section, 0, parent.RowCount++);
        Control heading = new Label {
            Text = title,
            Font = sectionTitleFont,
            AutoSize = true
        };
        foreach (Control control in content.Prepend(heading)) {
            control.Dock = DockStyle.Fill;
            control.Margin = new Padding(0, 0, 0, 12);
            section.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            section.Controls.Add(control, 0, section.RowCount++);
        }
    }
}
