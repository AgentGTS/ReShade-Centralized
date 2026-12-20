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
    private bool viewRefreshPending;

    private void UpdateOperationControls(bool starting = false) {
        bool busy = operationCancellation != null;
        bool ready = storageReady && !viewRefreshPending;
        bool retry = !busy && !ready && !starting;
        tabs.Enabled = !IsClosing && (!busy || !storageReady);
        for (int index = 0; index <= SettingsTabIndex; index++)
            tabs.TabPages[index].Enabled = ready;

        runtimeUpdateButton.Enabled = ready && !busy && !IsClosing && runtimeUpdateCancellation == null;
        cancelButton.Text = retry ? "Retry" : "Cancel";
        cancelButton.Enabled = !IsClosing && (retry || operationCancellation is { IsCancellationRequested: false });
        chooseStorageButton.Visible = retry && storage.State == null && !IsClosing;
    }

    private string? ShowStorageSetup() {
        using var setup = new SetupDialog();
        return setup.ShowDialog(this) == DialogResult.OK ? setup.CentralRoot : null;
    }

    private async Task LoadStorageAsync(string? replacementDirectory = null) {
        bool closeAfterSetup = false;
        await RunOperationAsync(StorageLoadingIndicator.Description, async cancellationToken => {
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
        if (operationCancellation != null || IsClosing)
            return;

        using var currentOperation = new CancellationTokenSource();
        operationCancellation = currentOperation;
        CancellationToken token = currentOperation.Token;
        ManagerState? previousState = storage.State;
        List<ShaderPackage> previousCatalog = catalog;
        bool reportAfterRefresh = !storageReady || viewRefreshPending;
        OperationResult result = OperationResult.Failed;

        try {
            var loadingProgress = BeginOperation(description, currentOperation);
            result = await RunStepAsync(() => action(token), "Cancelled. Completed work was kept.");
            if (IsClosing)
                return;

            // Each committed change replaces the state, even in a partially completed batch.
            if (storageReady && (!ReferenceEquals(storage.State, previousState)
                || !ReferenceEquals(catalog, previousCatalog)))
                viewRefreshPending = true;

            if (result == OperationResult.Cancelled || (result == OperationResult.Failed && !storageReady))
                return;

            if (result == OperationResult.Failed && !viewRefreshPending) {
                // A failed validation can reveal changed runtime files without committing new state.
                await RunStepAsync(async () => {
                    await RefreshRuntimeHealthAsync(token);
                    RefreshRuntimeUpdateNotice();
                }, "Runtime check cancelled.");
                return;
            }

            if (result == OperationResult.Completed && !reportAfterRefresh && reportCompletion)
                WriteLog("Finished: " + description);

            OperationResult refresh = await RunStepAsync(() => RefreshViewAsync(token, loadingProgress),
                storageReady ? "View refresh cancelled. Completed work was kept." : "Loading cancelled.");
            if (refresh == OperationResult.Completed)
                viewRefreshPending = false;
            if (result == OperationResult.Completed)
                result = refresh;
            if (result == OperationResult.Completed && reportAfterRefresh && reportCompletion)
                WriteLog("Finished: " + description);
        } catch (Exception error) {
            result = OperationResult.Failed;
            ReportError(error);
        } finally {
            operationCancellation = null;
            FinishOperation(result);
        }

        async Task<OperationResult> RunStepAsync(Func<Task> step, string cancellationMessage) {
            try {
                token.ThrowIfCancellationRequested();
                await step();
                return OperationResult.Completed;
            } catch (OperationCanceledException error) when (token.IsCancellationRequested
                || error.CancellationToken == token || IsClosing) {
                WriteLog(cancellationMessage);
                return OperationResult.Cancelled;
            } catch (Exception error) {
                ReportError(error);
                return OperationResult.Failed;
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
            if (!storageReady)
                storage.ResetForRetry();
            storageLoading.EndLoading(loadingFailure);
        }

        UpdateOperationControls();
        if (!closeAfterOperation)
            UpdateActionAvailability();
        statusLabel.Text = status;
        if (viewRefreshPending && !IsClosing)
            WriteLog("Completed changes were kept. Choose Retry to refresh the view.");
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
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new("Checking runtime and Vulkan"));
            var versions = InspectRuntimes(state);
            cancellationToken.ThrowIfCancellationRequested();
            var inspection = vulkan.Inspect(state);
            cancellationToken.ThrowIfCancellationRequested();
            List<GameDisplayRow> rows = PrepareGames(state, packages, cancellationToken, progress, inspection);
            return (inventory, rows, versions, inspection);
        }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (IsClosing)
            return;

        storageLoading.Report(new("Preparing the grid"));
        storageLabel.Text = state.Paths.Root;
        installedVersions = versions;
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
