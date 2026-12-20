using static ReShadeCentralized.GameFiles;

namespace ReShadeCentralized;

public sealed record InstallationLink(
    OwnedLink Destination, bool ReplacesFile, string? ExpectedTarget, string? ExpectedHash);

public sealed record ReviewedFile(string Path, string Hash) {
    internal byte[] Read() {
        byte[] bytes = ConfigurationService.ReadConfigurationBytes(Path);
        if (LocalFiles.HashBytes(bytes) != Hash)
            throw new IOException("The selected file changed. Review installation again. " + Path);

        return bytes;
    }
}

public sealed record InstallationPlan(
    string Executable,
    RenderApi Api,
    RuntimeBuild Build,
    CpuArchitecture Architecture,
    string ProfileDirectory,
    IReadOnlyList<InstallationLink> Links,
    IReadOnlyList<(OwnedLink Link, bool Present)> ObsoleteLinks,
    IReadOnlyList<string> LocalSearchPaths,
    ReviewedFile? Configuration,
    ReviewedFile? Preset,
    string? Conflict) {
    public bool RequiresConfirmation => Links.Any(link => link.ReplacesFile);

    internal bool Matches(InstallationPlan? other) =>
        other != null && Executable == other.Executable && Api == other.Api && Build == other.Build
        && Architecture == other.Architecture && ProfileDirectory == other.ProfileDirectory
        && Configuration == other.Configuration && Preset == other.Preset && Conflict == other.Conflict
        && Links.SequenceEqual(other.Links) && ObsoleteLinks.SequenceEqual(other.ObsoleteLinks)
        && LocalSearchPaths.SequenceEqual(other.LocalSearchPaths);

    public string Describe(bool includeReplacementWarning = true) {
        var lines = new List<string>();
        foreach (InstallationLink link in Links) {
            (string path, string target) = link.Destination;
            string operation = !link.ReplacesFile ? "Link" :
                link.ExpectedTarget == null ? "Replace file" : "Replace link";
            string destination = Path.GetFileName(path) == "ReShade.ini" ? "game profile" : "central runtime";
            lines.Add($"{operation}: {Path.GetFileName(path)} -> {destination} ({Path.GetFileName(target)}).");
        }

        foreach ((OwnedLink link, bool present) in ObsoleteLinks) {
            if (present)
                lines.Add("Remove managed link: " + link.Path);
        }
        if (Preset != null)
            lines.Add($"Copy preset: {Path.GetFileName(Preset.Path)} -> game profile (ReShadePreset.ini).");

        lines.AddRange(LocalSearchPaths.Select(path => "Keep local shaders/textures: reshade-shaders\\" +
            Path.GetFileName(path)));
        if (RequiresConfirmation && includeReplacementWarning)
            lines.Add(ReplacementWarning);
        if (Conflict != null)
            lines.Add(Conflict);

        return string.Join("\n\n", lines);
    }
}

public static class InstallationPlanner {
    public static InstallationPlan CreatePlan(ManagerState state, GameProfile game) {
        if (!Enum.IsDefined(game.Api) || !Enum.IsDefined(game.Build))
            throw new NotSupportedException("Select a supported graphics API and runtime build.");

        GameProfile? previous = state.Games.SingleOrDefault(item => item.Id == game.Id);
        if (previous != null)
            ValidateRecordedLinks(state, previous);
        IReadOnlyList<OwnedLink> recorded = previous?.Links ?? [];

        string executable = PortableExecutable.GetValidatedGamePath(game.Executable, out CpuArchitecture architecture)
            ?? throw new IOException("Choose an existing local x86/x64 game executable outside Windows folders.");
        string directory = Path.GetDirectoryName(executable)!;
        string config = ConfigurationService.ConfigPath(directory);
        LocalFiles.CheckParents(config);
        if (state.Games.Any(other => other.Id != game.Id
            && LocalFiles.Same(directory, Path.GetDirectoryName(other.Executable)!))) {
            throw new IOException("Another managed profile already uses this executable directory. " +
                "Select that profile and choose Repair / edit instead.");
        }

        string profile = previous?.Directory ?? ProfilePaths.DirectoryFor(state.Paths, executable, game.Id);
        LocalFiles.ContainedPath(state.Paths.Profiles, profile);
        if (previous == null && LocalFiles.Occupied(profile))
            throw new IOException("Profile destination already exists: " + profile);

        var inspected = new Dictionary<string, GameFileInspection>(StringComparer.OrdinalIgnoreCase);
        ExistingInstallationNotice? notice = InstallationInspection.InspectDirectory(
            directory, game.Api, recorded, InspectFile);
        string? conflict = notice?.BlocksInstallation == true ? notice.Message : null;
        var destinations = ExpectedLinks(state.Paths, game, directory, profile, architecture).Reverse().ToArray();
        var obsolete = new List<(OwnedLink, bool)>();
        foreach (OwnedLink old in recorded) {
            if (destinations.Any(link => LocalFiles.Same(link.Path, old.Path)))
                continue;

            LocalFiles.CheckParents(old.Path);
            GameFileInspection file = InspectFile(old.Path);
            if (file.Occupied && !file.PointsTo(old.Target))
                conflict = "A managed link changed outside this app. Resolve it before installing: " + old.Path;
            obsolete.Add((old, file.Occupied));
        }

        ReviewedFile? source = null;
        ReviewedFile? preset = null;
        var links = new List<InstallationLink>();
        foreach (OwnedLink destination in destinations) {
            string path = destination.Path;
            GameFileInspection file = InspectFile(path);
            bool owned = recorded.Any(link => LocalFiles.Same(link.Path, path) && file.PointsTo(link.Target));
            if (IsClaimedByAnotherProfile(state, game, path))
                conflict = "Another managed profile already uses this file: " + path;
            else if (file.IsDirectory)
                conflict = "A directory occupies a required file path. Resolve it before installing: " + path;
            else if (!owned && file.LinkTarget != null && !file.CanReplaceLink)
                conflict = "An unmanaged symbolic link occupies this path. Resolve it before installing: " + path;

            if (conflict == null && path == config && !File.Exists(destination.Target)) {
                IniDocument? document = null;
                if (file.HasFileTarget) {
                    byte[] contents = ConfigurationService.ReadConfigurationBytes(config);
                    source = new(config, LocalFiles.HashBytes(contents));
                    document = ConfigurationService.ParseConfiguration(contents);
                } else if (previous == null)
                    document = new IniDocument();

                if (document != null && ConfigurationService.ImportPreset(document, directory) is { } selected)
                    preset = new(selected, LocalFiles.Hash(selected));
            }

            string? hash = null;
            if (conflict == null && file.Exists && file.LinkTarget == null)
                hash = source != null && path == source.Path ? source.Hash : LocalFiles.Hash(path);
            string? target = file.LinkTarget == null ? null : Path.GetFullPath(file.LinkTarget, directory);
            links.Add(new(destination, !owned && file.Exists, target, hash));
        }

        string[] localPaths = ConfigurationService.LocalSearchPaths(directory, "Shaders")
            .Concat(ConfigurationService.LocalSearchPaths(directory, "Textures")).ToArray();
        return new(executable, game.Api, game.Build, architecture, profile, links, obsolete, localPaths,
            source, preset, conflict);

        GameFileInspection InspectFile(string path) {
            string fullPath = Path.GetFullPath(path);
            if (!inspected.TryGetValue(fullPath, out GameFileInspection? file)) {
                file = new GameFileInspection(fullPath);
                inspected.Add(fullPath, file);
            }

            return file;
        }
    }

    private static void ValidateRecordedLinks(ManagerState state, GameProfile game) {
        if (!Path.IsPathFullyQualified(game.Executable) || !Path.IsPathFullyQualified(game.Directory)
            || !game.HasDefinedRenderSettings())
            throw new InvalidDataException("Cannot verify the game's recorded installation links.");

        LocalFiles.ContainedPath(state.Paths.Profiles, game.Directory);
        foreach (OwnedLink link in game.Links) {
            if (!CanManageRecordedLink(state, game, link))
                throw new IOException("Cannot verify ownership of a recorded game link. Preserved " + link.Path);
        }
    }

    public static void ValidatePlan(InstallationPlan current, InstallationPlan? reviewed, bool replaceExisting) {
        if (current.Conflict != null)
            throw new IOException(current.Conflict);

        if ((reviewed != null && !current.Matches(reviewed))
            || (current.RequiresConfirmation && (reviewed == null || !replaceExisting)))
            throw new IOException("Review the installation changes again and confirm replacement of existing files.");
    }
}
