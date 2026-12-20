using System.Diagnostics;

namespace ReShadeCentralized;

public sealed partial class MainForm {
    private readonly Label storageLabel = new() {
        AutoSize = true,
        MaximumSize = new Size(800, 0)
    };

    private readonly Label versionsLabel = new() {
        AutoSize = true
    };

    private readonly Label runtimeStatusLabel = new() {
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        AccessibleName = "Installed ReShade",
        Margin = new Padding(3, 0, 16, 0)
    };

    private readonly DarkComboBox vulkanBuildSelector = new() {
        DropDownStyle = ComboBoxStyle.DropDownList,
        Anchor = AnchorStyles.Left,
        AccessibleName = "Preferred build for app-owned Vulkan layers",
        Width = 260,
        Margin = new Padding(0, 0, 8, 8)
    };

    private readonly VulkanGamesList vulkanGamesList = new() {
        AccessibleName = "Existing Vulkan consumers",
        Width = 800,
        Height = 105
    };

    private readonly Label vulkanStatusLabel = new() {
        AutoSize = true,
        Dock = DockStyle.Fill,
        AccessibleName = "Vulkan registration status",
        Margin = Padding.Empty
    };

    private readonly Panel vulkanWarningIcon = new() {
        Size = new Size(16, 16),
        Margin = new Padding(0, 2, 8, 0),
        AccessibleName = "Warning"
    };

    private RuntimeBuild? lastVulkanBuild;
    private bool refreshingVulkanStatus;
    private VulkanInspection? latestVulkanInspection;
    private string? lastVulkanInspectionError;

    private void BuildSettings() {
        TableLayoutPanel layout = CreatePage("Runtime & storage");
        var viewport = new Panel {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            Margin = Padding.Empty
        };

        TableLayoutPanel sections = DialogLayout.FillColumn();
        sections.Dock = DockStyle.Top;
        sections.AutoSize = true;
        sections.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        sections.Padding = new Padding(0, 0, 8, 0);
        viewport.Controls.Add(sections);
        layout.Controls.Add(viewport, 0, 0);
        layout.SetRowSpan(viewport, 3);

        CreateSection(sections, "ReShade runtime", versionsLabel, DialogLayout.CommandBar(
            CreateActionButton("Update ReShade", OnUpdateReShadeAsync, primary: true),
            CreateActionButton("Import downloaded installers...", ImportRuntimeAsync)));

        var vulkanStatus = new TableLayoutPanel {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2
        };
        vulkanStatus.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        vulkanStatus.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        vulkanWarningIcon.Paint += (_, e) => e.Graphics.DrawIcon(SystemIcons.Warning,
            vulkanWarningIcon.ClientRectangle);
        vulkanStatus.Controls.Add(vulkanWarningIcon, 0, 0);
        vulkanStatus.Controls.Add(vulkanStatusLabel, 1, 0);
        vulkanStatus.SizeChanged += (_, _) => vulkanStatusLabel.MaximumSize =
            new Size(Math.Max(1, vulkanStatus.ClientSize.Width - LogicalToDeviceUnits(24)), 0);
        vulkanBuildSelector.Items.AddRange(RuntimeService.Builds.Cast<object>().ToArray());
        vulkanBuildSelector.SelectedItem = RuntimeBuild.Standard;

        CreateSection(sections, "Vulkan \u2014 all games", vulkanStatus,
            DialogLayout.CommandBar(vulkanBuildSelector, CreateActionButton("Apply / repair", OnApplyRepairVulkanAsync),
                CreateActionButton("Remove app-owned layers...", OnRemoveVulkanLayersAsync,
                    isAvailable: () => storage.State is { OwnedVulkanRegistrations.Count: > 0 } state
                        && !state.Games.Any(game => game.Api == RenderApi.Vulkan))));

        CreateSection(sections, "Vulkan games", vulkanGamesList,
            DialogLayout.CommandBar(CreateActionButton("Manage game...", OnAdoptSelectedGameAsync,
                isAvailable: () => vulkanGamesList.SelectedItem is VulkanGameEntry { IsManaged: false })));
        vulkanGamesList.SelectedIndexChanged += (_, _) => UpdateActionAvailability();

        CreateSection(sections, "Central storage", storageLabel,
            DialogLayout.CommandBar(CreateActionButton("Open central folder",
                () => OpenFolder(storage.RequireState().Paths.Root))));
    }

    private async Task ImportRuntimeAsync() {
        const string installerFilter = "ReShade installer|*.exe";
        string? standard = DialogLayout.PickFile(this, installerFilter, "Select the standard official ReShade installer");
        if (standard == null)
            return;

        string? addon = DialogLayout.PickFile(this, installerFilter,
            $"Select the official {DisplayNames.For(RuntimeBuild.FullAddon)} ReShade installer");
        if (addon == null)
            return;

        await RunOperationAsync(
            "Importing ReShade installers",
            cancellationToken => runtimes.ImportRuntimeAsync(standard, addon, cancellationToken));
    }

    private bool CanRefreshVulkanStatus() =>
        tabs.SelectedIndex == SettingsTabIndex && operationCancellation == null && storageReady && !viewRefreshPending
        && !IsClosing;

    private async Task RefreshVulkanStatusAsync() {
        if (refreshingVulkanStatus || !CanRefreshVulkanStatus() || storage.State is not { } state)
            return;

        refreshingVulkanStatus = true;
        try {
            VulkanInspection inspection = await Task.Run(() => vulkan.Inspect(state));
            if (ReferenceEquals(storage.State, state) && CanRefreshVulkanStatus())
                RefreshVulkanStatus(inspection);
        } catch (Exception error) {
            if (CanRefreshVulkanStatus())
                WriteLog("Could not refresh Vulkan status: " + error.Message);
        } finally {
            refreshingVulkanStatus = false;
        }
    }

    private void RefreshVulkanStatus(VulkanInspection inspection) {
        latestVulkanInspection = inspection;
        RenderVulkanBuildStatus(inspection);

        ManagerState? state = storage.State;
        HashSet<string>? managed = state?.Games.Where(game => game.Api == RenderApi.Vulkan)
            .Select(game => LocalFiles.NormalizePath(game.Executable))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        vulkanGamesList.SetEntries(inspection.Consumers.Select(executable => new VulkanGameEntry(
            executable,
            managed is { Count: > 0 } && VulkanService.NormalizeConsumerPath(executable) is { } path
                && managed.Contains(path))));

        vulkanGamesList.Parent!.Visible = vulkanGamesList.Items.Count > 0;
        if (inspection.Error != null && inspection.Error != lastVulkanInspectionError)
            WriteLog("Vulkan registration check: " + inspection.Error);

        lastVulkanInspectionError = inspection.Error;
        UpdateActionAvailability();
    }

    private void RefreshVulkanBuildStatus() {
        if (operationCancellation == null && latestVulkanInspection is { } inspection)
            RenderVulkanBuildStatus(inspection);
    }

    private void RenderVulkanBuildStatus(VulkanInspection inspection) {
        ManagerState? state = storage.State;
        bool pendingBuild = state != null && vulkanBuildSelector.SelectedItem is RuntimeBuild selectedBuild
            && selectedBuild != state.VulkanBuild;
        bool applied = inspection.IsApplied && !pendingBuild;

        vulkanStatusLabel.Text = inspection.Message;
        if (pendingBuild)
            vulkanStatusLabel.Text += inspection.HasExternalLayers
                ? " Apply / repair leaves external layers on their existing build."
                : " Choose Apply / repair to use the selected build.";
        vulkanStatusLabel.ForeColor = applied || SystemInformation.HighContrast
            ? DarkTheme.Muted : Color.FromArgb(242, 199, 91);
        vulkanWarningIcon.Visible = !applied;
    }

    private static Task OpenFolder(string path) {
        Process.Start(new ProcessStartInfo("explorer.exe") {
            UseShellExecute = true,
            ArgumentList = { path }
        });
        return Task.CompletedTask;
    }

    private Task OnUpdateReShadeAsync() =>
        RunOperationAsync("Updating ReShade", async cancellationToken => {
            await runtimes.UpdateRuntimeAsync(progress, cancellationToken);
            // Both deployed versions were checked against this release before the transaction committed.
            runtimeUpdateCancellation?.Cancel();
            runtimeUpdateCancellation = null;
            latestRuntimeVersion = Version.Parse(storage.RequireState().RuntimeVersions[RuntimeBuild.Standard]);
            checkedForUpdates = true;
            if (!IsClosing)
                runtimeUpdateLabel.Visible = false;
        });

    private async Task OnRemoveVulkanLayersAsync() {
        if (!ConfirmWarning(
            "Remove this app's shared Vulkan layer registrations?\n\n" +
            "Games outside the app that share this layer may lose ReShade. " +
            "Removal is blocked if games are still recorded as using it. " +
            "Other installers' registrations and all runtime files will be kept.",
            "Remove app-owned Vulkan layers"))
            return;

        await RunOperationAsync("Removing app-owned Vulkan layers", async cancellationToken => {
            VulkanRemovalResult result = await vulkan.RemoveVulkanSupportAsync(storage, cancellationToken);
            WriteLog($"Removed {result.RemovedCount} app-owned Vulkan layer registrations. Runtime files were kept.");

            foreach (string preserved in result.Preserved) {
                WriteLog("Kept: " + preserved);
            }
        });
    }

    private Task OnApplyRepairVulkanAsync() =>
        RunOperationAsync(
            "Applying the Vulkan build preference to app-owned layers",
            cancellationToken => vulkan.SetVulkanBuildAsync(
                storage,
                (RuntimeBuild)vulkanBuildSelector.SelectedItem!,
                cancellationToken));

    private async Task OnAdoptSelectedGameAsync() {
        if (vulkanGamesList.SelectedItem is not VulkanGameEntry { IsManaged: false } entry)
            return;

        string executablePath = entry.Executable;
        var game = new GameProfile {
            Name = Path.GetFileName(executablePath),
            Executable = executablePath,
            Api = RenderApi.Vulkan
        };
        await ShowGameDialogAsync("Adopting Vulkan game", game);
    }

    private static Dictionary<RuntimeBuild, InstalledRuntime> InspectRuntimes(ManagerState state) =>
        RuntimeService.Builds.ToDictionary(build => build, build => RuntimeService.InspectInstalled(state, build));

    private async Task RefreshRuntimeHealthAsync(CancellationToken cancellationToken) {
        ManagerState state = storage.RequireState();
        var versions = await Task.Run(() => InspectRuntimes(state), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (ReferenceEquals(state, storage.State) && !IsClosing)
            installedVersions = versions;
    }

    private Dictionary<RuntimeBuild, InstalledRuntime> installedVersions = [];
    private readonly ToolTip runtimeUpdateToolTip = new();
    private readonly RefreshButton runtimeUpdateButton = new() {
        AccessibleName = "Check for ReShade updates",
        AccessibleDescription = "Check reshade.me for available ReShade installers."
    };

    private readonly LinkLabel runtimeUpdateLabel = new() {
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Visible = false,
        LinkColor = DarkTheme.Accent,
        ActiveLinkColor = DarkTheme.Accent,
        VisitedLinkColor = DarkTheme.Accent,
        DisabledLinkColor = DarkTheme.Muted,
        LinkBehavior = LinkBehavior.HoverUnderline,
        ForeColor = DarkTheme.Muted,
        Margin = new Padding(0, 0, 12, 0),
        AccessibleName = "ReShade update status"
    };

    private CancellationTokenSource? runtimeUpdateCancellation;
    private Version? latestRuntimeVersion;
    private bool checkedForUpdates;

    private void BuildRuntimeUpdateNotice(TableLayoutPanel footer) {
        footer.Controls.Add(runtimeUpdateLabel, 1, 0);
        runtimeUpdateLabel.LinkClicked += (_, _) => {
            if (operationCancellation == null && storageReady && !IsClosing)
                tabs.SelectedIndex = SettingsTabIndex;
        };
        runtimeUpdateButton.Click += async (_, _) => await CheckRuntimeUpdatesAsync();
        runtimeUpdateToolTip.SetToolTip(runtimeUpdateButton, "Check for ReShade updates");
    }

    private async Task CheckRuntimeUpdatesAsync() {
        if (runtimeUpdateCancellation != null || operationCancellation != null || !runtimeUpdateButton.Enabled
            || !storageReady || IsClosing)
            return;

        using var cancellation = new CancellationTokenSource();
        runtimeUpdateCancellation = cancellation;
        runtimeUpdateButton.Enabled = false;
        runtimeUpdateLabel.Visible = false;
        Version? latest = null;
        try {
            await RefreshRuntimeHealthAsync(cancellation.Token);
            latest = await RuntimeService.CheckAsync(downloads, cancellation.Token);
        } catch (Exception error) {
            if (!cancellation.IsCancellationRequested)
                WriteLog("Could not check for ReShade updates: " + error.Message);
        } finally {
            if (ReferenceEquals(runtimeUpdateCancellation, cancellation)) {
                runtimeUpdateCancellation = null;
                if (!IsClosing)
                    UpdateOperationControls();
            }
        }

        if (cancellation.IsCancellationRequested || IsClosing)
            return;

        latestRuntimeVersion = latest;
        checkedForUpdates = true;
        RefreshRuntimeUpdateNotice();
    }

    private void RefreshRuntimeUpdateNotice() {
        versionsLabel.Text = string.Join("   \u2022   ", installedVersions.Select(item => {
            InstalledRuntime runtime = item.Value;
            string detail = runtime.Version != null && runtime.Issue != null ? $" ({runtime.Version})" : "";
            return $"{DisplayNames.For(item.Key)}: {runtime}{detail}";
        }));
        runtimeStatusLabel.Text = $"Standard: {installedVersions[RuntimeBuild.Standard]}   |   " +
            $"Add-on: {installedVersions[RuntimeBuild.FullAddon]}";
        if (!checkedForUpdates || runtimeUpdateCancellation != null)
            return;

        var (text, description, link) = UpdateStatus(installedVersions.Values, latestRuntimeVersion);
        runtimeUpdateLabel.Text = text;
        runtimeUpdateLabel.LinkArea = new LinkArea(0, link ? text.Length : 0);
        runtimeUpdateLabel.AccessibleDescription = description;
        runtimeUpdateToolTip.SetToolTip(runtimeUpdateLabel, description);
        runtimeUpdateLabel.Visible = true;
    }

    internal static (string Text, string Description, bool Link) UpdateStatus(
        IEnumerable<InstalledRuntime> installed, Version? latest) {
        if (latest == null)
            return ("ReShade update unavailable", "Check Activity for details and try again.", false);

        const string instructions = "Open Runtime & storage > Update ReShade. Close affected games first.";
        if (installed.All(runtime => runtime is { Version: null, Issue: null }))
            return ($"Get ReShade {latest}", instructions, true);

        bool updateAvailable = false;
        foreach (InstalledRuntime runtime in installed) {
            if (runtime.Issue != null || runtime.Version is not { } version)
                return ("Check runtime files", $"Latest release: {latest}. " + instructions, true);
            updateAvailable |= new Version(version.Major, version.Minor, Math.Max(0, version.Build)) < latest;
        }

        return updateAvailable
            ? ($"ReShade {latest} update available", instructions, true)
            : ("ReShade is up to date", $"Both builds are at or above version {latest}.", false);
    }
}
