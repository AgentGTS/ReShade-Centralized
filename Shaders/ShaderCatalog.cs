using System.Text.RegularExpressions;

namespace ReShadeCentralized;

public sealed class ShaderCatalog(Downloads downloads, StateStore store) {
    public const string CatalogUrl =
        "https://raw.githubusercontent.com/crosire/reshade-shaders/list/EffectPackages.ini";
    public const string CacheName = "CatalogCache.ini";
    private string CachePath => Path.Combine(store.DirectoryPath, CacheName);

    public static string CanonicalRepository(string url) =>
        url.TrimEnd('/').ToLowerInvariant().Replace("radegast-ffxiv/reshade-shaders", "radegast-ffxiv/warp-fx")
        .Replace("github.com/originalnicoder/", "github.com/originalnicodr/");

    private static string PackageIdFor(string canonical) {
        string slug = Regex.Replace(new Uri(canonical).AbsolutePath.Trim('/'), "[^a-z0-9]+", "-");
        string repositoryHash = LocalFiles.HashText(canonical);
        return $"{slug}-{repositoryHash[..8].ToLowerInvariant()}";
    }

    public static List<ShaderPackage> Parse(string text) {
        var document = new IniDocument(text);
        var packages = new List<ShaderPackage>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (IReadOnlyDictionary<string, string> section in document.ReadSections()) {
            string repository = section.GetValueOrDefault("RepositoryUrl") ??
                throw new InvalidDataException("Package repository URL is missing.");
            Downloads.Url(repository);
            string download = section.GetValueOrDefault("DownloadUrl") ??
                throw new InvalidDataException("Package download URL is missing.");
            Downloads.Url(download);
            string canonical = CanonicalRepository(repository);
            if (!seen.Add(canonical))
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

        if (!packages.Any(package => package.Required))
            throw new InvalidDataException("Catalog is missing required standard effects.");

        return packages;
    }

    public async Task<List<ShaderPackage>> CatalogAsync(IProgress<string>? progress, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        try {
            if (ReadCache(CachePath) is { } cached)
                return Parse(ConfigurationService.ReadConfigurationText(cached));
        } catch (Exception error) when (IsCacheError(error)) {
            progress?.Report("Ignoring an unavailable or invalid shader catalog cache. " + error.Message);
        }

        try {
            return await RefreshAsync(progress, cancellationToken);
        } catch (Exception error) when (IsCacheError(error) || error is HttpRequestException
            || (error is OperationCanceledException && !cancellationToken.IsCancellationRequested)) {
            progress?.Report("Catalog download unavailable. " + error.Message +
                " Open Shader packages > Refresh catalog to retry.");
            return [];
        }
    }

    public async Task<List<ShaderPackage>> RefreshAsync(IProgress<string>? progress, CancellationToken cancellationToken) {
        progress?.Report("Downloading EffectPackages.ini from upstream...");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        string text = await downloads.TextAsync(CatalogUrl, timeout.Token).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        List<ShaderPackage> catalog = Parse(text);
        try {
            SaveCache(CachePath, text, cancellationToken);
        } catch (Exception error) when (IsCacheError(error)) {
            progress?.Report("Could not save the shader catalog cache. " +
                "Refreshed data is available for this session. " + error.Message);
        }
        return catalog;
    }

    private static bool IsCacheError(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidDataException or ArgumentException or FormatException;

    private static byte[]? ReadCache(string path) {
        if (!LocalFiles.RequireRegularFileIfPresent(path, "The catalog cache must be a regular file."))
            return null;

        using FileStream stream = File.OpenRead(path);
        return LocalFiles.ReadLimitedBytes(stream, 16 * 1024 * 1024, "The catalog cache exceeds 16 MB.");
    }

    private static void SaveCache(string path, string text, CancellationToken cancellationToken) {
        byte[]? previous = ReadCache(path);
        if (previous != null) {
            string original = ConfigurationService.ReadConfigurationText(previous);
            if (original == text)
                return;
            // A file with this name may belong to the user. Replace only a recognized catalog.
            Parse(original);
        }

        LocalFiles.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try {
            using (stream)
            using (var writer = new StreamWriter(stream))
                writer.Write(text);

            if (!previous.AsSpan().SequenceEqual(ReadCache(path)))
                throw new IOException("The catalog cache changed during refresh.");
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: previous != null);
        } catch {
            if (LocalFiles.RequireRegularFileIfPresent(temporary, "Temporary catalog file was replaced."))
                File.Delete(temporary);
            throw;
        }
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
