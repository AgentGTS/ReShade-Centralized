using System.IO.Enumeration;

namespace ReShadeCentralized;

public static class PresetShaderCheck {
    public static HashSet<string> InstalledEffects(ManagerState state, CancellationToken cancellationToken = default) {
        var effects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (InstalledPackage package in state.Packages) {
            cancellationToken.ThrowIfCancellationRequested();
            ShaderFiles.InspectPackage(package, state.Paths, cancellationToken, effects, checkComplete: false);
        }

        return effects;
    }

    public static IReadOnlyDictionary<string, string> PackageSources(
        ManagerState state,
        IReadOnlyList<ShaderPackage> catalog,
        CancellationToken cancellationToken = default) {
        var sources = new Dictionary<string, Dictionary<string, (string Name, bool Recorded)>>(
            StringComparer.OrdinalIgnoreCase);

        foreach (InstalledPackage package in state.Packages) {
            cancellationToken.ThrowIfCancellationRequested();
            AddPackage(package.Id, package.Name, package.Repository, package.Files.Keys, recorded: true);
        }

        foreach (ShaderPackage package in catalog) {
            cancellationToken.ThrowIfCancellationRequested();
            var denied = package.DeniedEffects.Select(EffectName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            AddPackage(package.Id, package.Name, package.Repository, package.EffectFiles, recorded: false, denied);
        }

        var descriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string effect, Dictionary<string, (string Name, bool Recorded)> packages) in sources) {
            cancellationToken.ThrowIfCancellationRequested();
            var ordered = packages.OrderBy(package => package.Value.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(package => package.Key, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            string[] recorded = ordered.Where(package => package.Value.Recorded)
                .Select(package => package.Value.Name).ToArray();
            string[] possible = ordered.Where(package => !package.Value.Recorded)
                .Select(package => package.Value.Name).ToArray();

            if (recorded.Length > 0) {
                string label = recorded.Length == 1 ? "Recorded in installed package: " :
                    "Recorded in installed packages: ";
                descriptions[effect] = label + string.Join(", ", recorded);
                if (possible.Length > 0)
                    descriptions[effect] += "; Other possible packages: " + string.Join(", ", possible);
            } else {
                string label = possible.Length == 1 ? "Catalog package: " : "Possible packages: ";
                descriptions[effect] = label + string.Join(", ", possible);
            }
        }

        return descriptions;

        void AddPackage(string id, string name, string repository, IEnumerable<string> paths, bool recorded,
            IReadOnlySet<string>? denied = null) {
            string packageName = !string.IsNullOrWhiteSpace(name) ? name :
                !string.IsNullOrWhiteSpace(repository) ? repository :
                !string.IsNullOrWhiteSpace(id) ? id : "Unknown package";
            string identity = !string.IsNullOrWhiteSpace(id) ? id :
                !string.IsNullOrWhiteSpace(repository) ? repository : packageName;
            foreach (string path in paths) {
                cancellationToken.ThrowIfCancellationRequested();
                if (recorded && !ShaderFiles.IsShaderRecord(path))
                    continue;

                string effect = EffectName(path);
                if (!IsEffect(effect) || denied?.Contains(effect) == true)
                    continue;
                if (!sources.TryGetValue(effect, out var packages))
                    sources[effect] = packages = new(StringComparer.OrdinalIgnoreCase);

                packages.TryAdd(identity, (packageName, recorded));
            }
        }
    }

    private static (string[] Missing, string[] Unknown) Inspect(
        GameProfile game,
        IReadOnlySet<string> installedEffects,
        CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        IniDocument config = IniDocument.Read(ConfigurationService.ConfigPath(game));
        string? presetPath = ConfigurationService.SelectedPreset(config, game.Directory);
        if (presetPath == null) {
            if (IniDocument.Split(config.Get("GENERAL", "PresetPath")).Any(path => !string.IsNullOrWhiteSpace(path)))
                throw new FileNotFoundException("The selected preset file was not found.");

            return ([], []);
        }

        var preset = new IniDocument(File.ReadAllText(presetPath));
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unknown = new List<string>();
        foreach (string entry in IniDocument.Split(preset.Get("", "Techniques"))) {
            string technique = entry.Trim();
            if (technique.Length == 0)
                continue;

            int at = technique.IndexOf('@');
            string effect = technique[(at + 1)..];
            if (at <= 0 || !IsEffect(effect)) {
                unknown.Add(technique);
            } else if (!installedEffects.Contains(effect)) {
                missing.Add(effect);
            }
        }

        string[] unresolved = ExcludeGameLocalEffects(game, config,
            missing.Order(StringComparer.OrdinalIgnoreCase).ToArray(), cancellationToken);
        return (unresolved, unknown.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static string[] ExcludeGameLocalEffects(
        GameProfile game,
        IniDocument config,
        string[] missing,
        CancellationToken cancellationToken) {
        if (missing.Length == 0 || !Path.IsPathFullyQualified(game.Executable))
            return missing;

        string? gameDirectory = Path.GetDirectoryName(Path.GetFullPath(game.Executable));
        if (gameDirectory == null)
            return missing;

        string? configuredBase = IniDocument.Split(config.Get("INSTALL", "BasePath")).FirstOrDefault();
        string baseDirectory = string.IsNullOrWhiteSpace(configuredBase)
            ? game.Directory
            : Path.GetFullPath(Environment.ExpandEnvironmentVariables(configuredBase), game.Directory);
        var unresolved = missing.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var searched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string search in IniDocument.Split(config.Get("GENERAL", "EffectSearchPaths"))) {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(search))
                continue;

            string path;
            try {
                path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(search), baseDirectory);
            } catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) {
                continue;
            }

            bool recursive = Path.GetFileName(path) == "**";
            string directory = recursive ? Path.GetDirectoryName(path)! : path;
            if ((!LocalFiles.Same(directory, gameDirectory) && !LocalFiles.IsBelow(directory, gameDirectory))
                || !searched.Add(path)
                || !Directory.Exists(directory))
                continue;

            try {
                foreach (string effect in GameLocalEffects(directory, recursive, cancellationToken)) {
                    unresolved.Remove(effect);
                    if (unresolved.Count == 0)
                        return [];
                }
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                System.Security.SecurityException) {
            }
        }

        return missing.Where(unresolved.Contains).ToArray();
    }

    private static IEnumerable<string> GameLocalEffects(
        string directory,
        bool recursive,
        CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        var options = new EnumerationOptions {
            AttributesToSkip = 0,
            IgnoreInaccessible = true,
            RecurseSubdirectories = recursive
        };
        return new FileSystemEnumerable<string>(directory,
            (ref FileSystemEntry entry) => entry.FileName.ToString(), options) {
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                (entry.Attributes & FileAttributes.ReparsePoint) == 0,
            ShouldIncludePredicate = IsAvailable
        };

        bool IsAvailable(ref FileSystemEntry entry) {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.IsDirectory || !IsEffect(entry.FileName))
                return false;

            try {
                return new GameFileInspection(entry.ToFullPath()).HasFileTarget;
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                System.Security.SecurityException) {
                return false;
            }
        }
    }

    internal static bool IsEffect(ReadOnlySpan<char> path) =>
        path.EndsWith(".fx", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".addonfx", StringComparison.OrdinalIgnoreCase);

    private static string EffectName(string path) {
        string normalized = path.Trim().Replace('\\', '/');
        return normalized[(normalized.LastIndexOf('/') + 1)..];
    }

    public static string GetWarning(
        GameProfile game,
        IReadOnlySet<string> installedEffects,
        IReadOnlyDictionary<string, string>? packageSources = null,
        CancellationToken cancellationToken = default) {
        try {
            (string[] missing, string[] unknown) = Inspect(game, installedEffects, cancellationToken);
            var warnings = new List<string>();
            if (missing.Length > 0) {
                warnings.Add(
                    "Selected preset references effects missing from central packages and game-local search paths:\n" +
                    string.Join("\n", missing.Select(effect =>
                        effect + " \u2014 " +
                        (packageSources != null && packageSources.TryGetValue(EffectName(effect), out string? source)
                            ? source : "Package unknown"))));
            }

            if (unknown.Length > 0) {
                warnings.Add("Cannot identify the effect files for these enabled techniques:\n" +
                    string.Join("\n", unknown));
            }

            return string.Join("\n\n", warnings);
        } catch (Exception error) when (LocalFiles.IsPathError(error)) {
            return "Unable to check the selected preset: " + error.Message;
        }
    }
}
