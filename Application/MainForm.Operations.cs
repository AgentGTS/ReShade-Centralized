#if DEBUG
using System.Threading.Channels;
#endif

namespace ReShadeCentralized;

public sealed partial class MainForm {
#if DEBUG
    private static readonly ChannelWriter<string> debugConsole = StartDebugConsole();

    private static ChannelWriter<string> StartDebugConsole() {
        var messages = Channel.CreateBounded<string>(new BoundedChannelOptions(256) {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        _ = Task.Run(async () => {
            try {
                await foreach (string message in messages.Reader.ReadAllAsync()) {
                    Console.WriteLine(message);
                }
            } catch (Exception error) when (error is IOException or ObjectDisposedException) {
                messages.Writer.TryComplete();
            }
        });
        return messages.Writer;
    }
#endif

    private readonly FlatButton cancelButton = new("Cancel") {
        Enabled = false,
        Margin = Padding.Empty
    };

    private readonly FlatButton chooseStorageButton = new("Choose folder...") {
        Visible = false,
        Margin = new Padding(8, 0, 0, 0)
    };
    private CancellationTokenSource? operationCancellation;
    private readonly ShutdownDeadline shutdownDeadline = new();
    private bool closeAfterOperation;

    private readonly StorageLoadingIndicator storageLoading = new();
    private bool storageReady;

    private void UpdateOperationControls(bool starting = false) {
        bool busy = operationCancellation != null;
        bool retry = !busy && !storageReady && !starting;
        tabs.Enabled = !IsClosing && (!busy || !storageReady);
        for (int index = 0; index <= SettingsTabIndex; index++)
            tabs.TabPages[index].Enabled = storageReady;

        runtimeUpdateButton.Enabled = storageReady && !IsClosing && runtimeUpdateCancellation == null;
        cancelButton.Text = retry ? "Retry" : "Cancel";
        cancelButton.Enabled = !IsClosing && (busy || retry);
        chooseStorageButton.Visible = retry && storage.State == null && !IsClosing;
    }

    private string? ShowStorageSetup() {
        using var setup = new SetupDialog();
        return setup.ShowDialog(this) == DialogResult.OK ? setup.CentralRoot : null;
    }

    private async Task LoadStorageAsync(string? replacementDirectory = null) {
        bool closeAfterSetup = false;
        await RunOperationAsync(StorageLoadingIndicator.Description, async cancellationToken => {
            if (storage.State == null)
                await storage.OpenAsync(replacementDirectory, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            if (storage.State == null) {
                if (ShowStorageSetup() is not { } folder) {
                    closeAfterSetup = true;
                    throw new OperationCanceledException(cancellationToken);
                }
                await storage.OpenAsync(folder, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            storageLoading.Report(new("Loading shader catalog"));
            catalog = await Task.Run(() => shaderCatalog.CatalogAsync(progress, cancellationToken), cancellationToken);
        });

        if (closeAfterSetup && !IsDisposed)
            Close();
    }

    private async Task RunOperationAsync(
        string description,
        Func<CancellationToken, Task> action,
        bool reportCompletion = true) {
        if (operationCancellation != null || IsFormUnavailable)
            return;

        using var currentOperation = new CancellationTokenSource();
        operationCancellation = currentOperation;
        OperationResult result = OperationResult.Failed;
        bool refreshed = false;

        try {
            var loadingProgress = BeginOperation(description, currentOperation);
            CancellationToken token = currentOperation.Token;
            await action(token);
            token.ThrowIfCancellationRequested();
            if (IsFormUnavailable)
                throw new OperationCanceledException();

            await RefreshViewAsync(token, loadingProgress);
            refreshed = true;
            token.ThrowIfCancellationRequested();
            result = OperationResult.Completed;
            if (reportCompletion)
                WriteLog("Finished: " + description);
        } catch (OperationCanceledException error) when (currentOperation.IsCancellationRequested
            || error.CancellationToken == currentOperation.Token || IsClosing) {
            result = OperationResult.Cancelled;
            WriteLog("Cancelled. Completed work was kept; unfinished changes were rolled back.");
        } catch (Exception error) {
            ReportError(error);
        } finally {
            try {
                if (!refreshed && storageReady && !IsClosing)
                    await RunUiActionAsync(() => RefreshViewAsync(CancellationToken.None));
            } finally {
                operationCancellation = null;
                FinishOperation(result);
            }
        }
    }

    private IProgress<StorageLoadProgress>? BeginOperation(
        string description, CancellationTokenSource currentOperation) {
        gameWarningRefreshCancellation?.Cancel();
        UpdateOperationControls();
        WriteLog(description);

        if (storageReady)
            return null;

        storageLoading.BeginLoading();
        storageLoading.BringToFront();
        return new Progress<StorageLoadProgress>(value => {
            if (!IsDisposed && !closeAfterOperation && ReferenceEquals(operationCancellation, currentOperation))
                storageLoading.Report(value);
        });
    }

    private void FinishOperation(OperationResult result) {
        if (IsFormUnavailable)
            return;

        (string status, string? loadingFailure) = result switch {
            OperationResult.Completed => ("Ready", null),
            OperationResult.Cancelled => ("Cancelled", "Loading cancelled"),
            _ => ("Operation failed", "Central storage unavailable")
        };
        if (!storageReady) {
            storageReady = result == OperationResult.Completed;
            storageLoading.EndLoading(loadingFailure);
        }

        UpdateOperationControls();
        if (!closeAfterOperation)
            UpdateActionAvailability();
        statusLabel.Text = status;
        if (closeAfterOperation)
            BeginInvoke(Close);
    }

    private void CloseWhenIdle(object? sender, FormClosingEventArgs e) {
        runtimeUpdateCancellation?.Cancel();
        if (!closeAfterOperation || operationCancellation != null)
            shutdownDeadline.Request();

        if (operationCancellation is not { } activeOperation)
            return;

        e.Cancel = true;
        closeAfterOperation = true;
        Text = "Closing ReShade Centralized - close again to exit immediately";
        UpdateOperationControls();
        activeOperation.Cancel();
        storageLoading.Report(new("Closing; close again to exit immediately"));
        WriteLog("Closing; close again to exit immediately. Waiting briefly for active work to stop.");
    }

    private enum OperationResult {
        Failed,
        Completed,
        Cancelled
    }

    private void WriteLog(string text) {
        if (IsFormUnavailable)
            return;

        if (activityLog.TextLength > 100000)
            activityLog.Text = activityLog.Text[^80000..];

        string message = DateTime.Now.ToString("HH:mm:ss") + "  " + text;
        activityLog.AppendText(message + Environment.NewLine);
#if DEBUG
        debugConsole.TryWrite(message);
#endif
        string summary = text.Length > 100 ? text[..100] + "\u2026" : text;
        statusLabel.Text = summary.Replace('\r', ' ').Replace('\n', ' ');
    }

    private void ReportError(Exception error) {
        if (IsFormUnavailable)
            return;

        WriteLog("Failed: " + error);
        if (closeAfterOperation)
            return;

        MessageBox.Show(
            this,
            UserErrors.Describe(error) + "\n\nTechnical details are in Activity.",
            error is InvalidOperationException or ArgumentException ? "Action unavailable" : "Operation failed",
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
    }

    private async Task RefreshViewAsync(
        CancellationToken cancellationToken, IProgress<StorageLoadProgress>? progress = null) {
        ManagerState state = storage.RequireState();
        List<ShaderPackage> packages = catalog;
        var (inventory, rows, versions, inspection) = await Task.Run(() => {
            ShaderInventory inventory = ShaderFiles.InspectPackages(state, cancellationToken,
                StorageLoadProgress.ThrottledReporter(progress, "Checking shader packages"));
            List<GameDisplayRow> rows = PrepareGames(state, packages, cancellationToken, inventory, progress);
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new("Checking runtime and Vulkan"));
            var versions = RuntimeService.Builds.ToDictionary(build => build,
                build => GetInstalledRuntimeVersion(state, build));
            return (inventory, rows, versions, vulkan.Inspect(state));
        }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (IsClosing)
            return;

        storageLoading.Report(new("Preparing the grid"));
        storageLabel.Text = state.Paths.Root;
        installedVersions = versions;
        versionsLabel.Text = string.Join("   \u2022   ",
            versions.Select(item => $"{DisplayNames.For(item.Key)}: {item.Value}"));
        runtimeStatusLabel.Text = $"Standard: {versions[RuntimeBuild.Standard]}   |   " +
            $"Add-on: {versions[RuntimeBuild.FullAddon]}";
        RefreshRuntimeUpdateNotice();
        if (lastVulkanBuild != state.VulkanBuild)
            vulkanBuildSelector.SelectedItem = state.VulkanBuild;
        lastVulkanBuild = state.VulkanBuild;
        RefreshVulkanStatus(inspection);
        ApplyGames(rows);
        RefreshPackages(state, inventory);
        if (tabs.SelectedIndex == CreditsTabIndex)
            RefreshCredits();
    }
}
