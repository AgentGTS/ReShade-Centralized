using System.Text.Json;

namespace ReShadeCentralized;

public sealed class StateStore {
    public const int CurrentSchemaVersion = 4;

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ReShade Centralized");

    private readonly string? applicationDirectory;
    private string? selectedDirectory;
    private string? loadedStateHash;

    public StateStore(string directory) : this(directory, applicationFolder: false) {
    }

    private StateStore(string directory, bool applicationFolder) {
        if (applicationFolder)
            applicationDirectory = Path.GetFullPath(directory);
        else
            SelectDirectory(directory);
    }

    public static StateStore ForApplication(string directory) => new(directory, applicationFolder: true);

    public bool IsSelected => selectedDirectory != null;

    public string DirectoryPath => selectedDirectory ??
        throw new InvalidOperationException("Choose a central storage folder first.");

    public string? PointerPath => applicationDirectory == null ? null :
        Path.Combine(applicationDirectory, "CentralStorage.txt");

    public string StatePath => Path.Combine(DirectoryPath, "ReShadeCentralized.json");
    public string Recovery => Path.Combine(DirectoryPath, "Recovery-v2");
    public string Staging => Path.Combine(DirectoryPath, "Staging");

    internal void ReadSelection() {
        if (PointerPath is not { } pointer)
            return;

        SelectDirectory(null);
        if (!RegularFileExists(pointer))
            return;

        using var stream = new FileStream(pointer, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] contents = ReadLimitedFile(stream, 64 * 1024, "The central storage pointer is too large: " + pointer);
        SelectDirectory(ConfigurationService.ReadConfigurationText(contents).Trim());

        if (!Directory.Exists(DirectoryPath)) {
            throw new IOException("Saved central storage is unavailable: " +
                DirectoryPath + ". Reconnect its drive or choose a folder in Setup.");
        }
    }

    internal void SelectDirectory(string? directory) {
        if (directory == null) {
            selectedDirectory = null;
            loadedStateHash = null;
            return;
        }

        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new InvalidDataException("Select an absolute central storage folder path.");

        if (directory.StartsWith(@"\\?\", StringComparison.Ordinal)
            || directory.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidDataException("Device paths cannot be used for central storage.");
        string filesystemRoot = Path.GetPathRoot(directory)!;
        string path = LocalFiles.Contained(filesystemRoot, directory[filesystemRoot.Length..]);
        if (LocalFiles.Same(path, filesystemRoot))
            throw new InvalidDataException("Choose a central storage folder below the drive or share root.");

        if (applicationDirectory != null
            && (LocalFiles.Same(path, applicationDirectory)
                || path.StartsWith(
                    applicationDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))) {
            throw new InvalidDataException("Choose central storage outside the app folder so deleting the app " +
                "keeps game settings and ReShade files.");
        }

        LocalFiles.CheckParents(Path.Combine(path, "ReShadeCentralized.json"));
        selectedDirectory = path;
        loadedStateHash = null;
    }

    internal void RememberSelection() {
        if (PointerPath is not { } pointer)
            return;

        RegularFileExists(pointer);
        Directory.CreateDirectory(applicationDirectory!);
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
            return LoadState(out repairs, out originalContents);
        } catch (Exception error) when (error is InvalidDataException or JsonException) {
            throw new InvalidDataException(error.Message + "\n\nExisting files were kept at:\n" + DirectoryPath +
                "\nBack up this folder, including Recovery-v2, before repairing its settings. " +
                "Restore a valid ReShadeCentralized.json from your backup or choose a new empty folder " +
                "for a fresh setup. Keep the existing storage while registered games still use it.", error);
        }
    }

    private ManagerState? LoadState(out IReadOnlyList<string> repairs, out byte[] originalContents) {
        if (!IsSelected || !RegularFileExists(StatePath)) {
            repairs = [];
            originalContents = [];
            loadedStateHash = null;
            return null;
        }

        using var stream = new FileStream(StatePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        originalContents = ReadLimitedFile(stream, 64 * 1024 * 1024,
            "Central storage settings exceed the 64 MB safety limit.");
        ManagerState state = StateMigration.Read(
            ConfigurationService.ReadConfigurationText(originalContents), DirectoryPath, out repairs);

        if (state.VulkanLayerDirectory != null
            && !LocalFiles.Same(state.VulkanLayerDirectory, Path.Combine(DirectoryPath, "Vulkan"))) {
            throw new InvalidDataException("This beta requires a fresh setup for Vulkan files stored outside " +
                "central storage. Unregister games with the previous build before setting up again.");
        }

        loadedStateHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(originalContents));
        return state;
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

    private static byte[] ReadLimitedFile(FileStream stream, int maximumBytes, string sizeError) {
        if (stream.Length > maximumBytes)
            throw new InvalidDataException(sizeError);

        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static bool RegularFileExists(string path) {
        LocalFiles.CheckParents(path);
        try {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("A storage settings or pointer file must be a regular file: " + path);
            return true;
        } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            return false;
        }
    }
}
