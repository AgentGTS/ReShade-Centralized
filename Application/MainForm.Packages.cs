namespace ReShadeCentralized;

public sealed partial class MainForm {
    private readonly PackagesGrid packageList = new();

    private readonly TextBox packageSearchBox = new() {
        PlaceholderText = "Search shader packages\u2026"
    };

    private readonly HashSet<string> selectedPackageIds = new(StringComparer.OrdinalIgnoreCase);
    private Button? applySelectionButton;
    private List<ShaderPackage> catalog = [];
    private (ManagerState? State, IReadOnlyList<ShaderPackage> Catalog,
        IReadOnlyList<ShaderPackage> Rows)? packageRows;

    private void BuildPackages() {
        TableLayoutPanel layout = CreatePage("Shader packages");
        packageSearchBox.Dock = DockStyle.Fill;
        packageSearchBox.Margin = new Padding(0, 0, 0, 12);
        packageSearchBox.AccessibleName = "Search shader packages";
        layout.Controls.Add(packageSearchBox, 0, 0);

        packageList.Font = DarkTheme.BodyFont;
        packageList.Margin = Padding.Empty;
        layout.Controls.Add(packageList, 0, 1);

        FlowLayoutPanel commands = CreateCommandBar();
        commands.WrapContents = true;
        commands.Margin = new Padding(0, 12, 0, 0);
        applySelectionButton = CreateActionButton(
            "Apply selection",
            ApplyPackagesAsync,
            primary: true);
        commands.Controls.Add(applySelectionButton);
        commands.Controls.Add(CreateActionButton("Refresh catalog", OnRefreshCatalogAsync));
        commands.Controls.Add(CreateActionButton("Purge shader folder...", OnPurgeShaderFolderAsync,
            isAvailable: () => storage.State != null));
        layout.Controls.Add(commands, 0, 2);

        packageSearchBox.TextChanged += (_, _) => BindPackageRows();
        packageList.PackageChecked += (package, selected) => {
            if (selected)
                selectedPackageIds.Add(package.Id);
            else
                selectedPackageIds.Remove(package.Id);

            HashSet<string> required = ShaderDependencies.RequiredSelections(DisplayedPackages(catalog), selectedPackageIds);
            selectedPackageIds.UnionWith(required);
            packageList.SetChecksWithRequired(selectedPackageIds, required);
            UpdatePackageActions();
        };
        UpdatePackageActions();
    }

    private bool CanApplyPackages() => catalog.Count > 0
        && (selectedPackageIds.Count > 0 || storage.State is { Packages.Count: > 0 });

    private IReadOnlyList<ShaderPackage> DisplayedPackages(IReadOnlyList<ShaderPackage> availableCatalog) {
        ManagerState? state = storage.State;
        if (packageRows is { } previous && ReferenceEquals(previous.State, state)
            && ReferenceEquals(previous.Catalog, availableCatalog))
            return previous.Rows;

        IReadOnlyList<ShaderPackage> packages = availableCatalog;
        if (state is { Packages.Count: > 0 }) {
            var catalogIds = availableCatalog.Select(package => package.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            ShaderPackage[] local = state.Packages.Where(installed => !catalogIds.Contains(installed.Id))
                .Select(ShaderLibrary.PackageDescriptor).ToArray();
            if (local.Length > 0)
                packages = [.. availableCatalog, .. local];
        }

        packageRows = (state, availableCatalog, packages);
        return packages;
    }

    private void SynchronizePackageChoices() {
        selectedPackageIds.Clear();
        selectedPackageIds.UnionWith(storage.State?.SelectedPackages ?? []);

        if (selectedPackageIds.Count == 0) {
            selectedPackageIds.UnionWith((storage.State?.Packages ?? []).Select(package => package.Id));
            selectedPackageIds.UnionWith(catalog.Where(package => package.Required || package.Enabled)
                .Select(package => package.Id));
        }

        IReadOnlyList<ShaderPackage> packages = DisplayedPackages(catalog);
        selectedPackageIds.UnionWith(packages.Where(package => package.InstalledOnly).Select(package => package.Id));
        selectedPackageIds.UnionWith(ShaderDependencies.RequiredSelections(packages, selectedPackageIds));
    }

    private void FilterPackages() {
        BindPackageRows();
        UpdatePackageActions();
    }

    private void BindPackageRows() {
        ManagerState? state = storage.State;
        packageList.SetPackages(
            DisplayedPackages(catalog),
            packageSearchBox.Text,
            selectedPackageIds,
            state,
            ReferenceEquals(presentation?.State, state) ? presentation?.PackageCompleteness : null);
    }

    private void UpdatePackageActions() {
        if (applySelectionButton == null)
            return;

        bool updateOnly = selectedPackageIds.Count > 0 && storage.State != null
            && selectedPackageIds.SetEquals(storage.State.Packages.Select(package => package.Id));
        applySelectionButton.Text = updateOnly ? "Update selected" : "Apply selection";
        applySelectionButton.Enabled = CanApplyPackages();
    }

    private async Task ApplyPackagesAsync() {
        packageList.EndEdit();
        List<ShaderPackage> currentCatalog = catalog;
        ShaderSelectionPlan plan = shaders.CreateShaderSelectionPlan(selectedPackageIds, currentCatalog);

        if (plan.Removals.Count > 0 && MessageBox.Show(
            this,
            "Remove these shader packages and all files inside their central shader and texture folders, " +
            "including custom or modified files?\n\n" +
            string.Join("\n", plan.Removals.Select(package => package.Name)) +
            "\n\nClose affected games first. Presets and game-local shaders will be kept.",
            "Remove shader packages",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        await RunOperationAsync("Applying shader selection", async cancellationToken => {
            PackageUpdateReport report = await shaders.ApplyShaderSelectionAsync(
                plan,
                currentCatalog,
                progress,
                cancellationToken,
                removalsConfirmed: true);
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
            IReadOnlyList<ShaderPackage> displayed = DisplayedPackages(refreshed);
            HashSet<string> dependencies = ShaderDependencies.RequiredSelections(displayed, selectedPackageIds);
            cancellationToken.ThrowIfCancellationRequested();
            catalog = refreshed;
            selectedPackageIds.IntersectWith(displayed.Select(package => package.Id));
            selectedPackageIds.UnionWith(dependencies);
        });
    }

    private async Task OnPurgeShaderFolderAsync() {
        string root = storage.RequireState().Paths.ShaderRoot;
        DialogResult answer = MessageBox.Show(
            this,
            "Delete all central shaders and textures, including custom and unmanaged files?\n\n" + root +
            "\n\nPresets, profiles and game-local shaders will be kept. Close affected games first. " +
            "After purging, choose Apply selection to reinstall selected packages still in the catalog.",
            "Purge shader folder",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
            return;

        packageList.EndEdit();
        await RunOperationAsync("Purging central shader folder",
            cancellationToken => shaders.PurgeShaderFolderAsync(progress, cancellationToken));
    }
}
