using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ReShadeCentralized;

public enum RuntimeBuild {
    Standard,
    FullAddon
}

internal readonly record struct InstalledRuntime(Version? Version, string? Issue = null) {
    public override string ToString() => Issue ?? Version?.ToString() ?? "Not installed";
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

    internal static RuntimeBuild IdentifyBuild(string dll, CpuArchitecture expectedArchitecture) =>
        ReadDll(dll, expectedArchitecture).Build;

    private static (RuntimeBuild Build, string? Version) ReadDll(string dll, CpuArchitecture expectedArchitecture) {
        using FileStream image = File.OpenRead(dll);
        using var pe = new PEReader(image);
        PEHeaders headers = pe.PEHeaders;
        if (!headers.IsDll || PortableExecutable.Architecture(headers, dll) != expectedArchitecture)
            throw new InvalidDataException("Unexpected ReShade DLL architecture or image type.");

        FileVersionInfo file = FileVersionInfo.GetVersionInfo(dll);
        if (file.ProductName != "ReShade")
            throw new InvalidDataException("Unexpected ReShade DLL product identity.");

        // The official DLL variants differ in certificate table presence. This only classifies the build.
        RuntimeBuild build = headers.PEHeader!.CertificateTableDirectory.Size > 0
            ? RuntimeBuild.Standard : RuntimeBuild.FullAddon;
        return (build, file.ProductVersion?.Split('+', 2)[0]);
    }

    public static string ValidatePayload(string directory, RuntimeBuild expectedBuild) {
        string? version = null;
        foreach ((CpuArchitecture architecture, string stem) in PayloadArchitectures) {
            var (build, current) = ReadDll(Path.Combine(directory, stem + ".dll"), architecture);
            if (build != expectedBuild) {
                throw new InvalidDataException(
                    "The installer does not match the selected Standard or " +
                    $"{DisplayNames.For(RuntimeBuild.FullAddon)} build.");
            }

            if (!Version.TryParse(current, out _))
                throw new InvalidDataException("Invalid ReShade version.");

            if (version != null && version != current)
                throw new InvalidDataException("32-bit and 64-bit ReShade versions do not match.");

            version = current;
            ValidateManifest(Path.Combine(directory, stem + ".json"), stem);
        }

        return version!;
    }

    private static void ValidateManifest(string path, string stem) {
        using var manifest = JsonDocument.Parse(ConfigurationService.ReadConfigurationText(path));
        JsonElement layer = manifest.RootElement.GetProperty("layer");
        string? library = layer.GetProperty("library_path").GetString()?.Replace('\\', '/');
        if (layer.GetProperty("name").GetString() != "VK_LAYER_reshade"
            || layer.GetProperty("type").GetString() != "GLOBAL"
            || (library != stem + ".dll" && library != "./" + stem + ".dll"))
            throw new InvalidDataException("Unexpected Vulkan manifest identity or library path.");
    }

    internal static void ValidateInstalledDll(ManagerState state, RuntimeBuild build, CpuArchitecture architecture) {
        if (InspectDll(state, build, architecture).Issue is string issue) {
            throw new IOException($"{DisplayNames.For(build)} ({architecture}): {issue}. " +
                GameFiles.RuntimePath(state.Paths, build, architecture) + Environment.NewLine +
                "Open Runtime & storage > Update ReShade, then retry Games > Install game or Repair / edit.");
        }
    }

    private static bool HasChanged(ManagerState state, string path) =>
        state.RuntimeHashes.TryGetValue(path, out string? expected)
        && !StringComparer.OrdinalIgnoreCase.Equals(expected, LocalFiles.Hash(path));

    private static InstalledRuntime InspectDll(ManagerState state, RuntimeBuild build, CpuArchitecture architecture) {
        string path = GameFiles.RuntimePath(state.Paths, build, architecture);
        try {
            if (!LocalFiles.RequireRegularFileIfPresent(path, "Invalid runtime file."))
                return new(null, "Missing DLL");
            var (actual, productVersion) = ReadDll(path, architecture);
            Version.TryParse(productVersion, out Version? version);
            if (actual != build)
                return new(version, "Wrong build");
            if (HasChanged(state, path))
                return new(version, "Changed DLL");
            return version != null ? new(version) : new(null, "Invalid version");
        } catch (Exception error) when (error is InvalidDataException or BadImageFormatException) {
            return new(null, "Invalid DLL");
        } catch (Exception error) when (LocalFiles.IsPathError(error)
            || error is System.ComponentModel.Win32Exception) {
            return new(null, "DLL unavailable");
        }
    }

    internal static InstalledRuntime InspectInstalled(ManagerState state, RuntimeBuild build) {
        string directory = state.Paths.Binaries(build);
        if (!PayloadFiles.Any(name => File.Exists(Path.Combine(directory, name))))
            return new(null);

        Version? version = null;
        foreach (var (architecture, _) in PayloadArchitectures) {
            InstalledRuntime dll = InspectDll(state, build, architecture);
            if (dll.Issue != null)
                return dll;
            if (version != null && dll.Version != version)
                return new(null, "Version mismatch");
            version = dll.Version;
        }

        foreach (var (_, stem) in PayloadArchitectures) {
            string path = Path.Combine(directory, stem + ".json");
            try {
                if (!LocalFiles.RequireRegularFileIfPresent(path, "Invalid manifest file."))
                    return new(version, "Missing manifest");
                ValidateManifest(path, stem);
                if (HasChanged(state, path))
                    return new(version, "Changed manifest");
            } catch (Exception error) when (LocalFiles.IsPathError(error) || error is InvalidDataException
                or JsonException or InvalidOperationException or KeyNotFoundException) {
                return new(version, "Invalid manifest");
            }
        }

        return new(version);
    }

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
