using System.Text.Json;

namespace ReShadeCentralized;

public sealed record VulkanInspection(
    bool IsApplied,
    string Message,
    IReadOnlyList<string> Consumers,
    string? Error = null);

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
    }

    private sealed record RegisteredLayer(LayerRegistration Registration, LayerManifest Manifest);

    private List<RegisteredLayer> RegisteredLayers() {
        var layers = new List<RegisteredLayer>();
        var manifests = new Dictionary<string, LayerManifest?>(StringComparer.OrdinalIgnoreCase);
        foreach (LayerRegistration registration in registry.Enumerate()) {
            string path = registration.Manifest;
            if (!manifests.TryGetValue(path, out LayerManifest? manifest)) {
                manifest = ReadLayerManifest(path);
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

    public VulkanInspection Inspect(ManagerState? state) {
        const string missing = "No shared layer for one or both architectures. Choose Apply / repair.";
        if (state == null)
            return new(false, missing, []);

        var consumers = VulkanGames(state).Select(game => game.Executable).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try {
            List<RegisteredLayer> layers = RegisteredLayers();
            var nonVulkan = state.Games.Where(game => game.Api != RenderApi.Vulkan)
                .Select(game => LocalFiles.NormalizePath(game.Executable))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            IEnumerable<string> appLists = layers.Select(layer => layer.Manifest.AppsPath)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (string application in appLists.SelectMany(ReadAppEntries)) {
                if (string.IsNullOrWhiteSpace(application))
                    continue;

                if (nonVulkan.Count == 0 || NormalizeConsumerPath(application) is not { } path || !nonVulkan.Contains(path))
                    consumers.Add(application);
            }

            foreach (string view in LayerViews) {
                RegisteredLayer[] existing = LayersInView(layers, view);
                if (existing.Length == 0)
                    return Report(false, missing);

                if (!existing.Any(IsEnabled))
                    return Report(false, DisabledLayer);
            }

            bool external = layers.Any(layer => !OwnsRegistration(state, layer.Registration));
            return Report(true, external
                ? "Using existing shared layers. Their runtimes and registrations are retained."
                : "Shared layer available (x86 and x64).");
        } catch (Exception error) when (IsLayerInspectionError(error)) {
            return Report(false,
                "Cannot verify the existing Vulkan layer; see Activity. Its registration was retained.",
                error.Message);
        }

        VulkanInspection Report(bool applied, string message, string? error = null) =>
            new(applied, message, consumers.Order(StringComparer.OrdinalIgnoreCase).ToArray(), error);
    }

    private static bool IsLayerInspectionError(Exception error) => LocalFiles.IsPathError(error)
        || error is InvalidDataException or JsonException or InvalidOperationException or KeyNotFoundException
            or System.ComponentModel.Win32Exception or BadImageFormatException;

    internal static string? NormalizeConsumerPath(string path) {
        try {
            return Path.IsPathFullyQualified(path) ? LocalFiles.NormalizePath(path) : null;
        } catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) {
            return null;
        }
    }

    public Task SetVulkanBuildAsync(CentralStorage storage, RuntimeBuild build, CancellationToken cancellationToken) =>
        storage.ChangeSyncAsync(
            "Switch global Vulkan build to " + DisplayNames.For(build),
            (updatedState, transaction) => {
                updatedState.VulkanBuild = build;
                foreach (GameProfile game in VulkanGames(updatedState))
                    game.Build = build;

                Enable(updatedState, transaction);
            },
            cancellationToken);

    public void Enable(
        ManagerState state,
        FileTransaction transaction,
        GameProfile? game = null,
        string? previousExecutable = null) =>
        EnsureLayers(state, transaction, requireBothViews: game == null, game, previousExecutable);

    public void RefreshLayers(ManagerState state, FileTransaction transaction) =>
        EnsureLayers(state, transaction, requireBothViews: false, null, null);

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
        var enabledByView = new Dictionary<string, RegisteredLayer?>();

        foreach (string view in LayerViews) {
            RegisteredLayer[] existing = LayersInView(layers, view);
            if (existing.Length > 0) {
                RegisteredLayer[] enabled = existing.Where(IsEnabled).ToArray();
                RegisteredLayer? first = enabled.FirstOrDefault();
                enabledByView.Add(view, first);
                if (first == null
                    && (requireBothViews || game != null && view == ViewFor(game.Architecture)))
                    throw new InvalidOperationException(DisabledLayer);

                foreach (RegisteredLayer owned in enabled.Where(layer => OwnsRegistration(state, layer.Registration))) {
                    UpdateOnce(owned.Registration.Manifest, view);
                }

                continue;
            }

            string manifest = LayerManifestPath(state.VulkanLayerDirectory, view);
            var registration = new LayerRegistration("HKLM", view, manifest);

            UpdateOnce(manifest, view);

            if (registry.Read(registration) != null)
                throw new IOException("The Vulkan registration changed during this operation: " + manifest);

            transaction.SetRegistry(registration, 0);
            if (!OwnsRegistration(state, registration))
                state.OwnedVulkanRegistrations.Add(registration);

            var layer = new RegisteredLayer(registration, new LayerManifest(manifest, Path.ChangeExtension(manifest, ".dll")));
            layers.Add(layer);
            enabledByView.Add(view, layer);
        }

        state.VulkanManaged = true;
        WriteApps(state, transaction, layers, enabledByView, game, previousExecutable);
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
        if (RuntimeService.PayloadFiles.Any(name => !File.Exists(Path.Combine(binaries, name)))) {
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
            LocalFiles.CheckParents(target);
            bool exists = File.Exists(target);
            string? hash = state.VulkanLayerFiles.GetValueOrDefault(target);
            if (!AllowsLayerFile(target) || exists && (hash == null || LocalFiles.Hash(target, cancellationToken) != hash))
                throw new IOException("Shared layer file was changed outside this app; preserving it: " + target);

            string source = Path.Combine(binaries, name);
            string sourceHash = deployedRuntimeHashes?[source] ?? LocalFiles.Hash(source, cancellationToken);
            if ((!exists || hash != sourceHash)
                && transaction.CopyValidated(source, target, exists ? hash : null, cancellationToken, sourceHash) == null)
                throw new IOException("Shared layer file changed during the operation; preserving it: " + target);

            state.VulkanLayerFiles[target] = sourceHash;
        }
    }

    private static bool AllowsLayerFile(string path) => LocalFiles.Link(path) == null && !Directory.Exists(path);

    private static bool SameRegistration(LayerRegistration first, LayerRegistration second) =>
        string.Equals(first.Hive, second.Hive, StringComparison.OrdinalIgnoreCase)
        && first.View == second.View
        && string.Equals(first.Kind, second.Kind, StringComparison.OrdinalIgnoreCase)
        && SameAbsolutePath(first.Manifest, second.Manifest);

    private static bool OwnsRegistration(ManagerState state, LayerRegistration registration) =>
        IsAppRegistration(state, registration)
        && state.OwnedVulkanRegistrations.Any(owned => SameRegistration(owned, registration));

    private static bool IsAppRegistration(ManagerState state, LayerRegistration registration) =>
        string.Equals(registration.Hive, "HKLM", StringComparison.OrdinalIgnoreCase)
        && string.Equals(registration.Kind, "Implicit", StringComparison.OrdinalIgnoreCase)
        && registration.View is "32" or "64"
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
        if (state.OwnedVulkanRegistrations.Count > 0) {
            LocalFiles.CheckParents(appsPath);
            if (LocalFiles.Link(appsPath) != null) {
                throw new IOException("The shared layer's application list was replaced by a link; keeping the layer: " +
                    appsPath);
            }

            string[] consumers = ReadAppEntries(appsPath);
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
            } catch (Exception error) when (error is IOException
                or InvalidDataException
                or UnauthorizedAccessException
                or ArgumentException
                or System.Security.SecurityException
                or System.ComponentModel.Win32Exception) {
                reason = "Cannot verify ownership: " + error.Message;
            }

            if (reason != null) {
                result.Preserved.Add(reason + ": " + owned.Manifest);
                continue;
            }

            if (value != null) {
                transaction.SetRegistry(owned, null);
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
            LocalFiles.CheckParents(path);
            if (!state.VulkanLayerFiles.TryGetValue(path, out string? hash)
                || !AllowsLayerFile(path) || File.Exists(path) && LocalFiles.Hash(path) != hash)
                return "Layer files were changed or their ownership cannot be verified";
        }

        return null;
    }

    private static IEnumerable<GameProfile> VulkanGames(ManagerState state) =>
        state.Games.Where(game => game.Api == RenderApi.Vulkan);
}
