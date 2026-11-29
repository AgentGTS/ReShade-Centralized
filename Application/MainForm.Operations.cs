using System.Diagnostics;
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

    private sealed record ViewPresentation(
        ManagerState? State,
        List<GameDisplayRow> Games,
        Dictionary<RuntimeBuild, string> RuntimeVersions,
        VulkanInspection Vulkan,
        Dictionary<string, bool> PackageCompleteness) {
        public (IReadOnlyList<ShaderPackage> Catalog, IReadOnlyDictionary<string, string> Sources)?
            GamePackageSources { get; init; }

        public IReadOnlyDictionary<string, string>? PackageSourcesFor(IReadOnlyList<ShaderPackage> catalog) =>
            GamePackageSources is { } cached && ReferenceEquals(cached.Catalog, catalog) ? cached.Sources : null;
    }

    private ViewPresentation? presentation;
    private bool storageLoadFailed;

    private readonly StorageLoadingIndicator storageLoading = new();
    private bool storageControlsLocked;

    private void SetStorageControlsLocked(bool locked) {
        storageControlsLocked = locked;
        for (int index = 0; index < 3; index++) {
            tabs.TabPages[index].Enabled = !locked;
        }

        runtimeUpdateButton.Enabled = !locked && runtimeUpdateCancellation == null;
    }

    private Task InitializeAsync() => LoadStorageAsync();

    private async Task ChooseStorageAsync() {
        if (!storageLoadFailed || operationCancellation != null || closeAfterOperation || storage.State != null)
            return;

        if (ShowStorageSetup() is { } directory)
            await LoadStorageAsync(directory);
    }

    private string? ShowStorageSetup() {
        using var setup = new SetupDialog();
        return setup.ShowDialog(this) == DialogResult.OK ? setup.CentralRoot : null;
    }

    private async Task LoadStorageAsync(string? replacementDirectory = null) {
        bool closeAfterSetup = false;
        await RunOperationAsync("Loading central storage", async cancellationToken => {
            string? directory = replacementDirectory;
            if (directory == null) {
                await Task.Run(() => storage.Open(cancellationToken), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (storage.State == null) {
                    directory = ShowStorageSetup();
                    if (directory == null) {
                        closeAfterSetup = true;
                        throw new OperationCanceledException(cancellationToken);
                    }
                }
            }

            if (directory != null)
                await storage.InitializeAsync(directory, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            storageLoading.Report(new("Loading shader catalog"));
            catalog = await Task.Run(() => shaderCatalog.CatalogAsync(progress, cancellationToken), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            SynchronizePackageChoices();
        }, showStorageLoading: true);

        if (closeAfterSetup && !IsDisposed)
            Close();
    }

    private async Task RunOperationAsync(
        string description,
        Func<CancellationToken, Task> action,
        bool reportCompletion = true,
        bool showStorageLoading = false) {
        if (operationCancellation != null || IsDisposed || Disposing)
            return;

        using var currentOperation = new CancellationTokenSource();
        operationCancellation = currentOperation;
        OperationResult result = OperationResult.Failed;
        bool presentationApplied = false;

        try {
            IProgress<StorageLoadProgress>? loadingProgress =
                BeginOperation(description, currentOperation, showStorageLoading);
            await action(currentOperation.Token);
            currentOperation.Token.ThrowIfCancellationRequested();
            if (IsDisposed || Disposing)
                throw new OperationCanceledException();

            await RefreshViewAsync(currentOperation.Token, loadingProgress);
            presentationApplied = true;
            currentOperation.Token.ThrowIfCancellationRequested();
            result = OperationResult.Completed;
            if (reportCompletion)
                WriteLog("Finished: " + description);
        } catch (OperationCanceledException error) when (currentOperation.IsCancellationRequested
            || error.CancellationToken == currentOperation.Token || IsDisposed || Disposing || closeAfterOperation) {
            result = OperationResult.Cancelled;
            WriteLog("Cancelled. Completed work was kept; unfinished changes were rolled back.");
        } catch (Exception error) {
            ReportError(error);
        } finally {
            try {
                if (!presentationApplied && !showStorageLoading && !closeAfterOperation && !IsDisposed && !Disposing)
                    await RefreshViewAsync(CancellationToken.None);
            } catch (Exception error) {
                ReportError(error);
            } finally {
                operationCancellation = null;
                FinishOperation(result, showStorageLoading);
            }
        }
    }

    private IProgress<StorageLoadProgress>? BeginOperation(
        string description, CancellationTokenSource currentOperation, bool showStorageLoading) {
        gameWarningRefreshCancellation?.Cancel();
        storageLoadFailed = false;
        if (showStorageLoading)
            SetStorageControlsLocked(true);

        tabs.Enabled = showStorageLoading;
        chooseStorageButton.Visible = false;
        cancelButton.Text = "Cancel";
        cancelButton.Enabled = true;
        WriteLog(description);

        if (!showStorageLoading)
            return null;

        storageLoading.BeginLoading();
        storageLoading.BringToFront();
        return new Progress<StorageLoadProgress>(value => {
            if (!IsDisposed && !closeAfterOperation && ReferenceEquals(operationCancellation, currentOperation))
                storageLoading.Report(value);
        });
    }

    private void FinishOperation(OperationResult result, bool showStorageLoading) {
        if (IsDisposed || Disposing)
            return;

        storageLoadFailed = showStorageLoading && result != OperationResult.Completed;
        if (showStorageLoading) {
            storageLoading.EndLoading(result switch {
                OperationResult.Completed => null,
                OperationResult.Cancelled => "Loading cancelled",
                _ => "Central storage unavailable"
            });
        }

        bool canRetry = storageLoadFailed && !closeAfterOperation;
        cancelButton.Text = storageLoadFailed ? "Retry" : "Cancel";
        cancelButton.Enabled = canRetry;
        chooseStorageButton.Visible = canRetry && storage.State == null;
        if (!closeAfterOperation)
            UpdateActionAvailability();
        tabs.Enabled = !closeAfterOperation;
        statusLabel.Text = result switch {
            OperationResult.Completed => "Ready",
            OperationResult.Cancelled => "Cancelled",
            _ => "Operation failed"
        };

        if (showStorageLoading || closeAfterOperation)
            SetStorageControlsLocked(storageLoadFailed || closeAfterOperation);

        if (closeAfterOperation)
            BeginInvoke(Close);
    }

    private void CloseWhenIdle(object? sender, FormClosingEventArgs e) {
        if (!closeAfterOperation || operationCancellation != null)
            shutdownDeadline.Request();

        if (operationCancellation is not { } activeOperation)
            return;

        e.Cancel = true;
        closeAfterOperation = true;
        Text = "Closing ReShade Centralized - close again to exit immediately";
        SetStorageControlsLocked(true);
        tabs.Enabled = false;
        cancelButton.Enabled = false;
        chooseStorageButton.Visible = false;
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
        if (IsDisposed || Disposing)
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
        if (IsDisposed || Disposing)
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

    private ViewPresentation PrepareView(
        CancellationToken cancellationToken,
        IProgress<StorageLoadProgress>? progress,
        IReadOnlyList<ShaderPackage> packages,
        ViewPresentation? previous) {
        ManagerState? state = storage.State;
        var reportWatch = Stopwatch.StartNew();
        ShaderInventory inventory = ShaderFiles.InspectPackages(state, cancellationToken,
            progress == null ? null : ReportPackageProgress);
        IReadOnlyDictionary<string, string>? knownSources =
            ReferenceEquals(previous?.State, state) ? previous?.PackageSourcesFor(packages) : null;
        var (games, packageSources) =
            PrepareGamesWithInventory(state, cancellationToken, progress, packages, inventory, knownSources);

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new("Checking runtime and Vulkan"));
        Dictionary<RuntimeBuild, string> versions = RuntimeService.Builds
            .ToDictionary(build => build, build => GetInstalledRuntimeVersion(state, build));
        VulkanInspection inspection = vulkan.Inspect(state);

        cancellationToken.ThrowIfCancellationRequested();
        return new(state, games, versions, inspection, inventory.Completeness) {
            GamePackageSources = packageSources == null ? null : (packages, packageSources)
        };

        void ReportPackageProgress(int completed, int total) {
            if (reportWatch.ElapsedMilliseconds < 100 && completed != total)
                return;

            progress!.Report(new("Checking shader packages", completed, total));
            reportWatch.Restart();
        }
    }

    private async Task RefreshViewAsync(
        CancellationToken cancellationToken,
        IProgress<StorageLoadProgress>? progress = null) {
        List<ShaderPackage> currentCatalog = catalog;
        ViewPresentation? previous = presentation;
        ViewPresentation prepared = await Task.Run(
            () => PrepareView(cancellationToken, progress, currentCatalog, previous),
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (!IsDisposed && !Disposing) {
            storageLoading.Report(new("Preparing the grid"));
            ApplyView(prepared);
        }
    }

    private void ApplyView(ViewPresentation prepared) {
        ManagerState? previous = presentation?.State;
        presentation = prepared;
        ManagerState? state = prepared.State;
        Dictionary<RuntimeBuild, string> runtimeVersions = prepared.RuntimeVersions;
        versionsLabel.Text = string.Join("   \u2022   ",
            runtimeVersions.Select(item => $"{DisplayNames.For(item.Key)}: {item.Value}"));
        runtimeStatusLabel.Text = $"Standard: {runtimeVersions[RuntimeBuild.Standard]}   |   " +
            $"Add-on: {runtimeVersions[RuntimeBuild.FullAddon]}";
        RefreshRuntimeUpdateNotice();
        ApplyGames(prepared.Games);
        storageLabel.Text = state?.Paths.Root ?? "Not configured";

        if (state != null && (previous == null || previous.VulkanBuild != state.VulkanBuild
            || !string.Equals(previous.Paths.Root, state.Paths.Root, StringComparison.OrdinalIgnoreCase)))
            vulkanBuildSelector.SelectedItem = state.VulkanBuild;

        RefreshVulkanStatus(prepared.Vulkan);
        FilterPackages();
    }
}
