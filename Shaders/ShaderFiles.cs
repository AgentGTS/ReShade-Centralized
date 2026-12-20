namespace ReShadeCentralized;

public static class ShaderFiles {
    private static readonly string[] shaderSources = [".fx", ".fxh", ".h", ".hlsl"];
    private static readonly string[] shaderTypes = [.. shaderSources, ".cfg", ".txt", ".json"];
    private static readonly string[] fallbackShaderTypes = [".fx", ".fxh"];
    private static readonly string[] textureTypes =
        [".png", ".dds", ".bmp", ".jpg", ".jpeg", ".tga", ".exr", ".webp", ".cube"];
    private static readonly string[] noticeNames =
        ["LICENSE", "LICENCE", "COPYING", "COPYRIGHT", "NOTICE", "AUTHORS", "CREDITS", "UNLICENSE", "README"];

    public static string PackageDirectory(string root, string id) {
        if (string.IsNullOrWhiteSpace(id) || Path.GetFileName(id) != id)
            throw new InvalidDataException("A shader package ID must be a single folder name.");
        return LocalFiles.Contained(root, id);
    }

    internal static ShaderInventory InspectPackages(
        ManagerState state,
        CancellationToken cancellationToken,
        Action<int, int>? progress = null) {
        var inventory = new ShaderInventory();

        int checkedPackages = 0;
        foreach (InstalledPackage package in state.Packages) {
            cancellationToken.ThrowIfCancellationRequested();
            try {
                inventory.Completeness[package.Id] = InspectPackage(package, state.Paths, cancellationToken);
            } catch (Exception error) when (error is InvalidDataException || LocalFiles.IsPathError(error)) {
                inventory.Completeness[package.Id] = false;
            }
            progress?.Invoke(++checkedPackages, state.Packages.Count);
        }

        return inventory;
    }

    public static bool IsPackageComplete(InstalledPackage package, CentralPaths paths) {
        try {
            return InspectPackage(package, paths, CancellationToken.None);
        } catch (Exception error) when (error is InvalidDataException || LocalFiles.IsPathError(error)) {
            return false;
        }
    }

    internal static bool IsShaderRecord(string key) => key.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase);

    private static bool IsEffectRecord(string key) => IsShaderRecord(key) && PresetShaderCheck.IsEffect(key);

    internal static bool InspectPackage(
        InstalledPackage package,
        CentralPaths paths,
        CancellationToken cancellationToken,
        HashSet<string>? effects = null,
        bool checkComplete = true) {
        bool complete = checkComplete && package.Files.Keys.Any(IsPayload);
        var folders = new PackageFolders(paths, package.Id);

        foreach (string key in package.Files.Keys) {
            if (!complete && effects == null)
                break;
            cancellationToken.ThrowIfCancellationRequested();
            bool effect = effects != null && IsEffectRecord(key);
            if (!complete && !effect)
                continue;
            string path = folders.Resolve(key);
            if (effect && File.Exists(path))
                effects!.Add(Path.GetFileName(key));
            complete = complete && IsManagedFile(path);
        }
        return complete;
    }

    private static bool IsManagedFile(string path) {
        try {
            return LocalFiles.RequireRegularFileIfPresent(path, "Expected a regular package file: " + path);
        } catch (Exception error) when (LocalFiles.IsPathError(error)) {
            return false;
        }
    }

    internal sealed class PackageFolders(CentralPaths paths, string id) {
        public string Shaders { get; } = PackageDirectory(paths.Shaders, id);
        public string Textures { get; } = PackageDirectory(paths.Textures, id);
        public string[] All => [Shaders, Textures];

        public string Resolve(string key) {
            if (IsShaderRecord(key))
                return LocalFiles.Contained(Shaders, key["shaders/".Length..]);
            if (key.StartsWith("textures/", StringComparison.OrdinalIgnoreCase))
                return LocalFiles.Contained(Textures, key["textures/".Length..]);
            throw new InvalidDataException("Unknown shader package file type: " + key);
        }
    }

    private static void CheckUnmodified(
        InstalledPackage? package, PackageFolders folders, CancellationToken cancellationToken) {
        HashSet<string> missing = package?.Files.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        foreach ((string kind, string directory) in new[] {
            ("shaders", folders.Shaders), ("textures", folders.Textures)
        }) {
            LocalFiles.CheckDirectory(directory);
            if (!Directory.Exists(directory))
                continue;

            foreach (string path in EnumerateFiles(directory)) {
                cancellationToken.ThrowIfCancellationRequested();
                if (package == null)
                    throw new IOException("Unmanaged files occupy the package directory: " + directory);

                string key = kind + "/" + Path.GetRelativePath(directory, path).Replace('\\', '/');
                if (!package.Files.TryGetValue(key, out string? hash)
                    || LocalFiles.Hash(path, cancellationToken) != hash) {
                    throw new IOException($"Local changes were found in {path}. Restore the original files, " +
                        "or use Shader packages > Purge shader folder to reinstall all central shader packages.");
                }
                missing.Remove(key);
            }
        }

        if (package != null && missing.Count > 0) {
            throw new IOException($"Files are missing from {package.Name}. Restore the original files, " +
                "or use Shader packages > Purge shader folder, then Apply selection.");
        }
    }

    public static IEnumerable<string> EnumerateFiles(string root) =>
        EnumerateEntries(root).Where(entry => !entry.IsDirectory).Select(entry => entry.Path);

    private static IEnumerable<(string Path, bool IsDirectory)> EnumerateEntries(string root) {
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Reparse-point directory is not supported: " + root);

        foreach (string file in Directory.EnumerateFiles(root)) {
            if (LocalFiles.Link(file) != null)
                throw new IOException("Unexpected file link: " + file);

            yield return (file, false);
        }

        foreach (string directory in Directory.EnumerateDirectories(root)) {
            yield return (directory, true);
            foreach (var entry in EnumerateEntries(directory))
                yield return entry;
        }
    }

    private static string? FindTree(
        IReadOnlyList<string> directories, IReadOnlyList<string> files, string name, string[] extensions) {
        string? nearest = directories.Where(directory =>
                Path.GetFileName(directory).Equals(name, StringComparison.OrdinalIgnoreCase))
            .MinBy(directory => directory.Length);
        if (nearest != null)
            return nearest;

        string? common = null;
        foreach (string file in files) {
            if (!extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                continue;

            common ??= Path.GetDirectoryName(file)!;
            while (!LocalFiles.IsBelow(file, common)) {
                common = Path.GetDirectoryName(common)!;
            }
        }

        return common;
    }

    public static InstalledPackage InstallExtracted(
        ShaderPackage package,
        string extracted,
        ManagerState state,
        FileTransaction transaction,
        CancellationToken cancellationToken) {
        InstalledPackage? previous = state.Packages.SingleOrDefault(packageItem => packageItem.Id == package.Id);
        var folders = new PackageFolders(state.Paths, package.Id);
        CheckUnmodified(previous, folders, cancellationToken);

        var directories = new List<string>();
        var files = new List<string>();
        foreach ((string path, bool directory) in EnumerateEntries(extracted)) {
            cancellationToken.ThrowIfCancellationRequested();
            (directory ? directories : files).Add(path);
        }

        string? shaderSource = FindTree(directories, files, "Shaders", fallbackShaderTypes);
        string? textureSource = FindTree(directories, files, "Textures", textureTypes);
        var denied = package.DeniedEffects.Select(file => Path.GetFileName(file.Trim()))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Includes(string file, string source, string[] extensions) =>
            LocalFiles.IsBelow(file, source)
            && extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)
            && !denied.Contains(Path.GetFileName(file));

        // A repository can contain screenshots or headers even when its effects have disappeared.
        bool expectsEffects = previous?.Files.Keys.Any(IsEffectRecord) == true
            || package.EffectFiles.Select(file => Path.GetFileName(file.Trim()))
                .Any(name => PresetShaderCheck.IsEffect(name) && !denied.Contains(name));
        if (expectsEffects && (shaderSource == null || !files.Any(file =>
            PresetShaderCheck.IsEffect(file) && Includes(file, shaderSource, shaderTypes)))) {
            throw new InvalidDataException($"No installable effects were found in {package.Name}. " +
                "The package was expected to supply effects.");
        }

        var installed = new InstalledPackage {
            Id = package.Id,
            Name = package.Name,
            Repository = package.Repository,
            DownloadUrl = package.DownloadUrl,
            Updated = DateTimeOffset.UtcNow
        };
        foreach ((string kind, string? source, string target, string[] extensions) in new[] {
            ("shaders", shaderSource, folders.Shaders, shaderTypes),
            ("textures", textureSource, folders.Textures, textureTypes)
        }) {
            if (source == null)
                continue;

            foreach (string file in files) {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Includes(file, source, extensions))
                    continue;

                Copy(file, kind, target, Path.GetRelativePath(source, file));
            }
        }

        if (!installed.Files.Keys.Any(IsPayload))
            throw new InvalidDataException("No supported shaders or textures remain in " + package.Name);

        foreach (string file in files) {
            cancellationToken.ThrowIfCancellationRequested();
            string path = Path.GetRelativePath(extracted, file);
            if (IsNotice(path))
                Copy(file, "shaders", folders.Shaders, "_notices/" + path);
        }

        if (previous != null) {
            foreach (string file in previous.Files.Keys.Except(installed.Files.Keys, StringComparer.OrdinalIgnoreCase)) {
                cancellationToken.ThrowIfCancellationRequested();
                string target = folders.Resolve(file);
                if (!transaction.DeleteIfUnchanged(target, expectedHash: previous.Files[file]))
                    throw new IOException("A shader file changed while it was being updated: " + target);
            }
        }

        state.Packages.RemoveAll(packageItem => packageItem.Id == package.Id);
        state.Packages.Add(installed);
        return installed;

        void Copy(string source, string kind, string target, string relative) {
            string destination = LocalFiles.Contained(target, relative);
            string key = kind + "/" + relative.Replace('\\', '/');
            if (installed.Files.ContainsKey(key))
                throw new InvalidDataException("Multiple package files target the same shader path: " + destination);

            LocalFiles.RequireRegularFileIfPresent(source, "Unexpected file link: " + source);
            string? expected = previous?.Files.GetValueOrDefault(key);
            installed.Files[key] = transaction.CopyValidated(source, destination, expected, cancellationToken)
                ?? throw new IOException("A shader file changed while it was being updated: " + destination);
        }
    }

    private static bool IsPayload(string key) {
        string extension = Path.GetExtension(key);
        return key.StartsWith("textures/", StringComparison.OrdinalIgnoreCase)
            && textureTypes.Contains(extension, StringComparer.OrdinalIgnoreCase)
            || IsShaderRecord(key)
            && !key.StartsWith("shaders/_notices/", StringComparison.OrdinalIgnoreCase)
            && shaderSources.Contains(extension, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsNotice(string path) {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not ("" or ".txt" or ".md" or ".rst" or ".html" or ".spdx"))
            return false;
        string name = Path.GetFileNameWithoutExtension(path).ToUpperInvariant();
        return noticeNames.Any(prefix => name == prefix || name.StartsWith(prefix + "-") || name.StartsWith(prefix + "_"))
            || path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(part => part.Equals("licenses", StringComparison.OrdinalIgnoreCase)
                    || part.Equals("licences", StringComparison.OrdinalIgnoreCase));
    }

    public static List<string> DuplicateEffects(ManagerState state) {
        var managedEffects = state.Packages.SelectMany(package => package.Files.Keys
            .Where(IsEffectRecord)
            .Select(path => (Name: Path.GetFileName(path), Package: package.Name)));
        return managedEffects.GroupBy(effect => effect.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => $"{group.Key}: {string.Join(", ", group.Select(effect => effect.Package))}")
            .ToList();
    }
}

internal sealed class ShaderInventory {
    public Dictionary<string, bool> Completeness { get; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class InstalledPackage {
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Repository { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public DateTimeOffset Updated { get; set; }

    public Dictionary<string, string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public InstalledPackage Clone() {
        var clone = (InstalledPackage)MemberwiseClone();
        clone.Files = new(Files, StringComparer.OrdinalIgnoreCase);
        return clone;
    }
}
