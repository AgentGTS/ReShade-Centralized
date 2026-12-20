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

    internal static IEnumerable<string> LocalSearchPaths(string directory, string folder) {
        string path = Path.Combine(directory, "reshade-shaders", folder);
        if (Directory.Exists(path))
            yield return path;
    }

    private static (List<string> Shaders, List<string> Textures) SearchPaths(
        ManagerState state, CancellationToken cancellationToken = default) {
        var shaders = new List<string>();
        var textures = new List<string>();
        foreach (InstalledPackage package in state.Packages.OrderBy(package => package.Id, StringComparer.Ordinal)) {
            cancellationToken.ThrowIfCancellationRequested();
            AddIfPresent(state.Paths.Shaders, package.Id, shaders);
            AddIfPresent(state.Paths.Textures, package.Id, textures);
        }

        return (shaders, textures);

        static void AddIfPresent(string root, string packageId, List<string> paths) {
            string directory = ShaderFiles.PackageDirectory(root, packageId);
            if (Directory.Exists(directory))
                paths.Add(directory);
        }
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
        string preset = DefaultPresetPath(game);
        bool hasPreset = CheckProfileFile(preset);
        byte[]? original = CheckProfileFile(path) ? ReadConfigurationBytes(path) : null;
        if (initialText != null && original != null)
            throw new IOException("The profile already has a configuration. Review it before importing another.");

        var document = original == null ? new IniDocument(initialText ?? "") : ParseConfiguration(original);
        string directory = Path.GetDirectoryName(game.Executable)!;
        string originalBase = BasePath(document, directory);

        string? presetPaths = document.Get("GENERAL", "PresetPath");
        if (initialText != null || string.IsNullOrWhiteSpace(presetPaths))
            document.Set("GENERAL", "PresetPath", IniDocument.Join([preset]));
        else
            document.Set("GENERAL", "PresetPath", IniDocument.Join(IniDocument.Split(presetPaths)
                .Select(presetPath => ResolvePath(presetPath, originalBase))));

        string? addonPath = IniDocument.Split(document.Get("ADDON", "AddonPath")).FirstOrDefault();
        if (addonPath != null)
            document.Set("ADDON", "AddonPath", IniDocument.Join([ResolvePath(addonPath, originalBase)]));

        document.Set("INSTALL", "BasePath", IniDocument.Join([game.Directory]));
        SetSearchPaths("EffectSearchPaths", "Shaders", searchPaths.Shaders);
        SetSearchPaths("TextureSearchPaths", "Textures", searchPaths.Textures);
        string cache = Path.Combine(game.Directory, "Cache");
        document.Set("GENERAL", "IntermediateCachePath", IniDocument.Join([cache]));
        if (!hasPreset
            && !transaction.WriteTextIfAbsent(preset, "PreprocessorDefinitions=\nTechniques=\nTechniqueSorting=\n"))
            throw new IOException("The default preset appeared during this operation; it was preserved: " + preset);

        string screenshots = LocalFiles.Contained(state.Paths.Screenshots, game.Id);
        LocalFiles.CreateDirectory(cache);
        LocalFiles.CreateDirectory(screenshots);
        document.Set("SCREENSHOT", "SavePath", IniDocument.Join([screenshots]));
        document.SetDefault("INPUT", "KeyOverlay", "36,0,0,0");
        document.SetDefault("GENERAL", "PerformanceMode", "0");
        document.SetDefault("GENERAL", "PresetTransitionDuration", "1000");
        document.SetDefault("GENERAL", "SkipLoadingDisabledEffects", "1");
        document.SetDefault("OVERLAY", "TutorialProgress", "5");
        bool saved = original == null
            ? transaction.WriteTextIfAbsent(path, document.ToString())
            : transaction.RewriteIfUnchanged(path, LocalFiles.HashBytes(original), document.ToString());
        if (!saved)
            throw new IOException("The profile configuration changed during this operation; it was preserved: " + path);

        void SetSearchPaths(string key, string folder, List<string> central) {
            string[] managed = [.. central, .. LocalSearchPaths(directory, folder)];
            var roots = managed.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var custom = IniDocument.Split(document.Get("GENERAL", key))
                .Select(path => ResolvePath(path, originalBase))
                .Where(path => !string.IsNullOrWhiteSpace(path) && !roots.Contains(path.TrimEnd('\\', '/')))
                .Where(path => removedSearchRoots == null || !removedSearchRoots.Any(root =>
                    LocalFiles.Same(path.TrimEnd('\\', '/', '*'), root) || LocalFiles.IsBelow(path, root)));
            var all = managed.Select(root => Path.Combine(root, "**")).Concat(custom);
            document.Set("GENERAL", key, IniDocument.Join(all.Distinct(StringComparer.OrdinalIgnoreCase)));
        }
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

    private static bool CheckProfileFile(string path) => LocalFiles.RequireRegularFileIfPresent(path,
        "A profile configuration or default preset must be a regular file: " + path);

    private static string ResolvePath(string path, string directory) =>
        string.IsNullOrWhiteSpace(path) || Path.IsPathFullyQualified(path) ? path : Path.GetFullPath(path, directory);

    private static string BasePath(IniDocument document, string directory) {
        string? configured = IniDocument.Split(document.Get("INSTALL", "BasePath")).FirstOrDefault();
        return string.IsNullOrWhiteSpace(configured) ? directory : Path.GetFullPath(configured, directory);
    }

}
