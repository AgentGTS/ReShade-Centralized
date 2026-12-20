namespace ReShadeCentralized;

public sealed class ShaderLibrary(CentralStorage storage, Downloads downloads) {
    internal async Task<PackageUpdateReport> ApplyShaderSelectionAsync(
        ShaderSelectionPlan plan,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        bool removalsConfirmed = false) {
        if (plan.Removals.Count > 0 && !removalsConfirmed) {
            throw new InvalidOperationException("Review and confirm shader package removals " +
                "before applying the selection.");
        }

        var report = new PackageUpdateReport();

        await storage.RunAsync(async () => {
            // Every committed change replaces the current state. Saving the choices also checks the file on disk.
            if (!ReferenceEquals(storage.State, plan.State))
                throw new IOException("Shader selections or installed packages changed. Review the removals again.");

            // Check the whole selection before committing any changes, including other removals.
            if (plan.Removals.Count > 0) {
                var roots = plan.Removals.SelectMany(package =>
                    new ShaderFiles.PackageFolders(plan.State.Paths, package.Id).All);
                CheckPresetConflicts(plan.State, RemovalTargets(roots), cancellationToken);
            }

            SaveShaderChoices(plan.Selected.Select(package => package.Id), cancellationToken);

            foreach (ShaderPackage package in plan.Selected.Where(package => !package.InstalledOnly)
                .OrderBy(ShaderDependencies.InstallOrder)) {
                cancellationToken.ThrowIfCancellationRequested();
                string[] missing = ShaderDependencies.Missing(package, plan.Selected, storage.RequireState());
                if (missing.Length > 0) {
                    ReportResult((false, $"Skipped {package.Name}. Missing required packages: " +
                        string.Join(", ", missing) + ". Refresh the catalog and apply the selection again. " +
                        "Existing files were retained."));
                    continue;
                }

                ReportResult(await UpdatePackageAsync(package, progress, cancellationToken));
            }

            foreach (InstalledPackage removal in plan.Removals) {
                cancellationToken.ThrowIfCancellationRequested();
                ReportResult(RemoveShaderPackage(removal, plan.Packages, cancellationToken), removal: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            foreach (string duplicate in ShaderFiles.DuplicateEffects(storage.RequireState())) {
                progress?.Report("Duplicate effect filename: " + duplicate);
            }
        }, cancellationToken);
        return report;

        void ReportResult((bool Success, string Message) result, bool removal = false) {
            if (!result.Success)
                report.FailedCount++;
            else if (removal)
                report.RemovedCount++;
            else
                report.InstalledCount++;

            progress?.Report(result.Message);
        }
    }

    public Task PurgeShaderFolderAsync(IProgress<string>? progress, CancellationToken cancellationToken) =>
        storage.RunAsync(() => {
            ManagerState updatedState = storage.RequireState().Clone();
            string root = updatedState.Paths.ShaderRoot;
            updatedState.Packages.Clear();
            RemoveShaderFiles(updatedState, [root], "Purge central shader folder", cancellationToken,
                count => progress?.Report($"Purging {count} files from {root}"));

            progress?.Report("Central shader folder purged. Choose Apply selection to reinstall packages.");
            return Task.CompletedTask;
        }, cancellationToken);

    private static void RemoveEmptyShaderFolders(string directory) {
        LocalFiles.CheckDirectory(directory);
        if (!Directory.Exists(directory))
            return;

        foreach (string child in Directory.EnumerateDirectories(directory)) {
            RemoveEmptyShaderFolders(child);
        }

        Directory.Delete(directory, recursive: false);
    }

    private async Task<(bool Installed, string Message)> UpdatePackageAsync(
        ShaderPackage package,
        IProgress<string>? progress,
        CancellationToken cancellationToken) {
        try {
            using var staging = new StagingDirectory(storage.Store, warning => progress?.Report(warning));
            progress?.Report("Updating " + package.Name);
            string zip = Path.Combine(staging.Path, "package.zip");
            await downloads.FileAsync(package.DownloadUrl, zip, progress, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            string source = Path.Combine(staging.Path, "extracted");
            SafeArchive.Extract(zip, source, cancellationToken);

            ManagerState updatedState = storage.RequireState().Clone();
            using FileTransaction transaction = storage.BeginTransaction("Update shader package: " + package.Name);
            ShaderFiles.InstallExtracted(package, source, updatedState, transaction, cancellationToken);
            ConfigurationService.UpdateAll(updatedState, transaction, cancellationToken);

            storage.Commit(updatedState, transaction, cancellationToken);
            return (true, "Installed: " + package.Name);
        } catch (Exception error) when (error is IOException
            or HttpRequestException
            or InvalidDataException
            or UnauthorizedAccessException
            || (error is OperationCanceledException && !cancellationToken.IsCancellationRequested)) {
            string explanation = error is InvalidDataException ?
                "The package archive is invalid or unsupported. Open Shader packages > Refresh catalog, " +
                "then retry. Details: " + error.Message : UserErrors.Describe(error);
            return (false, $"Failed {package.Name}: {explanation}\n" +
                "Existing files were retained. In Shader packages, select this package and apply the selection again. " +
                $"Repository: {package.Repository}");
        }
    }

    private static ShaderPackage PackageDescriptor(InstalledPackage installed) => new() {
        Id = installed.Id,
        Name = installed.Name,
        Repository = installed.Repository,
        InstalledOnly = true
    };

    internal static IReadOnlyList<ShaderPackage> DisplayedPackages(
        IReadOnlyList<ShaderPackage> catalog, IEnumerable<InstalledPackage> installed) {
        var listed = catalog.Select(package => package.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. catalog, .. installed.Where(package => !listed.Contains(package.Id)).Select(PackageDescriptor)];
    }

    internal ShaderSelectionPlan CreateShaderSelectionPlan(
        IReadOnlySet<string> requested,
        IReadOnlyList<ShaderPackage> catalog) {
        ManagerState state = storage.RequireState();
        if (!catalog.Any(package => package.Required)) {
            throw new InvalidDataException("Refresh the shader catalog before applying a selection; " +
                "required effects are missing.");
        }
        IReadOnlyList<ShaderPackage> packages = DisplayedPackages(catalog, state.Packages);
        HashSet<string> required = ShaderDependencies.RequiredSelections(packages, requested);
        ShaderPackage[] desired = packages.Where(package => requested.Contains(package.Id) || required.Contains(package.Id))
            .OrderBy(package => package.Id, StringComparer.Ordinal)
            .ToArray();
        HashSet<string> ids = desired.Select(package => package.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byId = packages.ToDictionary(package => package.Id, StringComparer.OrdinalIgnoreCase);
        var removals = state.Packages.Where(package => !ids.Contains(package.Id))
            .OrderByDescending(package => ShaderDependencies.InstallOrder(byId[package.Id]))
            .ToArray();
        return new(state, byId, desired, removals);
    }

    private void SaveShaderChoices(IEnumerable<string> desired, CancellationToken cancellationToken) {
        ManagerState updated = storage.RequireState().Clone();
        updated.SelectedPackages = [.. desired];
        using FileTransaction transaction = storage.BeginTransaction("Save shader package selection");
        storage.Commit(updated, transaction, cancellationToken);
    }

    private (bool Removed, string Message) RemoveShaderPackage(
        InstalledPackage package,
        IReadOnlyDictionary<string, ShaderPackage> packages,
        CancellationToken cancellationToken) {
        try {
            ManagerState state = storage.RequireState();
            ShaderPackage target = packages[package.Id];
            string[] consumers = state.Packages.Select(item => packages[item.Id])
                .Where(other => ShaderDependencies.Requires(other, target))
                .Select(other => other.Name)
                .ToArray();
            if (consumers.Length > 0)
                return (false, $"Kept {package.Name}: still required by {string.Join(", ", consumers)}.");

            ManagerState updated = state.Clone();
            updated.Packages.RemoveAll(entry => entry.Id == package.Id);
            RemoveShaderFiles(updated, new ShaderFiles.PackageFolders(updated.Paths, package.Id).All,
                "Remove shader package: " + package.Name, cancellationToken);
            return (true, "Removed: " + package.Name);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) {
            return (false, $"Failed to remove {package.Name}: {UserErrors.Describe(error)}\n" +
                "Package files were retained.");
        }
    }

    private static IEnumerable<string> RemovalTargets(IEnumerable<string> roots) {
        foreach (string root in roots) {
            LocalFiles.CheckDirectory(root);
            if (LocalFiles.Link(root) != null || File.Exists(root))
                throw new IOException("A shader folder must be a regular directory: " + root);
            if (Directory.Exists(root)) {
                foreach (string file in ShaderFiles.EnumerateFiles(root))
                    yield return file;
            }
        }
    }

    private static void CheckPresetConflicts(
        ManagerState state, IEnumerable<string> targets, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        if (state.Games.Count == 0)
            return;

        HashSet<string> presets = ConfigurationService.ReferencedPresets(state.Games)
            ?? throw new IOException("Cannot verify all registered preset paths. " +
                "Check the game profiles before removing shaders.");
        // The references include physical filenames. Only resolve matching names through directory aliases.
        var names = presets.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var conflicts = new List<string>();
        foreach (string file in targets) {
            cancellationToken.ThrowIfCancellationRequested();
            if (names.Contains(Path.GetFileName(file)) && ConfigurationService.IsReferencedPreset(presets, file))
                conflicts.Add(file);
        }

        if (conflicts.Count > 0)
            throw new IOException("Removing shaders would delete presets used by registered games. " +
                "Move these presets outside the shader folder and update their references first:\n" +
                string.Join("\n", conflicts));
    }

    private void RemoveShaderFiles(
        ManagerState state,
        IReadOnlyList<string> roots,
        string description,
        CancellationToken cancellationToken,
        Action<int>? beforeDelete = null) {
        var files = new List<(string Path, string Hash)>();
        foreach (string file in RemovalTargets(roots)) {
            cancellationToken.ThrowIfCancellationRequested();
            files.Add((file, LocalFiles.Hash(file, cancellationToken)));
        }

        beforeDelete?.Invoke(files.Count);
        // Recheck the exact files after downloads and hashing. Profile references may have changed.
        if (files.Count > 0)
            CheckPresetConflicts(state, files.Select(file => file.Path), cancellationToken);
        using (FileTransaction transaction = storage.BeginTransaction(description)) {
            foreach ((string file, string hash) in files) {
                cancellationToken.ThrowIfCancellationRequested();
                if (!transaction.DeleteIfUnchanged(file, expectedHash: hash))
                    throw new IOException("A shader file changed while it was being removed: " + file);
            }
            ConfigurationService.UpdateAll(state, transaction, cancellationToken, removedSearchRoots: roots);
            storage.Commit(state, transaction, cancellationToken);
        }
        foreach (string root in roots) {
            try {
                RemoveEmptyShaderFolders(root);
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
                storage.ReportWarning(description + " completed, but empty folders could not be removed: " +
                    root + ". " + error.Message);
            }
        }
    }
}

public sealed class PackageUpdateReport {
    public int InstalledCount { get; internal set; }
    public int RemovedCount { get; internal set; }
    public int FailedCount { get; internal set; }
    public string Summary =>
        $"Shader packages: {InstalledCount} installed/updated, {RemovedCount} removed, {FailedCount} failed.";
}

internal sealed record ShaderSelectionPlan(
    ManagerState State,
    IReadOnlyDictionary<string, ShaderPackage> Packages,
    IReadOnlyList<ShaderPackage> Selected,
    IReadOnlyList<InstalledPackage> Removals);

internal static class ShaderDependencies {
    // Install standard effects first and BFBFX after ZenteonFX. Uninstall in reverse order.
    internal static int InstallOrder(ShaderPackage package) => package.Required ? 0 : UsesFramework(package) ? 2 : 1;

    internal static string[] Missing(ShaderPackage package, IReadOnlyList<ShaderPackage> selection, ManagerState state) {
        if (UsesFramework(package) && !selection.Any(IsFramework))
            return ["ZenteonFX"];

        return selection.Where(candidate => Requires(package, candidate))
            .Where(candidate => !state.Packages.Any(installed => installed.Id == candidate.Id
                && ShaderFiles.IsPackageComplete(installed, state.Paths)))
            .Select(candidate => candidate.Name)
            .ToArray();
    }

    internal static bool Requires(ShaderPackage package, ShaderPackage candidate) =>
        candidate.Id != package.Id
        && ((!package.Required && candidate.Required) || (IsFramework(candidate) && UsesFramework(package)));

    internal static HashSet<string> RequiredSelections(
        IReadOnlyList<ShaderPackage> packages,
        IReadOnlySet<string> selected) {
        bool needsFramework = packages.Any(package =>
            (package.Required || selected.Contains(package.Id)) && UsesFramework(package));
        return packages.Where(package => package.Required || (needsFramework && IsFramework(package)))
            .Select(package => package.Id)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static bool UsesFramework(ShaderPackage package) =>
        package.Repository.AsSpan().TrimEnd('/').EndsWith("/yplebedev/bfbfx", StringComparison.OrdinalIgnoreCase);

    private static bool IsFramework(ShaderPackage package) =>
        package.Repository.AsSpan().TrimEnd('/').EndsWith("/zenteon/zenteonfx", StringComparison.OrdinalIgnoreCase);
}
