using static ReShadeCentralized.GameFiles;

namespace ReShadeCentralized;

public sealed class GameLibrary(CentralStorage storage, VulkanService vulkan) {
    public Task InstallAsync(
        GameProfile request,
        CancellationToken cancellationToken,
        InstallationPlan? reviewedPlan = null,
        bool replaceExisting = false) {
        string name = Path.GetFileName(request.Executable);
        return storage.ChangeSyncAsync("Install / repair " + name, (updatedState, transaction) => {
            GameProfile? existing = updatedState.Games.SingleOrDefault(item => item.Id == request.Id);
            GameProfile game = request.Clone();
            if (game.Api == RenderApi.Vulkan)
                game.Build = updatedState.VulkanBuild;

            InstallationPlan plan = InstallationPlanner.CreatePlan(updatedState, game);
            InstallationPlanner.ValidatePlan(plan, reviewedPlan, replaceExisting);
            Install(updatedState, game, transaction, plan);
            if (existing != null)
                updatedState.Games.Remove(existing);
            updatedState.Games.Add(game);
            if (game.Api == RenderApi.Vulkan)
                vulkan.Enable(updatedState, transaction, game, existing?.Api == RenderApi.Vulkan ? existing.Executable : null);
            else if (existing?.Api == RenderApi.Vulkan)
                vulkan.UnregisterGame(updatedState, existing, transaction);
        }, cancellationToken);
    }

    public Task<UnregisterResult> UnregisterAsync(string id, CancellationToken cancellationToken) =>
        storage.ChangeSyncAsync("Unregister game", (updatedState, transaction) => {
            GameProfile game = updatedState.Games.Single(gameItem => gameItem.Id == id);
            UnregisterResult result = GameRemoval.Remove(updatedState, game, transaction, cancellationToken);
            updatedState.Games.Remove(game);
            vulkan.UnregisterGame(updatedState, game, transaction, result);
            return result;
        }, cancellationToken);

    private static void Install(
        ManagerState state, GameProfile game, FileTransaction transaction, InstallationPlan plan) {
        game.Executable = plan.Executable;
        game.Name = Path.GetFileName(game.Executable);
        game.Directory = plan.ProfileDirectory;
        game.Architecture = plan.Architecture;
        string dll = RuntimePath(state.Paths, game.Build, game.Architecture);
        if (!PortableExecutable.IsReShade(dll) || PortableExecutable.Architecture(dll) != game.Architecture) {
            throw new IOException($"The {DisplayNames.For(game.Build)} runtime for {game.Architecture} " +
                "is missing or invalid. " +
                "Open Runtime & storage > Update ReShade, then retry Games > Install game or Repair / edit.");
        }

        string? initial = plan.Configuration == null ? null : ConfigurationService.ReadConfigurationText(
            plan.Configuration.Read());
        if (plan.Preset != null
            && !transaction.WriteBytesIfAbsent(ConfigurationService.DefaultPresetPath(game), plan.Preset.Read())) {
            throw new IOException("The profile already has a preset. " +
                "Review the existing profile before importing another preset.");
        }

        ConfigurationService.Update(state, game, transaction, initial);
        foreach ((OwnedLink old, bool present) in plan.ObsoleteLinks) {
            if (LocalFiles.Occupied(old.Path)
                && (!present || !transaction.DeleteIfUnchanged(old.Path, expectedTarget: old.Target)))
                throw new IOException("Cannot remove a replaced managed link: " + old.Path);
        }

        foreach (InstallationLink link in plan.Links) {
            (string path, string target) = link.Destination;
            if ((link.ExpectedTarget != null || link.ExpectedHash != null)
                && !transaction.DeleteIfUnchanged(path, link.ExpectedTarget, link.ExpectedHash))
                throw new IOException("A reviewed game file changed and was preserved: " + path);

            transaction.SymlinkIfAbsent(path, target);
        }
        game.Links = plan.Links.Select(link => link.Destination).ToList();
    }
}

public sealed class UnregisterResult {
    public List<string> PreservedFiles { get; } = [];
}

public static class GameRemoval {
    public static UnregisterResult Remove(
        ManagerState state,
        GameProfile game,
        FileTransaction transaction,
        CancellationToken cancellationToken = default) {
        ValidateProfile(state, game);
        var result = new UnregisterResult();
        var presets = Presets(state, game, result);

        var links = game.Links.UnionBy(ExpectedLinks(state.Paths, game), link => link.Path,
            StringComparer.OrdinalIgnoreCase);
        foreach (OwnedLink link in links) {
            cancellationToken.ThrowIfCancellationRequested();
            try {
                if (!Path.IsPathFullyQualified(link.Path) || !Path.IsPathFullyQualified(link.Target)) {
                    Preserve(link.Path);
                    continue;
                }

                LocalFiles.CheckParents(link.Path);
                if (!LocalFiles.Occupied(link.Path))
                    continue;

                if (!game.Links.Contains(link) || !CanManageRecordedLink(state, game, link)
                    || !transaction.DeleteIfUnchanged(link.Path, expectedTarget: link.Target))
                    Preserve(link.Path);
            } catch (Exception error) when (LocalFiles.IsPathError(error)) {
                throw new IOException("Cannot safely remove managed link: " + link.Path, error);
            }
        }

        foreach ((string path, string hash) in presets) {
            cancellationToken.ThrowIfCancellationRequested();
            if (!transaction.DeleteIfUnchanged(path, expectedHash: hash))
                Preserve(path);
        }

        return result;

        void Preserve(string path) {
            if (!result.PreservedFiles.Contains(path, StringComparer.OrdinalIgnoreCase))
                result.PreservedFiles.Add(path);
        }
    }

    private static void ValidateProfile(ManagerState state, GameProfile game) {
        if (!Path.IsPathFullyQualified(state.Paths.Root)
            || !Path.IsPathFullyQualified(game.Directory)
            || !Path.IsPathFullyQualified(game.Executable)
            || !Inside(state.Paths.Profiles, game.Directory)
            || !game.HasDefinedRenderSettings()) {
            throw new InvalidDataException(
                "Cannot safely unregister: the game's storage or installation path is invalid.");
        }

        LocalFiles.ContainedPath(state.Paths.Profiles, game.Directory);
        LocalFiles.CheckDirectory(game.Directory);
        if (state.Games.Any(other => other.Id != game.Id
            && (LocalFiles.Same(other.Directory, game.Directory)
                || Inside(game.Directory, other.Directory)
                || Inside(other.Directory, game.Directory))))
            throw new InvalidDataException("Cannot safely unregister: another game shares this profile folder.");
    }

    private static List<ReviewedFile> Presets(
        ManagerState state,
        GameProfile game,
        UnregisterResult result) {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            ConfigurationService.DefaultPresetPath(game)
        };

        string config = ConfigurationService.ConfigPath(game);
        if (LocalFiles.Link(config) != null || Directory.Exists(config))
            result.PreservedFiles.Add(config);
        else if (File.Exists(config)) {
            try {
                if (ConfigurationService.ReadSelectedPreset(config, game.Directory) is { } selected)
                    candidates.Add(selected);
            } catch (InvalidDataException) {
                result.PreservedFiles.Add(config);
            }
        }

        var presets = new List<ReviewedFile>();
        var otherPresets = new Lazy<HashSet<string>?>(() => PresetsUsedByOtherGames(state, game));
        foreach (string path in candidates) {
            if (!Inside(game.Directory, path) || LocalFiles.Same(path, config)) {
                result.PreservedFiles.Add(path);
                continue;
            }

            LocalFiles.CheckParents(path);
            if (!LocalFiles.Occupied(path))
                continue;

            if (LocalFiles.Link(path) == null && File.Exists(path) && ReadPreset(path) is { } preset
                && otherPresets.Value is { } referenced && !referenced.Contains(LocalFiles.NormalizePath(path)))
                presets.Add(preset);
            else
                result.PreservedFiles.Add(path);
        }

        return presets;
    }

    private static ReviewedFile? ReadPreset(string path) {
        string extension = Path.GetExtension(path);
        if (!extension.Equals(".ini", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".txt", StringComparison.OrdinalIgnoreCase))
            return null;

        try {
            byte[] contents = ConfigurationService.ReadConfigurationBytes(path);
            IniDocument preset = ConfigurationService.ParseConfiguration(contents);
            return preset.Get("", "Techniques") != null || preset.Get("", "TechniqueSorting") != null
                ? new(path, LocalFiles.HashBytes(contents)) : null;
        } catch (InvalidDataException) {
            return null;
        }
    }

    private static HashSet<string>? PresetsUsedByOtherGames(ManagerState state, GameProfile game) {
        var presets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (GameProfile other in state.Games.Where(other => other.Id != game.Id)) {
            string config = ConfigurationService.ConfigPath(other);
            LocalFiles.CheckParents(config);
            if (LocalFiles.Link(config) != null || Directory.Exists(config) || !File.Exists(config))
                return null;

            try {
                if (ConfigurationService.ReadSelectedPreset(config, other.Directory) is { } selected)
                    presets.Add(LocalFiles.NormalizePath(selected));
            } catch (Exception error) when (error is InvalidDataException || LocalFiles.IsPathError(error)) {
                return null;
            }
        }

        return presets;
    }

    private static bool Inside(string directory, string path) =>
        LocalFiles.IsBelow(Path.GetFullPath(path), Path.GetFullPath(directory));
}
