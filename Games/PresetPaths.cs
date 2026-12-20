using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace ReShadeCentralized;

public static partial class ConfigurationService {
    internal static string BasePath(IniDocument document, string directory) {
        string? configured = document.GetList("INSTALL", "BasePath").FirstOrDefault();
        return string.IsNullOrWhiteSpace(configured) ? directory : ResolvePath(configured, directory);
    }

    [GeneratedRegex("%([^%]*)%")]
    private static partial Regex PathVariable();

    // Expand only for inspection. ReShade accepts %% and %NAME:prefix$suffix%
    // and treats an undefined variable as empty. Keep the expressions in the INI.
    internal static string ResolvePath(string path, string directory) {
        string expanded = path.Contains('%') ? PathVariable().Replace(path, match => {
            string macro = match.Groups[1].Value;
            if (macro.Length == 0)
                return "%";
            int colon = macro.IndexOf(':');
            string name = colon < 0 ? macro : macro[..colon];
            string value = Environment.GetEnvironmentVariable(name) ?? "";
            if (colon < 0)
                return value;
            string format = macro[(colon + 1)..];
            int slot = format.IndexOf('$');
            return slot < 0 ? format : format[..slot] + value + format[(slot + 1)..];
        }) : path;
        return Path.GetFullPath(expanded, directory);
    }

    private static string RebasePath(string path, string directory) {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathFullyQualified(path)
            || path.StartsWith('%') && path.IndexOf('%', 1) > 1)
            return path;
        return Path.GetFullPath(path, directory);
    }

    private static string? PresetPath(IniDocument document, string key, string directory) {
        string? value = document.GetList("GENERAL", key).FirstOrDefault();
        return string.IsNullOrWhiteSpace(value) ? null : ResolvePath(value, directory);
    }

    // Unregister considers the selected and default presets. A start-up override
    // or a shortcut is a reference to protect, never an extra deletion candidate.
    public static string? SelectedPreset(IniDocument document, string gameDirectory) {
        string? path = PresetPath(document, "PresetPath", BasePath(document, gameDirectory));
        return path != null && File.Exists(path) ? path : null;
    }

    internal static string? ReadSelectedPreset(string path, string gameDirectory) =>
        SelectedPreset(ReadConfiguration(path), gameDirectory);

    internal static string? ImportPreset(IniDocument document, string gameDirectory) {
        string directory = BasePath(document, gameDirectory);
        string? selected = PresetPath(document, "PresetPath", directory);
        if (IsPreset(selected))
            return selected;

        string fallback = Path.Combine(directory, "ReShadePreset.ini");
        return IsPreset(fallback) ? fallback : null;
    }

    internal static string EffectivePreset(IniDocument document, string gameDirectory) {
        string directory = BasePath(document, gameDirectory);
        string? startup = PresetPath(document, "StartupPresetPath", directory);
        if (IsPreset(startup, allowNew: true))
            return startup!;
        string? selected = PresetPath(document, "PresetPath", directory);
        return IsPreset(selected, allowNew: true) ? selected! : Path.Combine(directory, "ReShadePreset.ini");
    }

    private static bool IsPreset(string? path, bool allowNew = false) {
        if (path == null || Path.GetExtension(path).ToLowerInvariant() is not (".ini" or ".txt"))
            return false;
        if (LocalFiles.AttributesIfPresent(path) is not { } attributes)
            return allowNew;
        return !attributes.HasFlag(FileAttributes.Directory) && ReadConfiguration(path).Get("", "Techniques") != null;
    }

    internal static HashSet<string>? ReferencedPresets(IEnumerable<GameProfile> games) {
        var references = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try {
            foreach (GameProfile game in games) {
                string config = ConfigPath(game);
                if (!CheckProfileFile(config))
                    return null;
                IniDocument document = ReadConfiguration(config);
                string directory = BasePath(document, game.Directory);
                Add(DefaultPresetPath(game));
                Add(Path.Combine(directory, "ReShadePreset.ini"));
                foreach (string key in new[] { "PresetPath", "StartupPresetPath", "PresetShortcutPaths" }) {
                    foreach (string value in document.GetList("GENERAL", key)) {
                        if (!string.IsNullOrWhiteSpace(value))
                            Add(ResolvePath(value, directory));
                    }
                }
            }

            return references;
        } catch (Exception error) when (error is InvalidDataException || LocalFiles.IsPathError(error)) {
            return null;
        }

        void Add(string path) {
            if (references.Add(LocalFiles.NormalizePath(path)) && LocalFiles.AttributesIfPresent(path) != null)
                references.Add(PhysicalPath(path));
        }
    }

    internal static bool IsReferencedPreset(HashSet<string> references, string path) =>
        references.Contains(LocalFiles.NormalizePath(path)) || references.Contains(PhysicalPath(path));

    // Resolve the entire path, including junctions in parent directories and short file names.
    private static string PhysicalPath(string path) {
        using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var buffer = new StringBuilder(512);
        uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length >= buffer.Capacity) {
            buffer.EnsureCapacity(checked((int)length));
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        }
        if (length == 0 || length >= buffer.Capacity)
            throw new IOException("Cannot verify the preset location: " + path);
        string resolved = buffer.ToString();
        if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + resolved[8..];
        return resolved.StartsWith(@"\\?\", StringComparison.Ordinal) ? resolved[4..] : resolved;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle file, StringBuilder path, uint pathLength, uint flags);
}
