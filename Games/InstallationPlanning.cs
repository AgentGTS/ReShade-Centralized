using System.Security.Cryptography;
using static ReShadeCentralized.GameFiles;

namespace ReShadeCentralized;

public sealed record ExistingFile(string? LinkTarget) {
    public string? Hash { get; init; }
}

public sealed record InstallationLink(string Path, string Target, ExistingFile? Previous) {
    public bool ReplacesFile => Previous != null;
    public string? PreviousTarget => Previous?.LinkTarget;
    public string? ExpectedOwnedTarget { get; init; }
}

public sealed record InstallationPlan(
    string GameDirectory,
    string ProfileDirectory,
    IReadOnlyList<InstallationLink> Links,
    IReadOnlyList<string> RemovedLinks,
    IReadOnlyList<string> LocalSearchPaths,
    string? PresetSource,
    string Fingerprint,
    string? Conflict) {
    public string? Executable { get; init; }
    internal CpuArchitecture Architecture { get; init; }
    public string? ConfigurationSource { get; init; }
    public string? ConfigurationSourceHash { get; init; }
    public string? PresetSourceHash { get; init; }

    public bool RequiresConfirmation => Links.Any(link => link.ReplacesFile);

    public string Describe() {
        string FileLabel(string path) =>
            path.StartsWith(Path.TrimEndingDirectorySeparator(GameDirectory) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) ? Path.GetRelativePath(GameDirectory, path) :
            Path.GetFileName(path);
        var lines = new List<string>();
        foreach (InstallationLink link in Links) {
            string operation = "Link";
            if (link.ReplacesFile)
                operation = link.PreviousTarget == null ? "Replace file" : "Replace link";
            string destination = LocalFiles.Same(link.Target, Path.Combine(ProfileDirectory, "ReShade.ini"))
                ? "game profile" : "central runtime";
            lines.Add($"{operation}: {FileLabel(link.Path)} -> {destination} ({FileLabel(link.Target)}).");
        }

        lines.AddRange(RemovedLinks.Select(path => "Remove managed link: " + FileLabel(path)));
        if (PresetSource != null)
            lines.Add($"Copy preset: {FileLabel(PresetSource)} -> game profile (ReShadePreset.ini).");

        lines.AddRange(LocalSearchPaths.Select(path => "Keep local shaders/textures: reshade-shaders\\" +
            Path.GetFileName(path.TrimEnd('*', '\\', '/'))));
        if (RequiresConfirmation)
            lines.Add(GameFiles.ReplacementWarning);

        if (Conflict != null) {
            string conflict = Conflict;
            string[] paths = GameFiles.InspectionPaths(GameDirectory)
                .Concat(Links.Select(link => link.Path)).Concat(RemovedLinks)
                .Distinct().OrderByDescending(path => path.Length).ToArray();
            foreach (string path in paths) {
                conflict = conflict.Replace(path, FileLabel(path), StringComparison.OrdinalIgnoreCase);
            }
            lines.Add(conflict);
        }

        return string.Join("\n\n", lines);
    }
}

public static class InstallationPlanner {
    public static InstallationPlan CreatePlan(ManagerState state, GameProfile game) {
        if (!Enum.IsDefined(game.Api) || !Enum.IsDefined(game.Build))
            throw new NotSupportedException("Select a supported graphics API and runtime build.");

        GameProfile? previous = state.Games.SingleOrDefault(item => item.Id == game.Id);
        GameDeployment.ValidateRecordedLinks(state, previous ?? game);

        string executable = PortableExecutable.GetValidatedGamePath(game.Executable, out CpuArchitecture architecture) ??
            throw new IOException("Choose an existing local x86/x64 game executable outside Windows folders.");
        string directory = Path.GetDirectoryName(executable)!;
        string config = Path.Combine(directory, "ReShade.ini");
        LocalFiles.CheckParents(config);
        if (state.Games.Any(other => other.Id != game.Id
            && LocalFiles.Same(directory, Path.GetDirectoryName(other.Executable)!))) {
            throw new IOException("Another managed profile already uses this executable directory. " +
                "Select that profile and choose Repair / edit instead.");
        }

        string profile = ProfilePaths.DirectoryFor(state, game, executable);
        LocalFiles.Contained(state.Paths.Profiles, Path.GetRelativePath(state.Paths.Profiles, profile));
        if (previous == null && (Directory.Exists(profile) || LocalFiles.Exists(profile)))
            throw new IOException("Profile destination already exists: " + profile);

        string centralConfig = Path.Combine(profile, "ReShade.ini");
        var inspectedFiles = new Dictionary<string, GameFileInspection>(StringComparer.OrdinalIgnoreCase);
        ExistingInstallationNotice? notice = InstallationInspection.InspectDirectory(
            directory, game.Api, game.Links, includePaths: true, InspectionPaths(directory).Select(InspectFile));
        string? conflict = notice?.BlocksInstallation == true ? notice.Message : null;
        var links = new List<InstallationLink>();
        var observations = new List<string> {
            executable, game.Api.ToString(), game.Build.ToString(), architecture.ToString(), profile
        };
        if (Proxy(game.Api) is string proxy) {
            AddLink(Path.Combine(directory, proxy),
                Path.Combine(state.Paths.Binaries(game.Build), RuntimeFileName(architecture)));
        }
        AddLink(config, centralConfig);

        var removedLinks = new List<string>();
        var checkedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { directory };
        foreach (OwnedLink old in game.Links) {
            if (checkedDirectories.Add(Path.GetDirectoryName(Path.GetFullPath(old.Path))!))
                LocalFiles.CheckParents(old.Path);
            GameFileInspection file = InspectFile(old.Path);
            bool remains = links.Any(link => LocalFiles.Same(link.Path, old.Path));
            bool exists = file.Exists || file.IsDirectory;
            bool owned = file.PointsTo(old.Target);
            if (exists && !owned && (!remains || !file.CanReplaceLink)) {
                conflict = "Managed files were changed outside this app. " +
                    "Resolve this path before installing: " + old.Path;
                continue;
            }

            if (!remains && owned) {
                removedLinks.Add(old.Path);
                observations.Add($"Remove {old.Path} -> {old.Target}");
            }
        }

        string? preset = null;
        string? presetHash = null;
        string? sourceHash = null;
        string? source = conflict == null && !File.Exists(centralConfig) && InspectFile(config).HasFileTarget
            ? config : null;
        if (source != null) {
            byte[] contents = ConfigurationService.ReadConfigurationBytes(source);
            sourceHash = Convert.ToHexString(SHA256.HashData(contents));
            observations.Add("Configuration contents: " + sourceHash);
            preset = ConfigurationService.SelectedPreset(
                new IniDocument(ConfigurationService.ReadConfigurationText(contents)),
                directory);
            if (preset != null) {
                // Opening the file here makes unreadable selections fail before replacing any game files.
                presetHash = LocalFiles.Hash(preset);
                observations.Add(preset + " preset:" + presetHash);
            }
        }

        for (int i = 0; i < links.Count; i++) {
            InstallationLink link = links[i];
            if (link.Previous is { LinkTarget: null } file) {
                string hash = link.Path == source ? sourceHash! : LocalFiles.Hash(link.Path);
                link = link with { Previous = file with { Hash = hash } };
                links[i] = link;
            }

            observations.Add(link.Previous switch {
                { Hash: { } hash } => "Prior file: " + hash,
                { LinkTarget: { } linkTarget } => "Prior link: " + linkTarget,
                _ => link.ExpectedOwnedTarget == null ? "Missing" : "Managed link: " + link.ExpectedOwnedTarget
            });
        }

        string[] localPaths = ConfigurationService.LocalSearchPaths(game, false)
            .Concat(ConfigurationService.LocalSearchPaths(game, true)).ToArray();
        observations.AddRange(localPaths);
        string fingerprint = LocalFiles.HashText(string.Join("\n", observations));
        return new(directory, profile, links, removedLinks, localPaths, preset, fingerprint, conflict) {
            Executable = executable,
            Architecture = architecture,
            ConfigurationSource = source,
            ConfigurationSourceHash = sourceHash,
            PresetSourceHash = presetHash
        };

        void AddLink(string path, string target) {
            observations.Add(path + " -> " + target);
            if (IsClaimedByAnotherProfile(state, game, path)) {
                conflict = "Another managed profile already uses this file: " + path;
                return;
            }

            GameFileInspection file = InspectFile(path);
            OwnedLink? owned = game.Links.FirstOrDefault(link =>
                LocalFiles.Same(link.Path, path) && file.PointsTo(link.Target));
            if (owned == null && file.LinkTarget != null && !file.CanReplaceLink)
                conflict = "An unmanaged symbolic link occupies this path. Resolve it before installing: " + path;

            if (file.IsDirectory)
                conflict = "A directory occupies a required file path. Resolve it before installing: " + path;

            ExistingFile? previous = owned == null && file.Exists ? new(file.LinkTarget) : null;
            links.Add(new(path, target, previous) { ExpectedOwnedTarget = owned?.Target });
        }

        GameFileInspection InspectFile(string path) {
            string fullPath = Path.GetFullPath(path);
            if (!inspectedFiles.TryGetValue(fullPath, out GameFileInspection? file)) {
                file = new GameFileInspection(fullPath);
                inspectedFiles.Add(fullPath, file);
            }
            return file;
        }
    }

    public static void ValidatePlan(InstallationPlan current, InstallationPlan? reviewed, bool replaceExisting) {
        if (current.Conflict != null)
            throw new IOException(current.Conflict);

        if ((reviewed != null && current.Fingerprint != reviewed.Fingerprint)
            || (current.RequiresConfirmation && (reviewed == null || !replaceExisting)))
            throw new IOException("Review the installation changes again and confirm replacement of existing files.");
    }

}
