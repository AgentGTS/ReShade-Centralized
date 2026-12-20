using System.Text.Json;

namespace ReShadeCentralized;

public sealed class StateStore(string applicationDirectory) {
    public const int CurrentSchemaVersion = 4;

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ReShade Centralized");

    private readonly string appDirectory = Path.GetFullPath(applicationDirectory);
    private string? selectedDirectory;
    private string? loadedStateHash;

    public string DirectoryPath => selectedDirectory ??
        throw new InvalidOperationException("Choose a central storage folder first.");

    private string PointerPath => Path.Combine(appDirectory, "CentralStorage.txt");

    public string StatePath => Path.Combine(DirectoryPath, "ReShadeCentralized.json");
    public string Recovery => Path.Combine(DirectoryPath, "Recovery-v2");
    public string Staging => Path.Combine(DirectoryPath, "Staging");

    internal string? ReadSelection() {
        if (!RegularFileExists(PointerPath))
            return null;

        using FileStream stream = File.OpenRead(PointerPath);
        byte[] contents = LocalFiles.ReadLimitedBytes(stream, 64 * 1024,
            "The central storage pointer is too large: " + PointerPath);
        return ConfigurationService.ReadConfigurationText(contents).Trim();
    }

    internal void SelectDirectory(string directory) {
        selectedDirectory = ValidateDirectory(directory);
        loadedStateHash = null;
    }

    internal void ResetLoadedState() => loadedStateHash = null;

    private string ValidateDirectory(string directory) {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new InvalidDataException("Select an absolute central storage folder path.");

        if (directory.StartsWith(@"\\?\", StringComparison.Ordinal)
            || directory.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidDataException("Device paths cannot be used for central storage.");
        string path = LocalFiles.ContainedAbsolutePath(directory);

        if (LocalFiles.Same(path, appDirectory) || LocalFiles.IsBelow(path, appDirectory)) {
            throw new InvalidDataException("Choose central storage outside the app folder so deleting the app " +
                "keeps game settings and ReShade files.");
        }

        LocalFiles.CheckParents(Path.Combine(path, "ReShadeCentralized.json"));
        return path;
    }

    internal void RememberSelection() {
        string pointer = PointerPath;
        RegularFileExists(pointer);
        LocalFiles.CreateDirectory(appDirectory);
        string temporary = pointer + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream)) {
                writer.Write(DirectoryPath);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            RegularFileExists(pointer);
            LocalFiles.AtomicMove(temporary, pointer);
        } finally {
            LocalFiles.CheckParents(temporary);
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private byte[] ReadSettings() {
        using FileStream stream = File.OpenRead(StatePath);
        return LocalFiles.ReadLimitedBytes(stream, 64 * 1024 * 1024,
            "Central storage settings exceed the 64 MB safety limit.");
    }

    internal void CheckRecoveryLocation() {
        if (!Directory.Exists(Recovery) || !RegularFileExists(StatePath))
            return;

        LocalFiles.CheckDirectory(Recovery);
        if (!Directory.EnumerateDirectories(Recovery).Any())
            return;

        string root;
        try {
            root = StateMigration.ReadRoot(ConfigurationService.ReadConfigurationText(ReadSettings()));
        } catch (Exception error) when (error is JsonException or InvalidDataException) {
            // An interrupted save can leave unreadable settings. Recovery still validates its own location.
            return;
        }

        StateMigration.ValidateRoot(root, DirectoryPath);
    }

    internal ManagerState? Load(out IReadOnlyList<string> repairs, out byte[] originalContents) {
        try {
            if (!RegularFileExists(StatePath)) {
                repairs = [];
                originalContents = [];
                loadedStateHash = null;
                return null;
            }

            originalContents = ReadSettings();
            ManagerState state = StateMigration.Read(
                ConfigurationService.ReadConfigurationText(originalContents), DirectoryPath, out repairs);

            if (state.VulkanLayerDirectory != null
                && !LocalFiles.Same(state.VulkanLayerDirectory, Path.Combine(DirectoryPath, "Vulkan"))) {
                throw new InvalidDataException("This app requires a fresh setup for Vulkan files stored outside " +
                    "central storage. Unregister games with the previous build before setting up again.");
            }

            loadedStateHash = LocalFiles.HashBytes(originalContents);
            return state;
        } catch (Exception error) when (error is InvalidDataException or JsonException) {
            throw new InvalidDataException(error.Message + "\n\nExisting files were kept at:\n" + DirectoryPath +
                "\nBack up this folder, including Recovery-v2, before repairing its settings. " +
                "Restore a valid ReShadeCentralized.json from your backup or choose a new empty folder " +
                "for a fresh setup. Keep the existing storage while registered games still use it.", error);
        }
    }

    internal string Save(ManagerState state, FileTransaction transaction) {
        RegularFileExists(StatePath);
        byte[] contents = JsonSerializer.SerializeToUtf8Bytes(state, ManagerState.Json);
        return transaction.WriteBytesIfUnchanged(StatePath, loadedStateHash, contents) ??
            throw new IOException("Central storage settings changed outside the app. They were preserved. " +
                "Back up the settings and restart the app before retrying: " + StatePath);
    }

    internal void AcceptSavedState(string hash) => loadedStateHash = hash;

    private static bool RegularFileExists(string path) => LocalFiles.RequireRegularFileIfPresent(path,
        "A storage settings or pointer file must be a regular file: " + path);
}
