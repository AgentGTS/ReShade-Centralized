namespace ReShadeCentralized;

public sealed record VulkanAppEntry(string Path, string Executable);

public sealed partial class VulkanService {
    private static string ViewFor(CpuArchitecture architecture) => architecture == CpuArchitecture.X86 ? "32" : "64";

    private void WriteApps(
        ManagerState state,
        FileTransaction transaction,
        IReadOnlyList<RegisteredLayer> layers,
        GameProfile? selectedGame = null,
        string? previousExecutable = null) {
        var desired = new List<VulkanAppEntry>();
        var unavailableExecutables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var enabled = new Dictionary<string, RegisteredLayer?>();
        foreach (GameProfile game in VulkanGames(state)) {
            if (selectedGame != null && game.Id != selectedGame.Id)
                continue;

            string view = ViewFor(game.Architecture);
            if (!enabled.TryGetValue(view, out RegisteredLayer? layer)) {
                layer = layers.FirstOrDefault(item => MatchesArchitecture(item, view) && IsEnabled(item));
                enabled.Add(view, layer);
            }

            if (layer != null)
                desired.Add(new(layer.Manifest.AppsPath, game.Executable));
            else if (selectedGame != null)
                throw new InvalidOperationException($"No enabled shared Vulkan layer is available for {game.Name}.");
            else
                unavailableExecutables.Add(game.Executable);
        }

        VulkanAppEntry[] owned = state.OwnedVulkanApps.Where(entry =>
            !unavailableExecutables.Contains(entry.Executable) && (selectedGame == null
                || SameAbsolutePath(entry.Executable, selectedGame.Executable)
                || SameAbsolutePath(entry.Executable, previousExecutable))).Distinct().ToArray();
        var nextOwned = state.OwnedVulkanApps.Except(owned).ToList();
        IEnumerable<string> paths = owned.Concat(desired)
            .Select(entry => entry.Path)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (string path in paths) {
            if (!IsRegisteredAppList(layers, path))
                throw new IOException("Cannot verify the registered Vulkan application list; preserving it: " + path);

            var list = new EditableAppList(path);
            VulkanAppEntry[] desiredHere = desired.Where(entry => LocalFiles.Same(entry.Path, path)).ToArray();
            var desiredExecutables = desiredHere.Select(entry => LocalFiles.NormalizePath(entry.Executable))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (VulkanAppEntry entry in owned.Where(entry => LocalFiles.Same(entry.Path, path))) {
                if (desiredExecutables.Contains(LocalFiles.NormalizePath(entry.Executable)))
                    nextOwned.Add(entry);
                else
                    list.Applications.RemoveAll(application => SameAbsolutePath(application, entry.Executable));
            }

            var enrolled = list.Applications.Select(NormalizeConsumerPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (VulkanAppEntry entry in desiredHere) {
                if (enrolled.Add(LocalFiles.NormalizePath(entry.Executable))) {
                    list.Applications.Add(entry.Executable);
                    nextOwned.Add(entry);
                }
            }

            if (!list.Save(transaction))
                throw new IOException("Vulkan application list changed during the operation; preserving it: " + path);
        }

        state.OwnedVulkanApps = nextOwned.Distinct().ToList();
    }

    internal void UnregisterGame(
        ManagerState state, GameProfile game, FileTransaction transaction, UnregisterResult? result = null) {
        if (game.Api != RenderApi.Vulkan)
            return;

        string[] paths = state.OwnedVulkanApps.Where(entry => SameAbsolutePath(entry.Executable, game.Executable))
            .Select(entry => entry.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0)
            return;

        // API switches must succeed completely. Unregister can keep and report an inaccessible list.
        List<RegisteredLayer> layers;
        try {
            layers = RegisteredLayers();
        } catch (Exception error) when (result != null && IsLayerInspectionError(error)) {
            result.PreservedFiles.AddRange(paths);
            return;
        }

        foreach (string path in paths) {
            EditableAppList list;
            try {
                if (!IsRegisteredAppList(layers, path))
                    throw new IOException("Cannot verify the registered Vulkan application list: " + path);

                list = new EditableAppList(path);
            } catch (Exception error) when (result != null
                && (error is InvalidDataException || LocalFiles.IsPathError(error))) {
                result.PreservedFiles.Add(path);
                continue;
            }

            list.Applications.RemoveAll(application => SameAbsolutePath(application, game.Executable));
            if (!list.Save(transaction)) {
                if (result == null)
                    throw new IOException("The Vulkan application list changed during the operation: " + path);
                result.PreservedFiles.Add(path);
                continue;
            }

            state.OwnedVulkanApps.RemoveAll(entry => SameAbsolutePath(entry.Executable, game.Executable)
                && SameAbsolutePath(entry.Path, path));
        }
    }

    private static string AppListPath(string directory) => Path.Combine(directory, "ReShadeApps.ini");

    private static bool IsRegisteredAppList(IEnumerable<RegisteredLayer> layers, string path) =>
        layers.Any(layer => SameAbsolutePath(path, layer.Manifest.AppsPath));

    private static bool SameAbsolutePath(string? first, string? second) =>
        NormalizeConsumerPath(first) is { } path && path.Equals(NormalizeConsumerPath(second),
            StringComparison.OrdinalIgnoreCase);

    private static string[] ReadAppEntries(string path) => File.Exists(path)
        ? ReadAppEntries(ConfigurationService.ReadConfiguration(path)) : [];

    // An empty final field would become an escaped comma when the next game is appended.
    internal static string[] ReadAppEntries(IniDocument document) => IniDocument.Split(document.Get("", "Apps"))
        .Where(application => !string.IsNullOrWhiteSpace(application)).ToArray();

    private sealed class EditableAppList {
        private readonly string path;
        private readonly string[] original;
        private readonly string? hash;
        private readonly IniDocument document;
        public List<string> Applications { get; }

        public EditableAppList(string path) {
            this.path = path;
            bool exists = LayerFileExists(path);
            byte[] contents = exists ? ConfigurationService.ReadConfigurationBytes(path) : [];
            document = ConfigurationService.ParseConfiguration(contents);
            hash = exists ? LocalFiles.HashBytes(contents) : null;
            original = ReadAppEntries(document);
            Applications = [.. original];
        }

        public bool Save(FileTransaction transaction) {
            if (original.SequenceEqual(Applications))
                return true;

            document.Set("", "Apps", IniDocument.Join(Applications));
            string text = document.ToString();
            return hash == null ? transaction.WriteTextIfAbsent(path, text)
                : transaction.RewriteIfUnchanged(path, hash, text);
        }
    }
}
