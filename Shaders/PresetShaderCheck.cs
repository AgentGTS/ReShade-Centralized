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
        foreach (var (effect, packages) in sources) {
            cancellationToken.ThrowIfCancellationRequested();
            string[] Names(bool recorded) => packages.Values.Where(package => package.Recorded == recorded)
                .Select(package => package.Name).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            string[] recorded = Names(true);
            string[] possible = Names(false);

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

    private static (string[] Missing, string[] Unknown, string[] Unavailable) Inspect(
        GameProfile game,
        EffectIndex index,
        CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        string configPath = ConfigurationService.ConfigPath(game);
        if (!File.Exists(configPath))
            return ([], [], []);

        IniDocument config = ConfigurationService.ReadConfiguration(configPath);
        string presetPath = ConfigurationService.EffectivePreset(config, game.Directory);
        IniDocument preset = ConfigurationService.ReadConfiguration(presetPath);
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unknown = new List<string>();
        foreach (string entry in preset.GetList("", "Techniques")) {
            cancellationToken.ThrowIfCancellationRequested();
            string technique = entry.Trim();
            if (technique.Length == 0)
                continue;

            int at = technique.IndexOf('@');
            string effect = technique[(at + 1)..];
            if (at <= 0 || !IsEffect(effect)) {
                unknown.Add(technique);
            } else {
                missing.Add(effect);
            }
        }

        string[] unavailable = missing.Count == 0 ? [] :
            index.ExcludeAvailable(config, game.Directory, missing, cancellationToken);
        return (missing.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            unknown.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), unavailable);
    }

    // Shared only for one refresh. The trailing ** distinguishes a recursive search of the same root.
    internal sealed class EffectIndex {
        private sealed record SearchResult(HashSet<string> Effects, string? Unavailable);
        private readonly Dictionary<string, SearchResult> roots = new(StringComparer.OrdinalIgnoreCase);

        internal string[] ExcludeAvailable(
            IniDocument config, string directory, HashSet<string> missing, CancellationToken cancellationToken) {
            string basePath = ConfigurationService.BasePath(config, directory);
            string[] searches = config.Get("GENERAL", "EffectSearchPaths") == null
                ? ["."] : config.GetList("GENERAL", "EffectSearchPaths");
            var unavailable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string search in searches) {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(search))
                    continue;

                try {
                    string path = Path.TrimEndingDirectorySeparator(ConfigurationService.ResolvePath(search, basePath));
                    if (!roots.TryGetValue(path, out SearchResult? result))
                        roots[path] = result = Scan(path, cancellationToken);
                    missing.RemoveWhere(result.Effects.Contains);
                    if (missing.Count == 0)
                        return [];
                    if (result.Unavailable != null)
                        unavailable.Add(result.Unavailable);
                } catch (Exception error) when (LocalFiles.IsPathError(error)) {
                    unavailable.Add(search);
                }
            }
            return [.. unavailable];
        }

        private static SearchResult Scan(string search, CancellationToken cancellationToken) {
            bool recursive = Path.GetFileName(search) == "**";
            var pending = new Stack<DirectoryInfo>();
            pending.Push(new DirectoryInfo(recursive ? Path.GetDirectoryName(search)! : search));
            var effects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? unavailable = null;
            while (pending.TryPop(out DirectoryInfo? directory)) {
                cancellationToken.ThrowIfCancellationRequested();
                try {
                    foreach (FileSystemInfo entry in directory.EnumerateFileSystemInfos()) {
                        cancellationToken.ThrowIfCancellationRequested();
                        bool link = entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
                        if (entry is DirectoryInfo child) {
                            if (recursive && !link)
                                pending.Push(child);
                        } else if (IsEffect(entry.Name)
                            && (!link || new GameFileInspection(entry.FullName).HasFileTarget)) {
                            effects.Add(entry.Name);
                        }
                    }
                } catch (Exception error) when (LocalFiles.IsPathError(error)) {
                    unavailable ??= directory.FullName;
                }
            }
            return new(effects, unavailable);
        }
    }

    internal static bool IsEffect(ReadOnlySpan<char> path) =>
        path.EndsWith(".fx", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".addonfx", StringComparison.OrdinalIgnoreCase);

    private static string EffectName(string path) => Path.GetFileName(path.Trim());

    public static string GetWarning(
        GameProfile game,
        IReadOnlySet<string> installedEffects,
        IReadOnlyDictionary<string, string>? packageSources = null,
        CancellationToken cancellationToken = default) =>
        // A global set of filenames cannot establish which files this profile searches.
        GetWarning(game, new EffectIndex(), packageSources, cancellationToken);

    internal static string GetWarning(
        GameProfile game,
        EffectIndex index,
        IReadOnlyDictionary<string, string>? packageSources = null,
        CancellationToken cancellationToken = default) {
        try {
            var (missing, unknown, unavailable) = Inspect(game, index, cancellationToken);
            var warnings = new List<string>();
            if (missing.Length > 0) {
                string heading = unavailable.Length == 0
                    ? "Preset effects missing from the configured search paths:"
                    : "Unable to check these search paths:\n" + string.Join("\n", unavailable) +
                        "\n\nCould not verify these preset effects:";
                warnings.Add(heading + "\n" + string.Join("\n", missing.Select(effect =>
                    effect + " \u2014 " +
                    (packageSources?.GetValueOrDefault(EffectName(effect)) ?? "Package unknown"))));
            }

            if (unknown.Length > 0) {
                warnings.Add("Cannot identify the effect files for these enabled techniques:\n" +
                    string.Join("\n", unknown));
            }

            return string.Join("\n\n", warnings);
        } catch (Exception error) when (error is InvalidDataException || LocalFiles.IsPathError(error)) {
            return "Unable to check the selected preset: " + error.Message;
        }
    }
}
