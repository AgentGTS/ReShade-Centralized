using System.Text.RegularExpressions;

namespace ReShadeCentralized;

public sealed class ShaderCatalog(Downloads downloads, StateStore store) {
    public const string CatalogUrl =
        "https://raw.githubusercontent.com/crosire/reshade-shaders/list/EffectPackages.ini";
    public const string CacheName = "CatalogCache.ini";

    public static string CanonicalRepository(string url) =>
        url.TrimEnd('/').ToLowerInvariant().Replace("radegast-ffxiv/reshade-shaders", "radegast-ffxiv/warp-fx")
        .Replace("github.com/originalnicoder/", "github.com/originalnicodr/");

    public static string PackageId(string repository) => PackageIdFor(CanonicalRepository(repository));

    private static string PackageIdFor(string canonical) {
        string slug = Regex.Replace(new Uri(canonical).AbsolutePath.Trim('/'), "[^a-z0-9]+", "-");
        string repositoryHash = LocalFiles.HashText(canonical);
        return $"{slug}-{repositoryHash[..8].ToLowerInvariant()}";
    }

    public static List<ShaderPackage> Parse(string text) => Parse(text, uniqueRepositories: false);

    private static List<ShaderPackage> Parse(string text, bool uniqueRepositories) {
        var document = new IniDocument(text);
        var packages = new List<ShaderPackage>();
        var seen = uniqueRepositories ? new HashSet<string>(StringComparer.Ordinal) : null;
        foreach (IReadOnlyDictionary<string, string> section in document.ReadSections()) {
            string repository = section.GetValueOrDefault("RepositoryUrl") ??
                throw new InvalidDataException("Package repository URL is missing.");
            Downloads.Url(repository);
            string download = section.GetValueOrDefault("DownloadUrl") ??
                throw new InvalidDataException("Package download URL is missing.");
            Downloads.Url(download);
            string canonical = CanonicalRepository(repository);
            if (seen?.Add(canonical) == false)
                continue;

            packages.Add(new() {
                Id = PackageIdFor(canonical),
                Repository = repository,
                DownloadUrl = download,
                Name = section.GetValueOrDefault("PackageName") ?? repository,
                Description = section.GetValueOrDefault("PackageDescription") ?? "",
                Required = section.GetValueOrDefault("Required") == "1",
                Enabled = section.GetValueOrDefault("Enabled") == "1",
                EffectFiles = IniDocument.Split(section.GetValueOrDefault("EffectFiles")),
                DeniedEffects = IniDocument.Split(section.GetValueOrDefault("DenyEffectFiles"))
            });
        }

        if (packages.Count == 0)
            throw new InvalidDataException("Shader catalog has no packages.");

        return packages;
    }

    public Task<List<ShaderPackage>> CatalogAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        List<ShaderPackage>? cached = ReadCachedCatalog(progress);
        if (cached != null)
            return Task.FromResult(cached);

        return RefreshAsync(() => {
            progress?.Report("No shader catalog is available. Open Shader packages > Refresh catalog to retry.");
            return [];
        }, progress, cancellationToken);
    }

    public Task<List<ShaderPackage>> RefreshAsync(IProgress<string>? progress, CancellationToken cancellationToken) =>
        RefreshAsync(null, progress, cancellationToken);

    private Task<List<ShaderPackage>> RefreshAsync(
        Func<List<ShaderPackage>>? fallback,
        IProgress<string>? progress,
        CancellationToken cancellationToken) =>
        CatalogCache.RefreshAsync(downloads, CatalogUrl, Path.Combine(store.DirectoryPath, CacheName),
            ParseRequired, fallback, progress, cancellationToken);

    private List<ShaderPackage>? ReadCachedCatalog(IProgress<string>? progress) {
        if (!store.IsSelected
            || CatalogCache.Read(Path.Combine(store.DirectoryPath, CacheName), progress) is not string cached)
            return null;

        try {
            return ParseRequired(cached);
        } catch (Exception error) when (error is InvalidDataException or ArgumentException or FormatException) {
            progress?.Report("Ignoring an invalid shader catalog cache: " + error.Message);
            return null;
        }
    }

    private static List<ShaderPackage> ParseRequired(string text) {
        List<ShaderPackage> packages = Parse(text, uniqueRepositories: true);
        return packages.Any(package => package.Required) ? packages :
            throw new InvalidDataException("Catalog is missing required standard effects.");
    }
}

public sealed class ShaderPackage {
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string Repository { get; init; } = "";
    public string DownloadUrl { get; init; } = "";
    public bool Required { get; init; }

    public bool Enabled { get; init; }
    internal bool InstalledOnly { get; init; }

    public string[] EffectFiles { get; init; } = [];
    public string[] DeniedEffects { get; init; } = [];
    public override string ToString() => Name + (Required ? " (required)" : "");
}

internal static class CatalogCache {
    private const long MaximumExistingCacheBytes = 16 * 1024 * 1024;

    public static string? Read(string path, IProgress<string>? progress = null) {
        try {
            CheckPath(path);
            var cache = new FileInfo(path);
            if (!cache.Exists)
                return null;
            if (cache.Length > MaximumExistingCacheBytes)
                throw new IOException("The catalog cache is too large to read safely.");

            return File.ReadAllText(path);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            progress?.Report("Cannot read catalog cache: " + error.Message);
            return null;
        }
    }

    public static async Task<T> RefreshAsync<T>(
        Downloads downloads,
        string url,
        string path,
        Func<string, T> parse,
        Func<T>? fallback,
        IProgress<string>? progress,
        CancellationToken cancellationToken) {
        try {
            progress?.Report("Downloading " + Path.GetFileName(new Uri(url).LocalPath) + " from upstream...");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            string text = await downloads.TextAsync(url, timeout.Token);
            T catalog = parse(text);
            await SaveAsync(path, text, parse, progress, cancellationToken);
            return catalog;
        } catch (Exception error) when (fallback != null
            && (error is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException
                    or ArgumentException or FormatException
                || (error is OperationCanceledException && !cancellationToken.IsCancellationRequested))) {
            progress?.Report("Catalog download unavailable. " + error.Message);
            return fallback();
        }
    }

    private static async Task SaveAsync<T>(
        string path,
        string text,
        Func<string, T> parse,
        IProgress<string>? progress,
        CancellationToken cancellationToken) {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool created = false;

        try {
            cancellationToken.ThrowIfCancellationRequested();
            CheckPath(path);
            byte[]? previous = null;
            var cache = new FileInfo(path);
            if (cache.Exists) {
                if (cache.Length > MaximumExistingCacheBytes) {
                    progress?.Report("Preserved an oversized catalog cache; refreshed data is available for this session: " + path);
                    return;
                }

                previous = await File.ReadAllBytesAsync(path, cancellationToken);
                try {
                    using var reader = new StreamReader(new MemoryStream(previous));
                    string previousText = await reader.ReadToEndAsync(cancellationToken);
                    if (previousText == text)
                        return;
                    _ = parse(previousText);
                } catch (Exception error) when (error is InvalidDataException or ArgumentException or FormatException) {
                    progress?.Report("Preserved an unrecognized catalog cache; refreshed data is available for this session: " + path);
                    return;
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using (var stream = new FileStream(
                temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous)) {
                created = true;
                await using var writer = new StreamWriter(stream);
                await writer.WriteAsync(text.AsMemory(), cancellationToken);
                await writer.FlushAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            CheckPath(path);
            if (previous != null && (!File.Exists(path)
                || new FileInfo(path).Length > MaximumExistingCacheBytes
                || !Enumerable.SequenceEqual(previous, await File.ReadAllBytesAsync(path, cancellationToken)))) {
                progress?.Report("Preserved a catalog cache that changed during refresh: " + path);
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: previous != null);
            created = false;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            progress?.Report("Could not save the shader catalog cache; refreshed data is available for this session. " +
                error.Message);
        } finally {
            if (created) {
                try {
                    CheckPath(temporary);
                    if (File.Exists(temporary))
                        File.Delete(temporary);
                } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
                    progress?.Report("Could not remove the temporary shader catalog cache: " + error.Message);
                }
            }
        }
    }

    private static void CheckPath(string path) {
        LocalFiles.CheckParents(path);
        if (LocalFiles.Link(path) != null || File.Exists(path)
            && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("A catalog cache cannot be a reparse point.");
    }
}
