using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ReShadeCentralized;

public enum RuntimeBuild {
    Standard,
    FullAddon
}

public sealed class RuntimeService(Downloads downloads) {
    public static readonly string[] PayloadFiles =
        ["ReShade32.dll", "ReShade64.dll", "ReShade32.json", "ReShade64.json"];
    internal static IReadOnlyList<RuntimeBuild> Builds { get; } = Array.AsReadOnly(Enum.GetValues<RuntimeBuild>());
    private static readonly (CpuArchitecture Architecture, string Stem)[] PayloadArchitectures =
        [(CpuArchitecture.X86, "ReShade32"), (CpuArchitecture.X64, "ReShade64")];
    private static readonly Uri OfficialSite = new("https://reshade.me/");
    private static readonly Regex InstallerLink = new(
        """href\s*=\s*["'](?<url>(?:https://(?:www\.)?reshade\.me)?/downloads/ReShade_""" +
        """Setup_(?<version>[0-9]+\.[0-9]+\.[0-9]+)(?<addon>_Addon)?\.exe)["']""",
        RegexOptions.IgnoreCase);

    private static Dictionary<RuntimeBuild, (string Url, string Version)> Discover(string html) {
        var result = new Dictionary<RuntimeBuild, (string Url, string Version)>();
        foreach (Match match in InstallerLink.Matches(html)) {
            RuntimeBuild build = match.Groups["addon"].Success ? RuntimeBuild.FullAddon : RuntimeBuild.Standard;
            string url = new Uri(OfficialSite, match.Groups["url"].Value).AbsoluteUri;
            if (result.TryGetValue(build, out var prior) && prior.Url != url)
                throw new InvalidDataException("Ambiguous official ReShade download links.");

            result[build] = (url, match.Groups["version"].Value);
        }

        if (result.Count != 2) {
            throw new InvalidDataException(
                "The official download page did not provide separate Standard and " +
                $"{DisplayNames.For(RuntimeBuild.FullAddon)} installers.");
        }

        return result;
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
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, stem + ".json")));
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

    internal async Task<string> StageAsync(
        string staging,
        IProgress<string>? progress,
        CancellationToken cancellationToken) {
        var links = Discover(await downloads.TextAsync(OfficialSite.AbsoluteUri, cancellationToken));
        string version = links[RuntimeBuild.Standard].Version;
        if (links[RuntimeBuild.FullAddon].Version != version)
            throw new InvalidDataException("Standard and add-on releases do not match.");

        foreach ((RuntimeBuild build, var link) in links) {
            string installer = Path.Combine(staging, build + ".exe");
            await downloads.FileAsync(link.Url, installer, progress, cancellationToken, SafeArchive.MaximumInstallerBytes);
            SafeArchive.ExtractInstaller(installer, Path.Combine(staging, build.ToString()), cancellationToken);
        }

        return version;
    }

    public static void Deploy(
        string staging,
        ManagerState state,
        FileTransaction transaction,
        CancellationToken cancellationToken,
        string? officialVersion = null) {
        var versions = Builds.ToDictionary(
            build => build,
            build => ValidatePayload(Path.Combine(staging, build.ToString()), build));
        if (officialVersion != null && versions.Values.Any(version => version != officialVersion))
            throw new InvalidDataException("Downloaded runtime version does not match its official link.");

        foreach ((RuntimeBuild build, string version) in versions) {
            string source = Path.Combine(staging, build.ToString());
            string destination = state.Paths.Binaries(build);
            state.RuntimeVersions[build] = version;
            foreach (string name in PayloadFiles) {
                cancellationToken.ThrowIfCancellationRequested();
                string incoming = Path.Combine(source, name);
                string target = Path.Combine(destination, name);
                LocalFiles.CheckParents(target);
                if (LocalFiles.Link(target) != null)
                    throw new IOException("Central runtime file is a symbolic link: " + target);

                bool exists = File.Exists(target);
                if (exists && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Central runtime file is a reparse point: " + target);

                string incomingHash = LocalFiles.Hash(incoming, cancellationToken);
                string? currentHash = exists ? LocalFiles.Hash(target, cancellationToken) : null;
                if (string.Equals(currentHash, incomingHash, StringComparison.OrdinalIgnoreCase)) {
                    state.RuntimeHashes[target] = incomingHash;
                    continue;
                }

                string? expected = exists ? state.RuntimeHashes.GetValueOrDefault(target) : null;
                if (!string.Equals(expected, currentHash, StringComparison.OrdinalIgnoreCase)
                    || transaction.CopyValidated(incoming, target, expected, cancellationToken, incomingHash) == null)
                    throw new IOException("A modified or unmanaged file occupies the central runtime path: " +
                        target + ". Back it up or move it elsewhere before retrying.");

                state.RuntimeHashes[target] = incomingHash;
            }
        }
    }
}

public sealed class RuntimeInstaller(CentralStorage storage, VulkanService vulkan, Downloads downloads) {
    public Task UpdateRuntimeAsync(IProgress<string>? progress, CancellationToken cancellationToken) =>
        DeployAsync("Update official ReShade runtimes", async staging => {
            string version = await new RuntimeService(downloads).StageAsync(staging, progress, cancellationToken);
            progress?.Report("Validating and deploying both runtime builds\u2026");
            return version;
        }, cancellationToken);

    public Task ImportRuntimeAsync(
        string standardInstaller,
        string addonInstaller,
        CancellationToken cancellationToken) =>
        DeployAsync("Import official ReShade installers", staging => {
            SafeArchive.ExtractInstaller(
                standardInstaller, Path.Combine(staging, RuntimeBuild.Standard.ToString()), cancellationToken);
            SafeArchive.ExtractInstaller(
                addonInstaller, Path.Combine(staging, RuntimeBuild.FullAddon.ToString()), cancellationToken);
            return Task.FromResult<string?>(null);
        }, cancellationToken);

    private Task DeployAsync(string description, Func<string, Task<string?>> stage, CancellationToken cancellationToken) =>
        storage.ChangeAsync(description, async (updatedState, transaction) => {
            using var staging = new StagingDirectory(storage.Store, storage.ReportWarning);
            string? officialVersion = await stage(staging.Path);

            RuntimeService.Deploy(staging.Path, updatedState, transaction, cancellationToken, officialVersion);
            if (updatedState.VulkanManaged)
                vulkan.RefreshDeployedLayers(updatedState, transaction, cancellationToken);
        }, cancellationToken);
}
