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
        ManagerState? state,
        CancellationToken cancellationToken,
        Action<int, int>? progress = null) {
        var inventory = new ShaderInventory();
        if (state == null)
            return inventory;

        var observed = state.Games.Count > 0 ? new Dictionary<string, bool>(StringComparer.Ordinal) : null;
        int checkedPackages = 0;
        foreach (InstalledPackage package in state.Packages) {
            cancellationToken.ThrowIfCancellationRequested();
            observed?.Clear();
            inventory.Completeness[package.Id] = IsPackageComplete(package, state.Paths, cancellationToken, observed);
            if (observed != null) {
                try {
                    PresetShaderCheck.AddInstalledEffects(
                        package, state.Paths, inventory.InstalledEffects, cancellationToken, observed);
                } catch (Exception error) when (error is IOException or InvalidDataException
                    or UnauthorizedAccessException or ArgumentException or NotSupportedException
                    or System.Security.SecurityException) {
                    inventory.EffectWarning = "Unable to check central shader packages: " + error.Message;
                    observed = null;
                }
            }

            progress?.Invoke(++checkedPackages, state.Packages.Count);
        }

        return inventory;
    }

    public static bool IsPackageComplete(InstalledPackage package, CentralPaths paths) =>
        IsPackageComplete(package, paths, CancellationToken.None, observed: null);

    private static bool IsPackageComplete(
        InstalledPackage package,
        CentralPaths paths,
        CancellationToken cancellationToken,
        Dictionary<string, bool>? observed) {
        if (!package.Files.Keys.Any(IsPayload))
            return false;
        try {
            string? shaderDirectory = null;
            string? textureDirectory = null;
            foreach (string key in package.Files.Keys) {
                cancellationToken.ThrowIfCancellationRequested();
                int slash = key.IndexOf('/');
                if (slash < 0)
                    return false;
                string? directory = key.AsSpan(0, slash) switch {
                    "shaders" => shaderDirectory ??= PackageDirectory(paths.Shaders, package.Id),
                    "textures" => textureDirectory ??= PackageDirectory(paths.Textures, package.Id),
                    _ => null
                };
                if (directory == null)
                    return false;

                string file = LocalFiles.Contained(directory, key[(slash + 1)..]);
                LocalFiles.CheckParents(file);
                if (LocalFiles.Link(file) != null)
                    return false;

                bool exists = File.Exists(file);
                if (observed != null)
                    observed[key] = exists;
                if (!exists)
                    return false;
            }

            return true;
        } catch (Exception error) when (error is IOException or ArgumentException or InvalidDataException) {
            return false;
        }
    }

    public static void CheckUnmodified(
        InstalledPackage package,
        CentralPaths paths,
        CancellationToken cancellationToken = default) {
        var missing = package.Files.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach ((string kind, string root) in new[] {
            ("shaders", paths.Shaders),
            ("textures", paths.Textures)
        }) {
            string directory = PackageDirectory(root, package.Id);
            if (!Directory.Exists(directory))
                continue;

            foreach (string path in EnumerateFiles(directory)) {
                cancellationToken.ThrowIfCancellationRequested();
                string key = kind + "/" + Path.GetRelativePath(directory, path).Replace('\\', '/');
                if (!package.Files.TryGetValue(key, out string? hash) || LocalFiles.Hash(path, cancellationToken) != hash)
                {
                    throw new IOException($"Local changes were found in {path}. Restore the original files, " +
                        "or use Shader packages > Purge shader folder to reinstall all central shader packages.");
                }
                missing.Remove(key);
            }
        }

        if (missing.Count > 0) {
            throw new IOException($"Files are missing from {package.Name}. Restore the original files, " +
                "or use Shader packages > Purge shader folder, then Apply selection.");
        }
    }

    public static IEnumerable<string> EnumerateFiles(string root) => EnumerateFiles(root, visitDirectory: null);

    private static IEnumerable<string> EnumerateFiles(string root, Action<string>? visitDirectory) {
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Reparse-point directory is not supported: " + root);

        foreach (string file in Directory.EnumerateFiles(root)) {
            if (LocalFiles.Link(file) != null)
                throw new IOException("Unexpected file link: " + file);

            yield return file;
        }

        foreach (string directory in Directory.EnumerateDirectories(root)) {
            visitDirectory?.Invoke(directory);
            foreach (string file in EnumerateFiles(directory, visitDirectory)) {
                yield return file;
            }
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
            while (!IsInside(file, common)) {
                common = Path.GetDirectoryName(common)!;
            }
        }

        return common;
    }

    private static bool IsInside(string file, string directory) {
        ReadOnlySpan<char> prefix = directory.AsSpan().TrimEnd(Path.DirectorySeparatorChar);
        return file.Length > prefix.Length && file[prefix.Length] == Path.DirectorySeparatorChar
            && file.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static InstalledPackage InstallExtracted(
        ShaderPackage package,
        string extracted,
        ManagerState state,
        FileTransaction transaction,
        CancellationToken cancellationToken) {
        InstalledPackage? previous = state.Packages.SingleOrDefault(packageItem => packageItem.Id == package.Id);
        if (previous != null)
            CheckUnmodified(previous, state.Paths, cancellationToken);

        string shaderTarget = PackageDirectory(state.Paths.Shaders, package.Id);
        string textureTarget = PackageDirectory(state.Paths.Textures, package.Id);
        if (previous == null) {
            string[] occupied = new[] { shaderTarget, textureTarget }
                .Where(path => Directory.Exists(path) && EnumerateFiles(path).Any()).ToArray();
            if (occupied.Length > 0) {
                throw new IOException("Unmanaged files occupy the package directory: " + string.Join(", ", occupied) +
                    ". Use Shader packages > Purge shader folder, then Apply selection " +
                    "to reinstall all central shader packages.");
            }
        }

        var directories = new List<string>();
        var files = new List<string>();
        foreach (string file in EnumerateFiles(extracted, directory => {
            cancellationToken.ThrowIfCancellationRequested();
            directories.Add(directory);
        })) {
            cancellationToken.ThrowIfCancellationRequested();
            files.Add(file);
        }

        string? shaderSource = FindTree(directories, files, "Shaders", fallbackShaderTypes);
        string? textureSource = FindTree(directories, files, "Textures", textureTypes);
        var denied = package.DeniedEffects.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var installed = new InstalledPackage {
            Id = package.Id,
            Name = package.Name,
            Repository = package.Repository,
            DownloadUrl = package.DownloadUrl,
            Updated = DateTimeOffset.UtcNow
        };
        foreach ((string kind, string? source, string target, string[] extensions) in new[] {
            ("shaders", shaderSource, shaderTarget, shaderTypes),
            ("textures", textureSource, textureTarget, textureTypes)
        }) {
            if (source == null)
                continue;

            foreach (string file in files) {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsInside(file, source) || !extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)
                    || denied.Contains(Path.GetFileName(file)))
                    continue;

                string relative = Path.GetRelativePath(source, file);
                string destination = LocalFiles.Contained(target, relative);
                string key = kind + "/" + relative.Replace('\\', '/');
                CopyPackageFile(file, destination, key, previous, installed, transaction, cancellationToken);
            }
        }

        if (!installed.Files.Keys.Any(IsPayload))
            throw new InvalidDataException("No supported shaders or textures remain in " + package.Name);

        foreach (string file in files) {
            cancellationToken.ThrowIfCancellationRequested();
            string path = Path.GetRelativePath(extracted, file);
            if (!IsNotice(path))
                continue;

            string relative = "_notices/" + path.Replace('\\', '/');
            string destination = LocalFiles.Contained(shaderTarget, relative);
            CopyPackageFile(file, destination, "shaders/" + relative, previous, installed, transaction, cancellationToken);
        }

        if (previous != null) {
            foreach (string file in previous.Files.Keys.Except(installed.Files.Keys, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                int slash = file.IndexOf('/');
                string root = file[..slash] == "shaders" ? shaderTarget : textureTarget;
                string target = LocalFiles.Contained(root, file[(slash + 1)..]);
                if (!transaction.DeleteIfUnchanged(target, expectedHash: previous.Files[file]))
                    throw new IOException("A shader file changed while it was being updated: " + target);
            }
        }

        state.Packages.RemoveAll(packageItem => packageItem.Id == package.Id);
        state.Packages.Add(installed);
        return installed;
    }

    private static void CopyPackageFile(
        string source,
        string destination,
        string key,
        InstalledPackage? previous,
        InstalledPackage installed,
        FileTransaction transaction,
        CancellationToken cancellationToken) {
        if (installed.Files.ContainsKey(key))
            throw new InvalidDataException("Multiple package files target the same shader path: " + destination);

        LocalFiles.CheckParents(source);
        if (LocalFiles.Link(source) != null)
            throw new IOException("Unexpected file link: " + source);

        string? expected = previous != null && previous.Files.TryGetValue(key, out string? hash) ? hash : null;
        installed.Files[key] = transaction.CopyValidated(source, destination, expected, cancellationToken)
            ?? throw new IOException("A shader file changed while it was being updated: " + destination);
    }

    private static bool IsPayload(string key) {
        string extension = Path.GetExtension(key);
        return key.StartsWith("textures/", StringComparison.OrdinalIgnoreCase)
            && textureTypes.Contains(extension, StringComparer.OrdinalIgnoreCase)
            || key.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase)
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
            .Where(path => path.StartsWith("shaders/") && path.EndsWith(".fx", StringComparison.OrdinalIgnoreCase))
            .Select(path => (Name: Path.GetFileName(path), Package: package.Name)));
        return managedEffects.GroupBy(effect => effect.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => $"{group.Key}: {string.Join(", ", group.Select(effect => effect.Package))}")
            .ToList();
    }
}

internal sealed class ShaderInventory {
    public Dictionary<string, bool> Completeness { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> InstalledEffects { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? EffectWarning { get; set; }
}

public sealed class InstalledPackage {
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Repository { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public DateTimeOffset Updated { get; set; }

    public Dictionary<string, string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public InstalledPackage Clone() => new() {
        Id = Id,
        Name = Name,
        Repository = Repository,
        DownloadUrl = DownloadUrl,
        Updated = Updated,
        Files = new(Files, StringComparer.OrdinalIgnoreCase)
    };
}
