using System.Text;

namespace ReShadeCentralized;

public static class ConfigurationService {
    private static readonly Encoding strictUtf8 = new UTF8Encoding(false, true);
    private static readonly Encoding[] bomEncodings = [
        new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
        new UTF8Encoding(true, true), new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true)
    ];

    public static string ConfigPath(GameProfile game) => ConfigPath(game.Directory);
    internal static string ConfigPath(string directory) => Path.Combine(directory, "ReShade.ini");
    internal static string DefaultPresetPath(GameProfile game) => Path.Combine(game.Directory, "ReShadePreset.ini");

    public static string? SelectedPreset(IniDocument document, string gameDirectory) {
        string? selected = IniDocument.Split(document.Get("GENERAL", "PresetPath")).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(selected))
            return null;

        string path = Path.GetFullPath(selected, BasePath(document, gameDirectory));
        return LocalFiles.AttributesIfPresent(path) is { } attributes
            && !attributes.HasFlag(FileAttributes.Directory) && File.Exists(path) ? path : null;
    }

    internal static string? ReadSelectedPreset(string path, string gameDirectory) =>
        SelectedPreset(ReadConfiguration(path), gameDirectory);

    public static IEnumerable<string> LocalSearchPaths(GameProfile game, bool textures) {
        if (string.IsNullOrWhiteSpace(game.Executable))
            yield break;

        string path = Path.Combine(Path.GetDirectoryName(game.Executable)!, "reshade-shaders",
            textures ? "Textures" : "Shaders");
        if (Directory.Exists(path))
            yield return Path.Combine(path, "**");
    }

    private static (List<string> Shaders, List<string> Textures) SearchPaths(
        ManagerState state, CancellationToken cancellationToken = default) {
        var shaders = new List<string>();
        var textures = new List<string>();
        string shaderRoot = state.Paths.Shaders;
        string textureRoot = state.Paths.Textures;
        foreach (InstalledPackage package in state.Packages.OrderBy(package => package.Id, StringComparer.Ordinal)) {
            cancellationToken.ThrowIfCancellationRequested();
            AddIfPresent(shaderRoot, package.Id, shaders);
            AddIfPresent(textureRoot, package.Id, textures);
        }

        return (shaders, textures);

        static void AddIfPresent(string root, string packageId, List<string> paths) {
            string directory = ShaderFiles.PackageDirectory(root, packageId);
            if (Directory.Exists(directory))
                paths.Add(Path.Combine(directory, "**"));
        }
    }

    private static string ManagedList(IEnumerable<string> existing, IEnumerable<string> desired) {
        string[] desiredPaths = desired.ToArray();
        var recursiveRoots = desiredPaths
            .Where(path => path.EndsWith(Path.DirectorySeparatorChar + "**"))
            .Select(path => path[..^3])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var customPaths = existing.Where(path => path.Length > 0 && !recursiveRoots.Contains(path.TrimEnd('\\', '/')));

        return IniDocument.Join(desiredPaths.Concat(customPaths).Distinct(StringComparer.OrdinalIgnoreCase));
    }

    public static void Update(
        ManagerState state,
        GameProfile game,
        FileTransaction transaction,
        string? initialText = null,
        IReadOnlyList<string>? removedSearchRoots = null) =>
        Update(state, game, transaction, SearchPaths(state), initialText, removedSearchRoots);

    internal static void UpdateAll(
        ManagerState state,
        FileTransaction transaction,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? removedSearchRoots = null) {
        if (state.Games.Count == 0)
            return;

        var searchPaths = SearchPaths(state, cancellationToken);
        foreach (GameProfile game in state.Games) {
            cancellationToken.ThrowIfCancellationRequested();
            Update(state, game, transaction, searchPaths, initialText: null, removedSearchRoots);
        }
    }

    private static void Update(
        ManagerState state,
        GameProfile game,
        FileTransaction transaction,
        (List<string> Shaders, List<string> Textures) searchPaths,
        string? initialText,
        IReadOnlyList<string>? removedSearchRoots) {
        if (!Path.IsPathFullyQualified(game.Directory))
            throw new InvalidDataException("The game profile must be inside central storage.");
        LocalFiles.ContainedPath(state.Paths.Profiles, game.Directory);
        string path = ConfigPath(game);
        CheckProfileFile(path);
        string preset = DefaultPresetPath(game);
        CheckProfileFile(preset);
        byte[]? original = File.Exists(path) ? ReadConfigurationBytes(path) : null;
        string? expectedHash = original == null ? null : LocalFiles.HashBytes(original);
        string text = original == null ? "" : ReadConfigurationText(original);
        var document = new IniDocument(initialText ?? text);
        string originalBase = BasePath(document, Path.GetDirectoryName(game.Executable)!);

        string? presetPaths = document.Get("GENERAL", "PresetPath");
        if (presetPaths != null) {
            document.Set("GENERAL", "PresetPath", IniDocument.Join(IniDocument.Split(presetPaths)
                .Select(presetPath => ResolvePath(presetPath, originalBase))));
        }

        string? addonPath = IniDocument.Split(document.Get("ADDON", "AddonPath")).FirstOrDefault();
        if (addonPath != null)
            document.Set("ADDON", "AddonPath", IniDocument.Join([ResolvePath(addonPath, originalBase)]));

        document.Set("INSTALL", "BasePath", IniDocument.Join([game.Directory]));
        foreach (bool textures in new[] { false, true }) {
            string key = textures ? "TextureSearchPaths" : "EffectSearchPaths";
            IEnumerable<string> existing = IniDocument.Split(document.Get("GENERAL", key))
                .Select(searchPath => ResolvePath(searchPath, originalBase));
            if (removedSearchRoots != null) {
                existing = existing.Where(search =>
                    string.IsNullOrWhiteSpace(search) || !removedSearchRoots.Any(root =>
                        LocalFiles.Same(search.TrimEnd('\\', '/', '*'), root)
                        || search.StartsWith(root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar,
                            StringComparison.OrdinalIgnoreCase)));
            }
            List<string> central = textures ? searchPaths.Textures : searchPaths.Shaders;
            document.Set("GENERAL", key, ManagedList(existing, central.Concat(LocalSearchPaths(game, textures))));
        }
        string cache = Path.Combine(game.Directory, "Cache");
        document.Set("GENERAL", "IntermediateCachePath", IniDocument.Join([cache]));
        if (!File.Exists(preset)
            && !transaction.WriteTextIfAbsent(preset, "PreprocessorDefinitions=\nTechniques=\nTechniqueSorting=\n"))
            throw new IOException("The default preset appeared during this operation; it was preserved: " + preset);

        string? selectedPreset = document.Get("GENERAL", "PresetPath");
        bool resetPreset = initialText != null || string.IsNullOrWhiteSpace(selectedPreset);
        if (resetPreset)
            document.Set("GENERAL", "PresetPath", IniDocument.Join([preset]));

        string screenshots = LocalFiles.Contained(state.Paths.Screenshots, game.Id);
        LocalFiles.CheckDirectory(cache);
        LocalFiles.CheckDirectory(screenshots);
        Directory.CreateDirectory(cache);
        Directory.CreateDirectory(screenshots);
        document.Set("SCREENSHOT", "SavePath", IniDocument.Join([screenshots]));
        document.SetDefault("INPUT", "KeyOverlay", "36,0,0,0");
        document.SetDefault("GENERAL", "PerformanceMode", "0");
        document.SetDefault("GENERAL", "PresetTransitionDuration", "1000");
        bool saved = expectedHash == null
            ? transaction.WriteTextIfAbsent(path, document.ToString())
            : transaction.RewriteIfUnchanged(path, expectedHash, document.ToString());
        if (!saved)
            throw new IOException("The profile configuration changed during this operation; it was preserved: " + path);
    }

    internal static byte[] ReadConfigurationBytes(string path) {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] bytes = LocalFiles.ReadLimitedBytes(stream, 16 * 1024 * 1024,
            "The configuration is too large; it was preserved: " + path);
        if (stream.ReadByte() != -1)
            throw new IOException("The configuration changed while it was being read: " + path);
        return bytes;
    }

    internal static string ReadConfigurationText(byte[] bytes) {
        ReadOnlySpan<byte> content = bytes;
        Encoding encoding = strictUtf8;
        foreach (Encoding candidate in bomEncodings) {
            if (content.StartsWith(candidate.Preamble)) {
                encoding = candidate;
                content = content[candidate.Preamble.Length..];
                break;
            }
        }

        try {
            string text = encoding.GetString(content);
            if (text.Contains('\0'))
                throw new InvalidDataException("The configuration contains binary data; it was preserved.");
            return text;
        } catch (DecoderFallbackException error) {
            throw new InvalidDataException("The configuration text encoding is invalid; it was preserved.", error);
        }
    }

    internal static string ReadConfigurationText(string path) => ReadConfigurationText(ReadConfigurationBytes(path));

    internal static IniDocument ReadConfiguration(string path) => new(ReadConfigurationText(path));

    internal static IniDocument ParseConfiguration(byte[] contents) => new(ReadConfigurationText(contents));

    private static void CheckProfileFile(string path) => LocalFiles.RequireRegularFileIfPresent(path,
        "A profile configuration or default preset must be a regular file: " + path);

    private static string ResolvePath(string path, string directory) =>
        string.IsNullOrWhiteSpace(path) || Path.IsPathFullyQualified(path) ? path : Path.GetFullPath(path, directory);

    private static string BasePath(IniDocument document, string directory) {
        string? configured = IniDocument.Split(document.Get("INSTALL", "BasePath")).FirstOrDefault();
        return string.IsNullOrWhiteSpace(configured) ? directory : Path.GetFullPath(configured, directory);
    }

}
