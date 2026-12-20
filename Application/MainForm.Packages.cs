namespace ReShadeCentralized;

public sealed partial class MainForm {
    private readonly PackagesGrid packageList = new();

    private readonly TextBox packageSearchBox = new() {
        PlaceholderText = "Search shader packages\u2026"
    };

    private readonly HashSet<string> selectedPackageIds = new(StringComparer.OrdinalIgnoreCase);
    private Button? applySelectionButton;
    private List<ShaderPackage> catalog = [];
    private IReadOnlyList<ShaderPackage> displayedPackages = [];
    private IReadOnlyDictionary<string, bool>? packageCompleteness;

    private void BuildPackages() {
        TableLayoutPanel layout = CreatePage("Shader packages");
        packageSearchBox.Dock = DockStyle.Fill;
        packageSearchBox.Margin = new Padding(0, 0, 0, 12);
        packageSearchBox.AccessibleName = "Search shader packages";
        layout.Controls.Add(packageSearchBox, 0, 0);

        packageList.Font = DarkTheme.BodyFont;
        packageList.Margin = Padding.Empty;
        layout.Controls.Add(packageList, 0, 1);

        applySelectionButton = CreateActionButton("Apply selection", ApplyPackagesAsync, primary: true);
        FlowLayoutPanel commands = DialogLayout.CommandBar(applySelectionButton,
            CreateActionButton("Refresh catalog", OnRefreshCatalogAsync),
            CreateActionButton("Purge shader folder...", OnPurgeShaderFolderAsync,
                isAvailable: () => storage.State != null));
        commands.WrapContents = true;
        commands.Margin = new Padding(0, 12, 0, 0);
        layout.Controls.Add(commands, 0, 2);

        packageSearchBox.TextChanged += (_, _) => BindPackageRows();
        packageList.PackageChecked += (package, selected) => {
            if (selected)
                selectedPackageIds.Add(package.Id);
            else
                selectedPackageIds.Remove(package.Id);

            HashSet<string> required = ShaderDependencies.RequiredSelections(displayedPackages, selectedPackageIds);
            selectedPackageIds.UnionWith(required);
            packageList.SetChecksWithRequired(selectedPackageIds, required);
            UpdatePackageActions();
        };
        UpdatePackageActions();
    }

    private void RefreshPackages(ManagerState state, ShaderInventory inventory) {
        displayedPackages = ShaderLibrary.DisplayedPackages(catalog, state.Packages);
        packageCompleteness = inventory.Completeness;
        if (!storageReady) {
            selectedPackageIds.Clear();
            selectedPackageIds.UnionWith(state.SelectedPackages);
            if (selectedPackageIds.Count == 0)
                selectedPackageIds.UnionWith(state.Packages.Select(package => package.Id));
            selectedPackageIds.UnionWith(displayedPackages.Where(package => package.InstalledOnly)
                .Select(package => package.Id));
        }

        if (catalog.Count > 0) {
            // The first usable catalog may arrive via Refresh after an offline start.
            if (selectedPackageIds.Count == 0 && state.SelectedPackages.Count == 0 && state.Packages.Count == 0)
                selectedPackageIds.UnionWith(catalog.Where(package => package.Enabled).Select(package => package.Id));
            selectedPackageIds.IntersectWith(displayedPackages.Select(package => package.Id));
            selectedPackageIds.UnionWith(ShaderDependencies.RequiredSelections(displayedPackages, selectedPackageIds));
        }
        BindPackageRows();
        UpdatePackageActions();
    }

    private void BindPackageRows() => packageList.SetPackages(
        displayedPackages, packageSearchBox.Text, selectedPackageIds, packageCompleteness);

    private void UpdatePackageActions() {
        if (applySelectionButton == null)
            return;

        bool updateOnly = selectedPackageIds.Count > 0 && storage.State != null
            && selectedPackageIds.SetEquals(storage.State.Packages.Select(package => package.Id));
        applySelectionButton.Text = updateOnly ? "Update selected" : "Apply selection";
        applySelectionButton.Enabled = catalog.Count > 0 && selectedPackageIds.Count > 0;
    }

    private async Task ApplyPackagesAsync() {
        packageList.EndEdit();
        ShaderSelectionPlan plan = shaders.CreateShaderSelectionPlan(selectedPackageIds, catalog);

        if (plan.Removals.Count > 0 && !ConfirmWarning(
            "Remove these shader packages and all files inside their central shader and texture folders, " +
            "including custom or modified files?\n\n" +
            string.Join("\n", plan.Removals.Select(package => package.Name)) +
            "\n\nClose affected games first. Presets and game-local shaders will be kept.",
            "Remove shader packages"))
            return;

        await RunOperationAsync("Applying shader selection", async cancellationToken => {
            PackageUpdateReport report = await shaders.ApplyShaderSelectionAsync(
                plan, progress, cancellationToken, removalsConfirmed: true);
            WriteLog(report.Summary);

            if (report.FailedCount == 0)
                return;

            tabs.SelectedIndex = 3;
            MessageBox.Show(
                this,
                report.Summary +
                "\n\nCompleted changes were kept. Check Activity for failures, then apply the selection again.",
                "Shader packages",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }, reportCompletion: false);
    }

    private Task OnRefreshCatalogAsync() {
        packageList.EndEdit();
        return RunOperationAsync("Refreshing catalog", async cancellationToken => {
            List<ShaderPackage> refreshed = await shaderCatalog.RefreshAsync(progress, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            catalog = refreshed;
        });
    }

    private async Task OnPurgeShaderFolderAsync() {
        string root = storage.RequireState().Paths.ShaderRoot;
        if (!ConfirmWarning(
            "Delete all central shaders and textures, including custom and unmanaged files?\n\n" + root +
            "\n\nPresets, profiles and game-local shaders will be kept. Close affected games first. " +
            "After purging, choose Apply selection to reinstall selected packages still in the catalog.",
            "Purge shader folder"))
            return;

        packageList.EndEdit();
        await RunOperationAsync("Purging central shader folder",
            cancellationToken => shaders.PurgeShaderFolderAsync(progress, cancellationToken));
    }
}
