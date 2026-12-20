using System.Text.Json;

namespace ReShadeCentralized;

public sealed record VulkanInspection(
    bool IsApplied,
    string Message,
    IReadOnlyList<string> Consumers,
    string? Error = null) {
    public bool HasExternalLayers { get; init; }
    internal IReadOnlyDictionary<CpuArchitecture, RuntimeBuild> Builds { get; init; } =
        new Dictionary<CpuArchitecture, RuntimeBuild>();

    public RuntimeBuild? BuildFor(CpuArchitecture architecture) =>
        Builds.TryGetValue(architecture, out RuntimeBuild build) ? build : null;
}

public sealed class VulkanRemovalResult {
    public int RemovedCount { get; internal set; }
    public List<string> Preserved { get; } = [];
}

public sealed partial class VulkanService(ILayerRegistry registry) {
    private const string DisabledLayer = "An existing shared layer is disabled or explicit. Use its installer to enable it.";
    private static readonly string[] LayerViews = ["32", "64"];

    private sealed class LayerManifest(string path, string library) {
        private CpuArchitecture? architecture;

        public string AppsPath { get; } = AppListPath(Path.GetDirectoryName(path)!);
        public CpuArchitecture Architecture => architecture ??= PortableExecutable.Architecture(library);
        public RuntimeBuild Build => RuntimeService.IdentifyBuild(library, Architecture);
    }

    private sealed record RegisteredLayer(LayerRegistration Registration, LayerManifest Manifest);

    private List<RegisteredLayer> RegisteredLayers(Action<string, string>? reportError = null) {
        var layers = new List<RegisteredLayer>();
        var manifests = new Dictionary<string, LayerManifest?>(StringComparer.OrdinalIgnoreCase);
        foreach (LayerRegistration registration in registry.Enumerate()) {
            string path = registration.Manifest;
            if (!manifests.TryGetValue(path, out LayerManifest? manifest)) {
                try {
                    manifest = ReadLayerManifest(path);
                } catch (Exception error) when (reportError != null && IsLayerInspectionError(error)) {
                    reportError(registration.View, error.Message);
                    continue;
                }
                manifests.Add(path, manifest);
            }
            if (manifest != null)
                layers.Add(new(registration, manifest));
        }

        return layers;
    }

    private static LayerManifest? ReadLayerManifest(string path) {
        bool recognized = Path.GetFileName(path).Contains("reshade", StringComparison.OrdinalIgnoreCase);
        try {
            if (File.Exists(path)) {
                using var manifest = JsonDocument.Parse(ConfigurationService.ReadConfigurationText(path));
                if (manifest.RootElement.TryGetProperty("layer", out JsonElement layer)
                    && layer.TryGetProperty("name", out JsonElement name)
                    && name.GetString() == "VK_LAYER_reshade") {
                    recognized = true;
                    return new(path, ReadLayerLibrary(path, layer));
                }
            }
        } catch (Exception error) when (IsLayerInspectionError(error)) {
            if (recognized)
                throw new InvalidDataException("Check the existing Vulkan layer: " + path, error);
        }

        return recognized ? throw new InvalidDataException("Check the existing Vulkan layer: " + path) : null;
    }

    private static string ReadLayerLibrary(string manifest, JsonElement layer) {
        string library = layer.GetProperty("library_path").GetString()
            ?? throw new InvalidDataException("Missing layer library path.");
        string path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(manifest)!, library));
        if (!PortableExecutable.IsReShade(path))
            throw new InvalidDataException("Cannot verify the existing ReShade layer DLL: " + path);

        return path;
    }

    private static bool MatchesArchitecture(RegisteredLayer layer, string view) =>
        layer.Registration.View == view && ViewFor(layer.Manifest.Architecture) == view;

    private static RegisteredLayer[] LayersInView(IEnumerable<RegisteredLayer> layers, string view) =>
        layers.Where(layer => MatchesArchitecture(layer, view)).ToArray();

    private bool IsEnabled(RegisteredLayer layer) =>
        layer.Registration.Kind == "Implicit" && registry.Read(layer.Registration) == 0;

    private static RuntimeBuild? EffectiveBuild(RegisteredLayer[] enabled) {
        RuntimeBuild[] builds = enabled.Select(layer => layer.Manifest.Build).Distinct().ToArray();
        return builds.Length == 1 ? builds[0] : null;
    }

    public VulkanInspection Inspect(ManagerState state) {
        var consumers = VulkanGames(state).Select(game => game.Executable).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var builds = new Dictionary<CpuArchitecture, RuntimeBuild>();
        var details = new List<string>();
        var errors = new List<string>();
        bool external = false;
        bool mismatch = false;
        try {
            var invalid = new HashSet<string>();
            List<RegisteredLayer> layers = RegisteredLayers((view, message) => {
                invalid.Add(view);
                errors.Add(message);
            });
            foreach (string view in LayerViews) {
                string label = view == "32" ? "x86" : "x64";
                string status = "layer could not be verified";
                try {
                    if (!invalid.Contains(view))
                        status = InspectView(LayersInView(layers, view), view);
                } catch (Exception error) when (IsLayerInspectionError(error)) {
                    errors.Add(error.Message);
                }
                details.Add($"{label} {status}.");
            }

            var nonVulkan = state.Games.Where(game => game.Api != RenderApi.Vulkan)
                .Select(game => LocalFiles.NormalizePath(game.Executable))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            IEnumerable<string> appLists = layers.Select(layer => layer.Manifest.AppsPath)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (string application in appLists.SelectMany(ReadAppEntries)) {
                if (nonVulkan.Count == 0 || NormalizeConsumerPath(application) is not { } path || !nonVulkan.Contains(path))
                    consumers.Add(application);
            }
        } catch (Exception error) when (IsLayerInspectionError(error)) {
            errors.Add(error.Message);
        }

        if (external && mismatch)
            details.Add("The selected build applies only to app-owned layers.");
        else if (mismatch && errors.Count == 0)
            details.Add("Choose Apply / repair.");
        if (errors.Count != 0)
            details.Add("Vulkan verification failed. See Activity.");

        return new(builds.Count == LayerViews.Length && !mismatch && errors.Count == 0, string.Join(" ", details),
            consumers.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            errors.Count == 0 ? null : string.Join(Environment.NewLine, errors)) {
            Builds = builds,
            HasExternalLayers = external
        };

        string InspectView(RegisteredLayer[] existing, string view) {
            if (existing.Length == 0)
                return "layer missing. Choose Apply / repair";
            RegisteredLayer[] enabled = existing.Where(IsEnabled).ToArray();
            if (enabled.Length == 0)
                return "layer disabled or explicit. Use its installer to enable it";

            int owned = enabled.Count(layer => OwnsRegistration(state, layer.Registration));
            external |= owned < enabled.Length;
            string ownership = owned == 0 ? "external" : owned == enabled.Length ? "owned" : "owned and external";
            string directory = OwnedLayerDirectory(state);
            if (owned != 0 && CheckOwnedLayerFiles(state, directory, view) is { } reason) {
                errors.Add(reason + " in " + directory);
                ownership += ", files changed";
            }

            if (EffectiveBuild(enabled) is not { } build)
                return $"has conflicting enabled builds ({ownership})";
            builds[enabled[0].Manifest.Architecture] = build;
            mismatch |= build != state.VulkanBuild;
            return $"{DisplayNames.For(build)} ({ownership})";
        }
    }

    private static bool IsLayerInspectionError(Exception error) => LocalFiles.IsPathError(error)
        || error is InvalidDataException or JsonException or InvalidOperationException or KeyNotFoundException
            or System.ComponentModel.Win32Exception or BadImageFormatException;

    internal static string? NormalizeConsumerPath(string? path) {
        try {
            return path != null && Path.IsPathFullyQualified(path) ? LocalFiles.NormalizePath(path) : null;
        } catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) {
            return null;
        }
    }

    public Task SetVulkanBuildAsync(CentralStorage storage, RuntimeBuild build, CancellationToken cancellationToken) =>
        storage.ChangeSyncAsync(
            "Apply Vulkan build preference " + DisplayNames.For(build),
            (updatedState, transaction) => {
                updatedState.VulkanBuild = build;
                Enable(updatedState, transaction);
            },
            cancellationToken);

    public void Enable(
        ManagerState state,
        FileTransaction transaction,
        GameProfile? game = null,
        string? previousExecutable = null) =>
        EnsureLayers(state, transaction, requireBothViews: game == null, game, previousExecutable);

    internal void RefreshDeployedLayers(
        ManagerState state,
        FileTransaction transaction,
        CancellationToken cancellationToken) =>
        EnsureLayers(state, transaction, requireBothViews: false, null, null, state.RuntimeHashes, cancellationToken);

    private void EnsureLayers(
        ManagerState state,
        FileTransaction transaction,
        bool requireBothViews,
        GameProfile? game,
        string? previousExecutable,
        IReadOnlyDictionary<string, string>? deployedRuntimeHashes = null,
        CancellationToken cancellationToken = default) {
        state.VulkanLayerDirectory ??= OwnedLayerDirectory(state);
        string? binaries = null;
        var updated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void UpdateOnce(string manifest, string view) {
            if (!updated.Add(Path.GetFullPath(manifest)))
                return;

            binaries ??= deployedRuntimeHashes == null
                ? ValidateLayerRuntime(state) : state.Paths.Binaries(state.VulkanBuild);
            UpdateOwnedLayer(state, manifest, binaries, view, transaction, deployedRuntimeHashes, cancellationToken);
        }

        RestoreMissingOwnedLayers(state, UpdateOnce);
        List<RegisteredLayer> layers = RegisteredLayers();
        foreach (string view in LayerViews) {
            RegisteredLayer[] existing = LayersInView(layers, view);
            if (existing.Length > 0) {
                RegisteredLayer[] enabled = existing.Where(IsEnabled).ToArray();
                if (enabled.Length == 0 && (requireBothViews || game != null && view == ViewFor(game.Architecture)))
                    throw new InvalidOperationException(DisabledLayer);

                foreach (RegisteredLayer owned in enabled.Where(layer => OwnsRegistration(state, layer.Registration))) {
                    UpdateOnce(owned.Registration.Manifest, view);
                }

                continue;
            }

            string manifest = LayerManifestPath(state.VulkanLayerDirectory, view);
            var registration = new LayerRegistration("HKLM", view, manifest);

            UpdateOnce(manifest, view);

            if (!transaction.TrySetRegistry(registration, expected: null, value: 0))
                throw new IOException("The Vulkan registration changed during this operation: " + manifest);

            if (!OwnsRegistration(state, registration))
                state.OwnedVulkanRegistrations.Add(registration);

            layers.Add(new(registration, new LayerManifest(manifest, Path.ChangeExtension(manifest, ".dll"))));
        }

        state.VulkanManaged = true;
        UpdateGameBuilds(state, transaction, layers);
        WriteApps(state, transaction, layers, game, previousExecutable);
    }

    private void UpdateGameBuilds(ManagerState state, FileTransaction transaction, List<RegisteredLayer> layers) {
        foreach (string view in LayerViews) {
            RegisteredLayer[] enabled = LayersInView(layers, view).Where(IsEnabled).ToArray();
            if (enabled.Length == 0)
                continue;

            string label = view == "32" ? "x86" : "x64";
            if (EffectiveBuild(enabled) is not { } actual) {
                transaction.ReportWarning($"Conflicting {label} Vulkan builds. Check the layer registrations.");
                continue;
            }

            if (actual != state.VulkanBuild)
                transaction.ReportWarning($"The external {label} Vulkan layer still uses {DisplayNames.For(actual)}. " +
                    "The build preference applies only to app-owned layers.");
            foreach (GameProfile profile in VulkanGames(state).Where(profile => ViewFor(profile.Architecture) == view))
                profile.Build = actual;
        }
    }

    private void RestoreMissingOwnedLayers(ManagerState state, Action<string, string> updateLayer) {
        foreach (LayerRegistration owned in state.OwnedVulkanRegistrations) {
            if (!IsAppRegistration(state, owned))
                continue;

            string manifest = owned.Manifest;
            string library = Path.ChangeExtension(manifest, ".dll");
            if ((File.Exists(manifest) && File.Exists(library)) || registry.Read(owned) != 0)
                continue;

            if (!state.VulkanLayerFiles.ContainsKey(manifest) || !state.VulkanLayerFiles.ContainsKey(library))
                throw new IOException("Cannot verify ownership of the incomplete Vulkan layer: " + manifest);

            updateLayer(manifest, owned.View);
        }
    }

    private static string ValidateLayerRuntime(ManagerState state) {
        string binaries = state.Paths.Binaries(state.VulkanBuild);
        if (RuntimeService.PayloadFiles.Any(name => !LayerFileExists(Path.Combine(binaries, name)))) {
            throw new InvalidOperationException("The Vulkan runtime is not installed completely. " +
                "Open Runtime & storage > Update ReShade, then retry Apply / repair.");
        }

        RuntimeService.ValidatePayload(binaries, state.VulkanBuild);
        return binaries;
    }

    private static void UpdateOwnedLayer(
        ManagerState state,
        string manifest,
        string binaries,
        string view,
        FileTransaction transaction,
        IReadOnlyDictionary<string, string>? deployedRuntimeHashes,
        CancellationToken cancellationToken) {
        string directory = Path.GetDirectoryName(manifest)!;
        foreach (string extension in new[] { ".dll", ".json" }) {
            string name = "ReShade" + view + extension;
            string target = Path.Combine(directory, name);
            bool exists = LayerFileExists(target);
            string? hash = state.VulkanLayerFiles.GetValueOrDefault(target);
            if (exists && (hash == null || LocalFiles.Hash(target, cancellationToken) != hash))
                throw new IOException("Shared layer file was changed outside this app; preserving it: " + target);

            string source = Path.Combine(binaries, name);
            string sourceHash = deployedRuntimeHashes?[source] ?? LocalFiles.Hash(source, cancellationToken);
            if (state.RuntimeHashes.TryGetValue(source, out string? recorded)
                && !StringComparer.OrdinalIgnoreCase.Equals(sourceHash, recorded))
                throw new IOException("A central Vulkan runtime file has changed. Check it before applying: " + source);

            if ((!exists || hash != sourceHash)
                && transaction.CopyValidated(source, target, exists ? hash : null, cancellationToken, sourceHash) == null)
                throw new IOException("Shared layer file changed during the operation; preserving it: " + target);

            state.VulkanLayerFiles[target] = sourceHash;
        }
    }

    private static bool LayerFileExists(string path) => LocalFiles.RequireRegularFileIfPresent(path,
        "Shared layer path is not a regular file: " + path);

    private static bool SameRegistration(LayerRegistration first, LayerRegistration second) =>
        first.Hive == second.Hive && first.View == second.View && first.Kind == second.Kind
        && SameAbsolutePath(first.Manifest, second.Manifest);

    private static bool OwnsRegistration(ManagerState state, LayerRegistration registration) =>
        IsAppRegistration(state, registration)
        && state.OwnedVulkanRegistrations.Any(owned => SameRegistration(owned, registration));

    private static bool IsAppRegistration(ManagerState state, LayerRegistration registration) =>
        registration is { Hive: "HKLM", Kind: "Implicit", View: "32" or "64" }
        && SameAbsolutePath(registration.Manifest, LayerManifestPath(OwnedLayerDirectory(state), registration.View));

    private static string OwnedLayerDirectory(ManagerState state) => Path.Combine(state.Paths.Root, "Vulkan");

    private static string LayerManifestPath(string directory, string view) => Path.Combine(directory, $"ReShade{view}.json");

    public Task<VulkanRemovalResult> RemoveVulkanSupportAsync(
        CentralStorage storage,
        CancellationToken cancellationToken) =>
        storage.ChangeSyncAsync("Remove app-owned Vulkan layer registrations", RemoveOwnedRegistrations, cancellationToken);

    public VulkanRemovalResult RemoveOwnedRegistrations(ManagerState state, FileTransaction transaction) {
        if (VulkanGames(state).Any())
            throw new InvalidOperationException("Unregister the app's Vulkan games before removing its shared layer.");

        var result = new VulkanRemovalResult();
        string directory = OwnedLayerDirectory(state);
        string appsPath = AppListPath(directory);
        if (state.OwnedVulkanRegistrations.Count > 0 && LayerFileExists(appsPath)) {
            string[] consumers = ReadAppEntries(ConfigurationService.ReadConfiguration(appsPath));
            if (consumers.Length > 0) {
                throw new InvalidOperationException("Other games are still recorded as using this layer. " +
                    "Keep it installed. Application list: " + appsPath + "\n" + string.Join("\n", consumers));
            }
        }

        foreach (LayerRegistration owned in state.OwnedVulkanRegistrations.ToArray()) {
            int? value = null;
            string? reason;
            try {
                if (!IsAppRegistration(state, owned)) {
                    reason = "Ownership does not match an app-created registration";
                } else {
                    value = registry.Read(owned);
                    reason = value switch {
                        null => null,
                        0 => CheckOwnedLayerFiles(state, directory, owned.View),
                        _ => "Registry value was changed outside the app"
                    };
                }
            } catch (Exception error) when (LocalFiles.IsPathError(error)
                || error is InvalidDataException or System.ComponentModel.Win32Exception) {
                reason = "Cannot verify ownership: " + error.Message;
            }

            if (reason != null) {
                result.Preserved.Add(reason + ": " + owned.Manifest);
                continue;
            }

            if (value != null) {
                if (!transaction.TrySetRegistry(owned, expected: 0, value: null)) {
                    result.Preserved.Add("Registry value changed during removal: " + owned.Manifest);
                    continue;
                }
                result.RemovedCount++;
            }

            state.OwnedVulkanRegistrations.RemoveAll(item => SameRegistration(item, owned));
        }

        state.VulkanManaged = state.OwnedVulkanRegistrations.Count > 0;
        return result;
    }

    private static string? CheckOwnedLayerFiles(ManagerState state, string directory, string view) {
        string manifest = LayerManifestPath(directory, view);
        foreach (string path in new[] { manifest, Path.ChangeExtension(manifest, ".dll") }) {
            if (!state.VulkanLayerFiles.TryGetValue(path, out string? hash)
                || LayerFileExists(path) && LocalFiles.Hash(path) != hash)
                return $"Layer file {Path.GetFileName(path)} was changed or its ownership cannot be verified";
        }

        return null;
    }

    private static IEnumerable<GameProfile> VulkanGames(ManagerState state) =>
        state.Games.Where(game => game.Api == RenderApi.Vulkan);
}
