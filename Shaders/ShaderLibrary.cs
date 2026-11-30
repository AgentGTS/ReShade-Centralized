using System.Text.Json;

namespace ReShadeCentralized;

public sealed class ShaderLibrary(CentralStorage storage, Downloads downloads) {
    public async Task<PackageUpdateReport> ApplyShaderSelectionAsync(
        ShaderSelectionPlan plan,
        IReadOnlyList<ShaderPackage> catalog,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        bool removalsConfirmed = false) {
        if (plan.Removals.Count > 0 && !removalsConfirmed) {
            throw new InvalidOperationException("Review and confirm shader package removals " +
                "before applying the selection.");
        }

        var report = new PackageUpdateReport();

        await storage.RunAsync(async () => {
            var (currentPlan, packages, skipped) = BuildSelectionPlan(
                plan.Selected.Select(package => package.Id).ToHashSet(StringComparer.OrdinalIgnoreCase),
                catalog);
            if (currentPlan.Fingerprint != plan.Fingerprint
                || !currentPlan.Removals.Select(package => package.Id)
                    .SequenceEqual(plan.Removals.Select(package => package.Id), StringComparer.OrdinalIgnoreCase))
                throw new IOException("Shader selections or installed packages changed. Review the removals again.");

            if (skipped != null)
                ReportResult((false, skipped));

            SaveShaderChoices(currentPlan.Selected.Select(package => package.Id), cancellationToken);

            foreach (ShaderPackage package in packages) {
                cancellationToken.ThrowIfCancellationRequested();
                ManagerState state = storage.RequireState();
                ShaderPackage[] missingDependencies = ShaderDependencies.Dependencies(package, packages)
                    .Where(dependency => !state.Packages.Any(installed => installed.Id == dependency.Id
                        && ShaderFiles.IsPackageComplete(installed, state.Paths)))
                    .ToArray();
                if (missingDependencies.Length > 0) {
                    ReportResult((false, $"Skipped {package.Name}: required packages are unavailable: " +
                        string.Join(", ", missingDependencies.Select(dependency => dependency.Name)) +
                        ". In Shader packages, select those packages and apply the selection again. " +
                        "Existing files were retained."));
                    continue;
                }

                ReportResult(await UpdatePackageAsync(package, progress, cancellationToken));
            }

            if (currentPlan.Removals.Count > 0) {
                var catalogById = catalog.ToDictionary(package => package.Id, StringComparer.Ordinal);
                ShaderPackage Describe(InstalledPackage package) =>
                    catalogById.GetValueOrDefault(package.Id) ?? PackageDescriptor(package);
                foreach (InstalledPackage removal in OrderShaderRemovals(currentPlan.Removals, Describe)) {
                    cancellationToken.ThrowIfCancellationRequested();
                    ReportResult(RemoveShaderPackage(removal, Describe, cancellationToken), removal: true);
                }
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
            ManagerState updatedState = storage.RequireState().Clone();
            InstalledPackage? installed = updatedState.Packages.SingleOrDefault(item => item.Id == package.Id);
            if (installed != null)
                ShaderFiles.CheckUnmodified(installed, updatedState.Paths, cancellationToken);

            using var staging = new StagingDirectory(storage.Store, warning => progress?.Report(warning));
            progress?.Report("Updating " + package.Name);
            string zip = Path.Combine(staging.Path, "package.zip");
            await downloads.FileAsync(package.DownloadUrl, zip, progress, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            string source = Path.Combine(staging.Path, "extracted");
            SafeArchive.Extract(zip, source, cancellationToken);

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

    public static ShaderPackage PackageDescriptor(InstalledPackage installed) => new() {
        Id = installed.Id,
        Name = installed.Name,
        Repository = installed.Repository,
        InstalledOnly = true
    };

    internal static IEnumerable<ShaderPackage> LocalPackages(
        IReadOnlyList<ShaderPackage> catalog, IEnumerable<InstalledPackage> installed) {
        var listed = catalog.Select(package => package.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return installed.Where(package => !listed.Contains(package.Id)).Select(PackageDescriptor);
    }

    public ShaderSelectionPlan CreateShaderSelectionPlan(
        IReadOnlyList<ShaderPackage> selected,
        IReadOnlyList<ShaderPackage> catalog) =>
        CreateShaderSelectionPlan(
            selected.Select(package => package.Id).ToHashSet(StringComparer.OrdinalIgnoreCase), catalog);

    internal ShaderSelectionPlan CreateShaderSelectionPlan(
        IReadOnlySet<string> requested,
        IReadOnlyList<ShaderPackage> catalog) =>
        BuildSelectionPlan(requested, catalog).Plan;

    private (ShaderSelectionPlan Plan, IReadOnlyList<ShaderPackage> Downloads, string? Skipped) BuildSelectionPlan(
        IReadOnlySet<string> requested,
        IReadOnlyList<ShaderPackage> catalog) {
        ManagerState state = storage.RequireState();
        if (!catalog.Any(package => package.Required)) {
            throw new InvalidDataException("Refresh the shader catalog before applying a selection; " +
                "required effects are missing.");
        }
        ShaderPackage[] selectedCatalog = catalog.Where(package => requested.Contains(package.Id)).ToArray();
        string? skipped = null;
        IReadOnlyList<ShaderPackage> downloads = ShaderDependencies.WithDependencies(selectedCatalog, catalog,
            (package, message) => skipped = $"Skipped {package.Name}: {message}");
        ShaderPackage[] desired = selectedCatalog
            .Concat(downloads)
            .Concat(LocalPackages(catalog, state.Packages).Where(package => requested.Contains(package.Id)))
            .DistinctBy(package => package.Id, StringComparer.OrdinalIgnoreCase)
            .OrderBy(package => package.Id, StringComparer.Ordinal)
            .ToArray();
        HashSet<string> ids = desired.Select(package => package.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        InstalledPackage[] removals = state.Packages.Where(package => !ids.Contains(package.Id))
            .OrderBy(package => package.Id, StringComparer.Ordinal)
            .Select(package => package.Clone())
            .ToArray();
        string input = state.Paths.Root + JsonSerializer.Serialize(desired, ManagerState.Json) +
            JsonSerializer.Serialize(removals, ManagerState.Json);
        return (new(desired, removals, LocalFiles.HashText(input)), downloads, skipped);
    }

    private void SaveShaderChoices(IEnumerable<string> desired, CancellationToken cancellationToken) {
        ManagerState updated = storage.RequireState().Clone();
        updated.SelectedPackages = [.. desired];
        using FileTransaction transaction = storage.BeginTransaction("Save shader package selection");
        storage.Commit(updated, transaction, cancellationToken);
    }

    private static IEnumerable<InstalledPackage> OrderShaderRemovals(
        IReadOnlyList<InstalledPackage> removals,
        Func<InstalledPackage, ShaderPackage> describe) {
        var remaining = removals.Select(installed => (Installed: installed, Package: describe(installed))).ToList();
        while (remaining.Count > 0) {
            int index = remaining.FindIndex(candidate =>
                !remaining.Any(other => ShaderDependencies.Requires(other.Package, candidate.Package)));
            if (index < 0)
                throw new InvalidDataException("Shader package dependencies contain a cycle. " +
                    "No further packages were removed.");
            InstalledPackage next = remaining[index].Installed;
            remaining.RemoveAt(index);
            yield return next;
        }
    }

    private (bool Removed, string Message) RemoveShaderPackage(
        InstalledPackage package,
        Func<InstalledPackage, ShaderPackage> describe,
        CancellationToken cancellationToken) {
        try {
            ManagerState state = storage.RequireState();
            ShaderPackage target = describe(package);
            string[] consumers = state.Packages.Select(describe)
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

    private void RemoveShaderFiles(
        ManagerState state,
        IReadOnlyList<string> roots,
        string description,
        CancellationToken cancellationToken,
        Action<int>? beforeDelete = null) {
        var files = new List<(string Path, string Hash)>();
        foreach (string root in roots) {
            LocalFiles.CheckDirectory(root);
            if (LocalFiles.Link(root) != null || File.Exists(root))
                throw new IOException("A shader folder must be a regular directory: " + root);
            if (Directory.Exists(root)) {
                foreach (string file in ShaderFiles.EnumerateFiles(root)) {
                    cancellationToken.ThrowIfCancellationRequested();
                    files.Add((file, LocalFiles.Hash(file, cancellationToken)));
                }
            }
        }
        beforeDelete?.Invoke(files.Count);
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

public sealed record ShaderSelectionPlan(
    IReadOnlyList<ShaderPackage> Selected,
    IReadOnlyList<InstalledPackage> Removals,
    string Fingerprint);

public static class ShaderDependencies {
    public static IReadOnlyList<ShaderPackage> WithDependencies(
        IEnumerable<ShaderPackage> selected,
        IReadOnlyList<ShaderPackage> catalog,
        Action<ShaderPackage, string>? dependencyUnavailable = null) {
        var result = selected.Concat(catalog.Where(package => package.Required))
            .DistinctBy(package => package.Id)
            .ToList();

        ShaderPackage? dependent = result.SingleOrDefault(UsesFramework);
        if (dependent != null) {
            ShaderPackage? framework = catalog.SingleOrDefault(IsFramework);
            if (framework == null) {
                const string message = "BFBFX requires ZenteonFX, which is missing from the catalog. " +
                    "Open Shader packages > Refresh catalog, then apply the selection again.";
                result.Remove(dependent);
                dependencyUnavailable?.Invoke(dependent, message);
            } else if (!result.Any(package => package.Id == framework.Id))
                result.Add(framework);
        }

        return result.OrderByDescending(package => package.Required)
            .ThenBy(package => package.Id == dependent?.Id)
            .ThenBy(
                package => package.Id,
                StringComparer.Ordinal)
            .ToList();
    }

    public static IEnumerable<ShaderPackage> Dependencies(
        ShaderPackage package,
        IReadOnlyList<ShaderPackage> selection) => selection.Where(candidate => Requires(package, candidate));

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
