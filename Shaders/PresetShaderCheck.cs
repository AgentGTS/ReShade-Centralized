namespace ReShadeCentralized;

public static class PresetShaderCheck {
    public static HashSet<string> InstalledEffects(ManagerState state, CancellationToken cancellationToken = default) {
        var effects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (InstalledPackage package in state.Packages) {
            cancellationToken.ThrowIfCancellationRequested();
            AddInstalledEffects(package, state.Paths, effects, cancellationToken, observed: null);
        }

        return effects;
    }

    internal static void AddInstalledEffects(
        InstalledPackage package,
        CentralPaths paths,
        HashSet<string> effects,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, bool>? observed) {
        string directory = ShaderFiles.PackageDirectory(paths.Shaders, package.Id);
        foreach (string key in package.Files.Keys) {
            cancellationToken.ThrowIfCancellationRequested();
            if (!key.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase) || !IsEffect(key))
                continue;

            // An existing linked effect can load even though the managed package is incomplete.
            if (observed?.TryGetValue(key, out bool exists) != true)
                exists = File.Exists(LocalFiles.Contained(directory, key["shaders/".Length..]));
            if (exists)
                effects.Add(Path.GetFileName(key));
        }
    }

    public static IReadOnlyDictionary<string, string> PackageSources(
        ManagerState state,
        IReadOnlyList<ShaderPackage> catalog,
        CancellationToken cancellationToken = default) {
        var sources = new Dictionary<string, Dictionary<string, (string Name, bool Recorded)>>(
            StringComparer.OrdinalIgnoreCase);

        foreach (InstalledPackage package in state.Packages) {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (string key in package.Files.Keys) {
                cancellationToken.ThrowIfCancellationRequested();
                if (key.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase))
                    Add(EffectName(key), package.Id, package.Name, package.Repository, recorded: true);
            }
        }

        foreach (ShaderPackage package in catalog) {
            cancellationToken.ThrowIfCancellationRequested();
            var denied = package.DeniedEffects.Select(EffectName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string path in package.EffectFiles) {
                cancellationToken.ThrowIfCancellationRequested();
                string effect = EffectName(path);
                if (!denied.Contains(effect))
                    Add(effect, package.Id, package.Name, package.Repository, recorded: false);
            }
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

        void Add(string effect, string id, string name, string repository, bool recorded) {
            if (!IsEffect(effect))
                return;

            string packageName = !string.IsNullOrWhiteSpace(name) ? name :
                !string.IsNullOrWhiteSpace(repository) ? repository :
                !string.IsNullOrWhiteSpace(id) ? id : "Unknown package";
            string identity = !string.IsNullOrWhiteSpace(id) ? id :
                !string.IsNullOrWhiteSpace(repository) ? repository : packageName;
            if (!sources.TryGetValue(effect, out Dictionary<string, (string Name, bool Recorded)>? packages)) {
                packages = new(StringComparer.OrdinalIgnoreCase);
                sources.Add(effect, packages);
            }

            // Installed records are added first, so catalog entries cannot replace them.
            packages.TryAdd(identity, (packageName, recorded));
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

        string gameDirectoryPrefix = Path.EndsInDirectorySeparator(gameDirectory)
            ? gameDirectory : gameDirectory + Path.DirectorySeparatorChar;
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
            if ((!LocalFiles.Same(directory, gameDirectory)
                    && !directory.StartsWith(gameDirectoryPrefix, StringComparison.OrdinalIgnoreCase))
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
        var files = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true };
        var directories = new EnumerationOptions {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true
        };
        var pending = new Stack<string>();
        pending.Push(directory);

        while (pending.TryPop(out string? current)) {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (string file in Directory.EnumerateFiles(current, "*", files)) {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsEffect(file))
                    continue;

                bool available;
                try {
                    available = new GameFileInspection(file).HasFileTarget;
                } catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                    System.Security.SecurityException) {
                    continue;
                }

                if (available) {
                    yield return Path.GetFileName(file);
                }
            }

            if (recursive) {
                foreach (string child in Directory.EnumerateDirectories(current, "*", directories)) {
                    cancellationToken.ThrowIfCancellationRequested();
                    pending.Push(child);
                }
            }
        }
    }

    private static bool IsEffect(string path) =>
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
        } catch (Exception error) when (error is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException
            or System.Security.SecurityException) {
            return "Unable to check the selected preset: " + error.Message;
        }
    }
}
