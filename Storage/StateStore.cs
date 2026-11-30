using System.Text.Json;

namespace ReShadeCentralized;

public sealed class StateStore {
    public const int CurrentSchemaVersion = 4;

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ReShade Centralized");

    private string? ApplicationDirectory { get; init; }
    private string? selectedDirectory;
    private string? loadedStateHash;

    public StateStore(string directory) => SelectDirectory(directory);

    private StateStore() { }

    public static StateStore ForApplication(string directory) =>
        new() { ApplicationDirectory = Path.GetFullPath(directory) };

    public bool IsSelected => selectedDirectory != null;

    public string DirectoryPath => selectedDirectory ??
        throw new InvalidOperationException("Choose a central storage folder first.");

    public string? PointerPath => ApplicationDirectory == null ? null :
        Path.Combine(ApplicationDirectory, "CentralStorage.txt");

    public string StatePath => Path.Combine(DirectoryPath, "ReShadeCentralized.json");
    public string Recovery => Path.Combine(DirectoryPath, "Recovery-v2");
    public string Staging => Path.Combine(DirectoryPath, "Staging");

    internal bool ReadSelection() {
        if (PointerPath is not { } pointer)
            return IsSelected;

        SelectDirectory(null);
        if (!RegularFileExists(pointer))
            return false;

        using FileStream stream = File.OpenRead(pointer);
        byte[] contents = LocalFiles.ReadLimitedBytes(stream, 64 * 1024,
            "The central storage pointer is too large: " + pointer);
        SelectDirectory(ConfigurationService.ReadConfigurationText(contents).Trim());

        if (!Directory.Exists(DirectoryPath))
            throw new IOException("Saved central storage is unavailable: " +
                DirectoryPath + ". Reconnect its drive or choose a folder in Setup.");
        return true;
    }

    internal void SelectDirectory(string? directory) {
        selectedDirectory = directory == null ? null : ValidateDirectory(directory);
        loadedStateHash = null;
    }

    private string ValidateDirectory(string directory) {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new InvalidDataException("Select an absolute central storage folder path.");

        if (directory.StartsWith(@"\\?\", StringComparison.Ordinal)
            || directory.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidDataException("Device paths cannot be used for central storage.");
        string filesystemRoot = Path.GetPathRoot(directory)!;
        string path = LocalFiles.Contained(filesystemRoot, directory[filesystemRoot.Length..]);
        if (LocalFiles.Same(path, filesystemRoot))
            throw new InvalidDataException("Choose a central storage folder below the drive or share root.");

        if (ApplicationDirectory is { } app && (LocalFiles.Same(path, app) || LocalFiles.IsBelow(path, app))) {
            throw new InvalidDataException("Choose central storage outside the app folder so deleting the app " +
                "keeps game settings and ReShade files.");
        }

        LocalFiles.CheckParents(Path.Combine(path, "ReShadeCentralized.json"));
        return path;
    }

    internal void RememberSelection() {
        if (PointerPath is not { } pointer)
            return;

        RegularFileExists(pointer);
        Directory.CreateDirectory(ApplicationDirectory!);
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

    public ManagerState? Load() => Load(out _, out _);

    internal ManagerState? Load(out IReadOnlyList<string> repairs, out byte[] originalContents) {
        try {
            if (!IsSelected || !RegularFileExists(StatePath)) {
                repairs = [];
                originalContents = [];
                loadedStateHash = null;
                return null;
            }

            using FileStream stream = File.OpenRead(StatePath);
            originalContents = LocalFiles.ReadLimitedBytes(stream, 64 * 1024 * 1024,
                "Central storage settings exceed the 64 MB safety limit.");
            ManagerState state = StateMigration.Read(
                ConfigurationService.ReadConfigurationText(originalContents), DirectoryPath, out repairs);

            if (state.VulkanLayerDirectory != null
                && !LocalFiles.Same(state.VulkanLayerDirectory, Path.Combine(DirectoryPath, "Vulkan"))) {
                throw new InvalidDataException("This beta requires a fresh setup for Vulkan files stored outside " +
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

    public string Save(
        ManagerState state,
        FileTransaction transaction) {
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
