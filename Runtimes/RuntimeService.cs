using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ReShadeCentralized;

public enum RuntimeBuild {
    Standard,
    FullAddon
}

public static class RuntimeService {
    public static readonly string[] PayloadFiles =
        ["ReShade32.dll", "ReShade64.dll", "ReShade32.json", "ReShade64.json"];
    internal static IReadOnlyList<RuntimeBuild> Builds { get; } = Array.AsReadOnly(Enum.GetValues<RuntimeBuild>());
    private static readonly (CpuArchitecture Architecture, string Stem)[] PayloadArchitectures =
        [(CpuArchitecture.X86, "ReShade32"), (CpuArchitecture.X64, "ReShade64")];
    private static readonly Uri OfficialSite = new("https://reshade.me/");
    private static readonly Regex InstallerLink = new(
        """href\s*=\s*["'](?<url>(?:https://(?:www\.)?reshade\.me)?/downloads/ReShade_""" +
        """Setup_(?<version>[0-9]+\.[0-9]+\.[0-9]+)(?<addon>_Addon)?\.exe)["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static async Task<Version> CheckAsync(Downloads downloads, CancellationToken cancellationToken) {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var release = await DiscoverAsync(downloads, deadline.Token);
        return Version.Parse(release.Version);
    }

    internal static async Task<(string Version, Dictionary<RuntimeBuild, string> Installers)> DiscoverAsync(
        Downloads downloads, CancellationToken cancellationToken) =>
        Discover(await downloads.TextAsync(OfficialSite.AbsoluteUri, cancellationToken).ConfigureAwait(false));

    internal static (string Version, Dictionary<RuntimeBuild, string> Installers) Discover(string html) {
        var installers = new Dictionary<RuntimeBuild, string>();
        string? version = null;
        foreach (Match match in InstallerLink.Matches(html)) {
            RuntimeBuild build = match.Groups["addon"].Success ? RuntimeBuild.FullAddon : RuntimeBuild.Standard;
            string url = new Uri(OfficialSite, match.Groups["url"].Value).AbsoluteUri;
            if (installers.TryGetValue(build, out string? prior) && prior != url)
                throw new InvalidDataException("Ambiguous official ReShade download links.");

            version ??= match.Groups["version"].Value;
            if (version != match.Groups["version"].Value)
                throw new InvalidDataException("Standard and add-on releases do not match.");

            installers[build] = url;
        }

        if (installers.Count != Builds.Count || !Version.TryParse(version, out _)) {
            throw new InvalidDataException(
                "The official download page did not provide separate Standard and " +
                $"{DisplayNames.For(RuntimeBuild.FullAddon)} installers.");
        }

        return (version, installers);
    }

    public static string ValidatePayload(string directory, RuntimeBuild expectedBuild) {
        string? version = null;
        foreach ((CpuArchitecture architecture, string stem) in PayloadArchitectures) {
            string dll = Path.Combine(directory, stem + ".dll");
            using FileStream image = File.OpenRead(dll);
            using var pe = new PEReader(image);
            PEHeaders headers = pe.PEHeaders;
            FileVersionInfo file = FileVersionInfo.GetVersionInfo(dll);
            if (PortableExecutable.Architecture(headers, dll) != architecture || file.ProductName != "ReShade")
                throw new InvalidDataException("Unexpected ReShade DLL architecture or product identity.");

            bool signed = headers.PEHeader!.CertificateTableDirectory.Size > 0;
            if (signed != (expectedBuild == RuntimeBuild.Standard)) {
                throw new InvalidDataException(
                    "The installer does not match the selected Standard or " +
                    $"{DisplayNames.For(RuntimeBuild.FullAddon)} build.");
            }

            string current = ProductVersion(file) ??
                throw new InvalidDataException("ReShade version is missing.");
            if (!Version.TryParse(current, out _))
                throw new InvalidDataException("Invalid ReShade version.");

            if (version != null && version != current)
                throw new InvalidDataException("32-bit and 64-bit ReShade versions do not match.");

            version = current;
            string json = ConfigurationService.ReadConfigurationText(Path.Combine(directory, stem + ".json"));
            using var manifest = JsonDocument.Parse(json);
            JsonElement layer = manifest.RootElement.GetProperty("layer");
            string? library = layer.GetProperty("library_path").GetString()?.Replace('\\', '/');
            if (layer.GetProperty("name").GetString() != "VK_LAYER_reshade"
                || layer.GetProperty("type").GetString() != "GLOBAL"
                || (library != stem + ".dll" && library != "./" + stem + ".dll"))
                throw new InvalidDataException("Unexpected Vulkan manifest identity or library path.");
        }

        return version!;
    }

    internal static string? ProductVersion(FileVersionInfo file) => file.ProductVersion?.Split('+', 2)[0];

    internal static string BuildDirectory(string staging, RuntimeBuild build) =>
        Path.Combine(staging, build.ToString());

    public static void Deploy(
        string staging,
        ManagerState state,
        FileTransaction transaction,
        CancellationToken cancellationToken,
        string? officialVersion = null) {
        var versions = Builds.ToDictionary(
            build => build,
            build => ValidatePayload(BuildDirectory(staging, build), build));
        if (officialVersion != null && versions.Values.Any(version => version != officialVersion))
            throw new InvalidDataException("Downloaded runtime version does not match its official link.");

        foreach ((RuntimeBuild build, string version) in versions) {
            string source = BuildDirectory(staging, build);
            string destination = state.Paths.Binaries(build);
            state.RuntimeVersions[build] = version;
            foreach (string name in PayloadFiles) {
                cancellationToken.ThrowIfCancellationRequested();
                string incoming = Path.Combine(source, name);
                string target = Path.Combine(destination, name);
                bool exists = LocalFiles.RequireRegularFileIfPresent(target,
                    "Central runtime path is not a regular file: " + target);

                string incomingHash = LocalFiles.Hash(incoming, cancellationToken);
                string? currentHash = exists ? LocalFiles.Hash(target, cancellationToken) : null;
                if (!StringComparer.OrdinalIgnoreCase.Equals(currentHash, incomingHash)) {
                    string? expected = exists ? state.RuntimeHashes.GetValueOrDefault(target) : null;
                    if (!StringComparer.OrdinalIgnoreCase.Equals(expected, currentHash)
                        || transaction.CopyValidated(incoming, target, expected, cancellationToken, incomingHash) == null)
                        throw new IOException("A modified or unmanaged file occupies the central runtime path: " +
                            target + ". Back it up or move it elsewhere before retrying.");
                }

                state.RuntimeHashes[target] = incomingHash;
            }
        }
    }
}

public sealed class RuntimeInstaller(CentralStorage storage, VulkanService vulkan, Downloads downloads) {
    public Task UpdateRuntimeAsync(IProgress<string>? progress, CancellationToken cancellationToken) =>
        DeployAsync(null, progress, cancellationToken);

    public Task ImportRuntimeAsync(
        string standardInstaller,
        string addonInstaller,
        CancellationToken cancellationToken) =>
        DeployAsync((standardInstaller, addonInstaller), null, cancellationToken);

    private Task DeployAsync(
        (string Standard, string Addon)? imports,
        IProgress<string>? progress,
        CancellationToken cancellationToken) {
        string description = imports == null
            ? "Update official ReShade runtimes" : "Import official ReShade installers";
        return storage.ChangeAsync(description, async (updatedState, transaction) => {
            using var staging = new StagingDirectory(storage.Store, storage.ReportWarning);
            void Extract(RuntimeBuild build, string path) =>
                SafeArchive.ExtractInstaller(path, RuntimeService.BuildDirectory(staging.Path, build),
                    cancellationToken);

            string? officialVersion = null;
            if (imports is { } files) {
                Extract(RuntimeBuild.Standard, files.Standard);
                Extract(RuntimeBuild.FullAddon, files.Addon);
            } else {
                var release = await RuntimeService.DiscoverAsync(downloads, cancellationToken);
                officialVersion = release.Version;
                foreach ((RuntimeBuild build, string url) in release.Installers) {
                    string path = Path.Combine(staging.Path, build + ".exe");
                    await downloads.FileAsync(url, path, progress, cancellationToken,
                        SafeArchive.MaximumInstallerBytes);
                    Extract(build, path);
                }
            }

            progress?.Report("Validating and deploying both runtime builds\u2026");
            RuntimeService.Deploy(staging.Path, updatedState, transaction, cancellationToken, officialVersion);
            if (updatedState.VulkanManaged)
                vulkan.RefreshDeployedLayers(updatedState, transaction, cancellationToken);
        }, cancellationToken);
    }
}
