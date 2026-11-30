namespace ReShadeCentralized;

public sealed record VulkanAppEntry(string Path, string Executable);

public sealed partial class VulkanService {
    public void WriteApps(
        ManagerState state,
        FileTransaction transaction,
        bool enroll = true) {
        if (!enroll && state.OwnedVulkanApps.Count == 0)
            return;

        WriteApps(state, transaction, RegisteredLayers(), enroll ? new() : null);
    }

    private static string ViewFor(CpuArchitecture architecture) => architecture == CpuArchitecture.X86 ? "32" : "64";

    private void WriteApps(
        ManagerState state,
        FileTransaction transaction,
        IReadOnlyList<RegisteredLayer> layers,
        Dictionary<string, RegisteredLayer?>? enabledByView,
        GameProfile? selectedGame = null,
        string? previousExecutable = null) {
        var desired = new List<VulkanAppEntry>();
        var unavailableExecutables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (enabledByView != null) {
            var checkedViews = new HashSet<string>();
            foreach (GameProfile game in VulkanGames(state).Where(game => selectedGame == null || game.Id == selectedGame.Id)) {
                string view = ViewFor(game.Architecture);
                bool known = enabledByView.TryGetValue(view, out RegisteredLayer? layer);
                if (checkedViews.Add(view) && (!known || layer != null && !IsEnabled(layer))) {
                    RegisteredLayer? changed = layer;
                    layer = layers.FirstOrDefault(candidate => candidate != changed
                        && MatchesArchitecture(candidate, view) && IsEnabled(candidate));
                    enabledByView[view] = layer;
                }

                if (layer != null)
                    desired.Add(new(layer.Manifest.AppsPath, game.Executable));
                else if (selectedGame != null)
                    throw new InvalidOperationException("No enabled shared Vulkan layer is available for " + game.Name + ".");
                else
                    unavailableExecutables.Add(game.Executable);
            }
        } else {
            var managed = VulkanGames(state)
                .Select(game => LocalFiles.NormalizePath(game.Executable))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (managed.Count != 0) {
                desired.AddRange(state.OwnedVulkanApps.Where(entry =>
                    managed.Contains(LocalFiles.NormalizePath(entry.Executable))));
            }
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
                bool keep = desiredExecutables.Count != 0
                    && desiredExecutables.Contains(LocalFiles.NormalizePath(entry.Executable));
                if (keep)
                    nextOwned.Add(entry);
                else
                    list.Applications.RemoveAll(application => LocalFiles.Same(application, entry.Executable));
            }

            var enrolled = list.Applications.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (VulkanAppEntry entry in desiredHere) {
                if (enrolled.Add(entry.Executable)) {
                    list.Applications.Add(entry.Executable);
                    nextOwned.Add(entry);
                }
            }

            if (!list.Save(transaction))
                throw new IOException("Vulkan application list changed during the operation; preserving it: " + path);
        }

        state.OwnedVulkanApps = nextOwned.Distinct().ToList();
    }

    public void UnregisterGame(
        ManagerState state,
        GameProfile game,
        FileTransaction transaction,
        UnregisterResult result) {
        if (game.Api != RenderApi.Vulkan)
            return;

        VulkanAppEntry[] owned = state.OwnedVulkanApps
            .Where(entry => SameAbsolutePath(entry.Executable, game.Executable))
            .ToArray();
        if (owned.Length == 0)
            return;

        List<RegisteredLayer> layers;
        try {
            layers = RegisteredLayers();
        } catch (Exception error) when (IsLayerInspectionError(error)) {
            foreach (VulkanAppEntry entry in owned)
                result.PreservedFiles.Add(entry.Path);

            return;
        }

        var retryable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void PreserveForRetry(string path) {
            result.PreservedFiles.Add(path);
            retryable.Add(path);
        }

        foreach (string path in owned.Select(entry => entry.Path).Distinct(StringComparer.OrdinalIgnoreCase)) {
            if (!IsRegisteredAppList(layers, path)) {
                result.PreservedFiles.Add(path);
                continue;
            }

            EditableAppList list;
            try {
                list = new EditableAppList(path);
            } catch (Exception error) when (error is InvalidDataException || LocalFiles.IsPathError(error)) {
                PreserveForRetry(path);
                continue;
            }

            list.Applications.RemoveAll(application => SameAbsolutePath(application, game.Executable));
            if (!list.Save(transaction))
                PreserveForRetry(path);
        }

        state.OwnedVulkanApps.RemoveAll(entry =>
            SameAbsolutePath(entry.Executable, game.Executable) && !retryable.Contains(entry.Path));
    }

    private static string AppListPath(string directory) => Path.Combine(directory, "ReShadeApps.ini");

    private static bool IsRegisteredAppList(IEnumerable<RegisteredLayer> layers, string path) =>
        layers.Any(layer => SameAbsolutePath(path, layer.Manifest.AppsPath));

    private static bool SameAbsolutePath(string? first, string? second) {
        try {
            return first != null
                && second != null
                && Path.IsPathFullyQualified(first)
                && Path.IsPathFullyQualified(second)
                && LocalFiles.Same(first, second);
        } catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) {
            return false;
        }
    }

    private static string[] ReadAppEntries(string path) => File.Exists(path)
        ? ReadAppEntries(ConfigurationService.ReadConfiguration(path)) : [];

    private static string[] ReadAppEntries(IniDocument document) => IniDocument.Split(document.Get("", "Apps"));

    private sealed class EditableAppList {
        private readonly string path;
        private readonly string[] original;
        private readonly string? hash;
        private readonly IniDocument document;
        public List<string> Applications { get; }

        public EditableAppList(string path) {
            LocalFiles.CheckParents(path);
            if (LocalFiles.Link(path) != null || Directory.Exists(path))
                throw new IOException("Application list is not a regular file: " + path);

            this.path = path;
            bool exists = File.Exists(path);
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
