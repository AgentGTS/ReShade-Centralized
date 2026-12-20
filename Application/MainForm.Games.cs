namespace ReShadeCentralized;

public sealed partial class MainForm {
    private readonly GamesGrid gamesGrid = new();

    private CancellationTokenSource? gameWarningRefreshCancellation;
    private bool HasSelectedGame() => gamesGrid.SelectedRows.Count > 0;

    private void BuildGames() {
        TableLayoutPanel layout = CreatePage("Games");
        FlowLayoutPanel commands = DialogLayout.CommandBar(
            CreateActionButton("Install game...", () => ShowGameDialogAsync("Installing game"), primary: true),
            CreateActionButton("Repair / edit...", EditSelectedAsync, isAvailable: HasSelectedGame),
            CreateActionButton("Unregister", OnRemoveSelectedAsync, isAvailable: HasSelectedGame),
            CreateActionButton("Open profile", () => OpenFolder(GetSelectedGame().Directory),
                isAvailable: HasSelectedGame),
            CreateActionButton("Open game folder", OnOpenGameFolderAsync, isAvailable: () => HasSelectedGame()
                && gamesGrid.SelectedRows[0].Cells["Executable"].Value is string executable
                && Path.IsPathFullyQualified(executable)));

        gamesGrid.SelectionChanged += (_, _) => UpdateActionAvailability();
        gamesGrid.DataBindingComplete += (_, _) => UpdateActionAvailability();
        Activated += async (_, _) => {
            if (tabs.SelectedIndex == GamesTabIndex)
                await RefreshGameWarningsAsync();
        };

        layout.Controls.Add(commands, 0, 0);
        layout.Controls.Add(gamesGrid, 0, 1);
        gamesGrid.Controls.Add(storageLoading);
        gamesGrid.Resize += (_, _) => PositionStorageLoading();
        gamesGrid.ColumnHeadersHeightChanged += (_, _) => PositionStorageLoading();
        PositionStorageLoading();
        gamesGrid.CellDoubleClick += async (_, e) => {
            if (e.RowIndex >= 0)
                await RunUiActionAsync(EditSelectedAsync);
        };
    }

    private GameProfile GetSelectedGame() {
        string? id = gamesGrid.SelectedRows.Count == 1
            ? gamesGrid.SelectedRows[0].Cells["Id"].Value as string
            : null;
        return storage.RequireState().Games.SingleOrDefault(game => game.Id == id) ??
            throw new InvalidOperationException(
                "No game is selected. Open Games and select a row. " +
                "To add a game first, choose Install game.");
    }

    private Task EditSelectedAsync() => ShowGameDialogAsync("Repairing game", GetSelectedGame());

    private async Task ShowGameDialogAsync(string description, GameProfile? game = null) {
        ManagerState state = storage.RequireState();
        using var dialog = new GameDialog(state, game);

        if (dialog.ShowDialog(this) == DialogResult.OK) {
            await RunOperationAsync(
                description,
                cancellationToken => games.InstallAsync(
                    dialog.Result(),
                    cancellationToken,
                    dialog.ReviewedPlan,
                    dialog.ReplacementConfirmed));
        }
    }

    private async Task OnRemoveSelectedAsync() {
        GameProfile game = GetSelectedGame();

        if (!ConfirmWarning(
                "Unregister " + game.Name + "?\n\nClose the game first. This removes its verified injector and config links " +
                "from the game folder, and deletes its selected and default presets inside its central profile.\n\n" +
                "External presets, other profile files, local shaders and shared runtimes are kept. " +
                "Files changed by other tools are preserved and reported.",
                "Unregister ReShade", MessageBoxButtons.OKCancel))
            return;

        await RunOperationAsync("Unregistering game", async cancellationToken => {
            UnregisterResult result = await games.UnregisterAsync(game.Id, cancellationToken);
            foreach (string path in result.PreservedFiles)
                WriteLog("Preserved file; deletion was outside the unregister scope or could not be validated: " + path);

            if (result.PreservedFiles.Count > 0) {
                MessageBox.Show(this,
                    "The game was unregistered. These files were kept because they are external, shared, " +
                    "changed, or could not be safely validated:\n\n" + string.Join("\n", result.PreservedFiles) +
                    "\n\nA retained injector or game config may still load ReShade. Review those files before launching the game.",
                    "Unregister: files preserved", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        });
    }

    private Task OnOpenGameFolderAsync() {
        GameProfile game = GetSelectedGame();
        string directory = Path.GetDirectoryName(game.Executable)!;

        if (!Directory.Exists(directory)) {
            throw new DirectoryNotFoundException($"The game folder no longer exists: {directory}. " +
                "Choose Games > Repair / edit and select the game's current executable.");
        }

        return OpenFolder(directory);
    }

    private void PositionStorageLoading() {
        int header = gamesGrid.ColumnHeadersVisible ? gamesGrid.ColumnHeadersHeight : 0;
        storageLoading.Bounds = new Rectangle(
            0, header, gamesGrid.ClientSize.Width,
            Math.Max(0, gamesGrid.ClientSize.Height - header));
    }

    private sealed record GameDisplayRow(
        string Id,
        string? InstallationWarning,
        string ShaderWarning,
        string Name,
        string API,
        string Build,
        string Architecture,
        string Executable);

    private void ApplyGames(List<GameDisplayRow> rows) {
        var current = gamesGrid.DataSource as List<GameDisplayRow>;
        if (current?.SequenceEqual(rows) == true)
            return;

        static string? GameId(DataGridViewRow row) => (row.DataBoundItem as GameDisplayRow)?.Id;
        GridViewport? viewport = current == null ? null : GridViewport.Capture(gamesGrid, GameId);
        gamesGrid.DataSource = rows;
        viewport?.Restore(gamesGrid, GameId);
    }

    private static List<GameDisplayRow> PrepareGames(
        ManagerState state, IReadOnlyList<ShaderPackage> packages, CancellationToken cancellationToken,
        IProgress<StorageLoadProgress>? progress, VulkanInspection? inspection) {
        int gameCount = state.Games.Count;
        if (gameCount == 0)
            return [];

        const string phase = "Checking games";
        progress?.Report(new(phase, 0, gameCount));
        Action<int, int>? reportProgress = StorageLoadProgress.ThrottledReporter(progress, phase);
        var games = new List<GameDisplayRow>(gameCount);
        var index = new PresetShaderCheck.EffectIndex();
        IReadOnlyDictionary<string, string>? packageSources = null;
        string? shaderInspectionError = null;
        try {
            packageSources = PresetShaderCheck.PackageSources(state, packages, cancellationToken);
        } catch (Exception error) when (error is InvalidDataException || LocalFiles.IsPathError(error)) {
            shaderInspectionError = "Unable to check central shader packages: " + error.Message;
        }

        var availableTargets = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (GameProfile game in state.Games) {
            cancellationToken.ThrowIfCancellationRequested();
            RuntimeBuild? build = game.Api == RenderApi.Vulkan ? inspection?.BuildFor(game.Architecture) : game.Build;
            games.Add(new(
                game.Id,
                InstallationInspection.GetInstallationWarning(state.Paths, game, availableTargets),
                shaderInspectionError ?? PresetShaderCheck.GetWarning(
                    game, index, packageSources!, cancellationToken),
                Path.GetFileName(game.Executable),
                game.Api == RenderApi.DXGI ? "DXGI" : DisplayNames.For(game.Api),
                build switch {
                    RuntimeBuild.FullAddon => "Standard + add-on",
                    RuntimeBuild.Standard => DisplayNames.For(RuntimeBuild.Standard),
                    _ => "Unknown"
                },
                game.Architecture == CpuArchitecture.X86 ? "32-bit" : "64-bit",
                game.Executable));

            reportProgress?.Invoke(games.Count, gameCount);
        }

        return games;
    }

    private async Task RefreshGameWarningsAsync() {
        if (operationCancellation != null || !storageReady || viewRefreshPending || IsClosing
            || storage.State is not { Games.Count: > 0 } state)
            return;

        gameWarningRefreshCancellation?.Cancel();
        using var cancellation = new CancellationTokenSource();
        gameWarningRefreshCancellation = cancellation;
        List<ShaderPackage> currentCatalog = catalog;
        try {
            List<GameDisplayRow> rows = await Task.Run(() => {
                VulkanInspection? inspection = state.Games.Any(game => game.Api == RenderApi.Vulkan)
                    ? vulkan.Inspect(state) : null;
                return PrepareGames(state, currentCatalog, cancellation.Token, null, inspection);
            }, cancellation.Token);
            if (!cancellation.IsCancellationRequested && !IsClosing)
                ApplyGames(rows);
        } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
        } catch (Exception error) {
            WriteLog("Could not refresh game warnings: " + error.Message);
        } finally {
            if (ReferenceEquals(gameWarningRefreshCancellation, cancellation))
                gameWarningRefreshCancellation = null;
        }
    }
}
