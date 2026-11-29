using System.Diagnostics;
using System.Text.Json;
using static ReShadeCentralized.LocalFiles;

namespace ReShadeCentralized;

public static class TransactionRecovery {
    private const long MaximumJournalBytes = 256L * 1024 * 1024;

    public static TransactionJournal ReadJournal(string directory) {
        CheckParents(Path.Combine(directory, "check"));
        using var document = JsonDocument.Parse(ReadRecoveryText(Path.Combine(directory, "transaction.json")));
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("Status", out JsonElement status)
            || status.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("The recovery journal has no valid status.");

        TransactionJournal journal = root.Deserialize<TransactionJournal>(ManagerState.Json)!;
        if (journal.Status is not ("pending" or "committed" or "restored")
            || journal.Files == null || journal.Mutations == null || journal.Registry == null
            || journal.RegistryMutations == null)
            throw new InvalidDataException("The recovery journal has an invalid status or contents.");

        string events = Path.Combine(directory, "events.jsonl");
        if (journal.Status == "pending" && (Exists(events) || Directory.Exists(events)))
            ReadEvents(events, journal);

        ValidateJournal(journal);
        return journal;
    }

    private static void ReadEvents(string path, TransactionJournal journal) {
        string text = ReadRecoveryText(path);
        // The final line may have been interrupted before its newline was written.
        int end = text.LastIndexOf('\n');
        if (end < 0)
            return;

        ReadOnlySpan<char> completeLines = text.AsSpan(0, end);
        foreach (Range range in completeLines.Split('\n')) {
            ReadOnlySpan<char> line = completeLines[range];
            if (line.IsEmpty)
                continue;

            JournalEvent? entry = JsonSerializer.Deserialize<JournalEvent>(line, ManagerState.Json);
            switch (entry?.File, entry?.Registry, entry?.Mutation, entry?.RegistryMutation) {
                case ({ } file, null, null, null):
                    journal.Files.Add(file);
                    break;
                case (null, { } registry, null, null):
                    journal.Registry.Add(registry);
                    break;
                case (null, null, { } mutation, null):
                    journal.Mutations.Add(mutation);
                    break;
                case (null, null, null, { } registryMutation):
                    journal.RegistryMutations.Add(registryMutation);
                    break;
                default:
                    throw new InvalidDataException("A transaction event must describe one change.");
            }
        }
    }

    private static void CheckRecoveryFile(string path) {
        FileAttributes attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("A recovery file is a directory or reparse point: " + path);
    }

    private static string ReadRecoveryText(string path) {
        CheckRecoveryFile(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > MaximumJournalBytes)
            throw new InvalidDataException("A recovery journal exceeds the supported size: " + path);

        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }

    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static void ValidateJournal(TransactionJournal journal) {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var backups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (FileSnapshot item in journal.Files) {
            if (item == null || !IsSafeAbsolutePath(item.Path) || !paths.Add(Path.GetFullPath(item.Path)))
                throw new InvalidDataException("A recovery file path is invalid or duplicated.");

            if (item.Backup != null && (!IsBackupName(item.Backup) || !backups.Add(item.Backup) || !IsHash(item.Hash))
                || item.Backup == null && item.Hash != null
                || item.LinkTarget != null && (item.Backup != null || item.Hash != null)
                || item.ExpectedModifiedHash != null && (item.Backup == null || !IsHash(item.ExpectedModifiedHash)))
                throw new InvalidDataException("A recovery file record is invalid: " + item.Path);
        }

        foreach (FileMutation mutation in journal.Mutations) {
            if (mutation == null || !IsSafeAbsolutePath(mutation.Path) || !paths.Contains(Path.GetFullPath(mutation.Path))
                || mutation.Kind switch {
                    FileMutationKind.Missing => mutation.Value != null,
                    FileMutationKind.Contents => !IsHash(mutation.Value),
                    FileMutationKind.SymbolicLink => mutation.Value == null || !IsSafeAbsolutePath(mutation.Value),
                    _ => true
                })
                throw new InvalidDataException("A recovery mutation record is invalid.");
        }

        var registrations = new HashSet<LayerRegistration>();
        foreach (RegistrySnapshot item in journal.Registry) {
            if (item == null || !IsValidRegistration(item.Registration) || !registrations.Add(item.Registration))
                throw new InvalidDataException("A recovery registry record is invalid or duplicated.");
        }

        if (journal.RegistryMutations.Any(item => item == null || !IsValidRegistration(item.Registration)
            || !registrations.Contains(item.Registration)))
            throw new InvalidDataException("A recovery registry mutation record is invalid.");
    }

    private static bool IsSafeAbsolutePath(string path) {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
            || path.StartsWith(@"\\?\", StringComparison.Ordinal)
            || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return false;

        try {
            string root = Path.GetPathRoot(path)!;
            return Same(Contained(root, path[root.Length..]), path);
        } catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) {
            return false;
        }
    }

    private static bool IsBackupName(string name) => name.EndsWith(".bak", StringComparison.Ordinal)
        && name.Length is >= 10 and <= 14
        && name.AsSpan(0, name.Length - 4).IndexOfAnyExceptInRange('0', '9') < 0;

    private static bool IsValidRegistration(LayerRegistration? registration) => registration != null
        && registration.Hive is "HKCU" or "HKLM"
        && registration.View is "32" or "64"
        && registration.Kind is "Implicit" or "Explicit"
        && !string.IsNullOrWhiteSpace(registration.Manifest);

    public static void Rollback(string directory, ILayerRegistry? registry) =>
        Rollback(directory, registry, ReadJournal(directory));

    private static void Rollback(string directory, ILayerRegistry? registry, TransactionJournal journal) {
        if (journal.Status == "restored")
            return;
        if (journal.Status != "pending")
            throw new InvalidDataException("Only a pending transaction can be rolled back.");

        string journalPath = Path.Combine(directory, "transaction.json");
        if (Exists(journalPath + ".tmp") || Directory.Exists(journalPath + ".tmp"))
            CheckRecoveryFile(journalPath + ".tmp");

        foreach (FileSnapshot item in journal.Files.Where(snapshot => snapshot.Backup != null)) {
            string backup = Contained(directory, item.Backup!);
            CheckRecoveryFile(backup);
            if (Hash(backup) != item.Hash)
                throw new InvalidDataException("Recovery data hash mismatch: " + item.Path);
        }

        if (journal.Registry.Count > 0 && registry == null)
            throw new InvalidOperationException("Registry access is required to recover this operation.");

        foreach (RegistrySnapshot item in journal.Registry) {
            EnsureRegistryCanRestore(item, journal, registry!);
        }

        ILookup<string, FileMutation> mutations = journal.Mutations.ToLookup(
            mutation => NormalizePath(mutation.Path), StringComparer.OrdinalIgnoreCase);
        var restore = new List<FileSnapshot>();
        foreach (FileSnapshot item in journal.Files.AsEnumerable().Reverse()) {
            RestoreState current = CheckRestoreState(item, mutations, directory);
            if (current.IsOriginal)
                continue;

            if (current.IsRegularFile) {
                using var handle = new FileStream(
                    item.Path,
                    FileMode.Open,
                    FileAccess.ReadWrite,
                    FileShare.ReadWrite | FileShare.Delete);
            }

            restore.Add(item);
        }

        foreach (FileSnapshot item in restore) {
            if (item.Backup != null && item.ExpectedModifiedHash == null) {
                RestoreBackup(item, mutations, directory);
                continue;
            }

            RestoreState current = CheckRestoreState(item, mutations, directory);
            if (current.IsOriginal)
                continue;

            if (item.ExpectedModifiedHash != null) {
                FileTransaction.RestoreValidatedRewrite(item, Contained(directory, item.Backup!));
                continue;
            }

            if (current.Mutation != null)
                FileTransaction.DeleteClaimedFile(item.Path, current.Mutation);
            if (item.LinkTarget != null) {
                Directory.CreateDirectory(Path.GetDirectoryName(item.Path)!);
                File.CreateSymbolicLink(item.Path, item.LinkTarget);
            }
        }

        foreach (RegistrySnapshot item in journal.Registry.AsEnumerable().Reverse()) {
            int? current = EnsureRegistryCanRestore(item, journal, registry!);
            if (current != item.PreviousValue)
                registry!.Write(item.Registration, item.PreviousValue);
        }

        journal.Status = "restored";
        if (Exists(journalPath + ".tmp") || Directory.Exists(journalPath + ".tmp"))
            CheckRecoveryFile(journalPath + ".tmp");
        FileTransaction.WriteJournal(journalPath, journal);
    }

    private readonly record struct RestoreState(bool IsOriginal, bool IsRegularFile, FileMutation? Mutation);

    private static RestoreState CheckRestoreState(
        FileSnapshot snapshot,
        ILookup<string, FileMutation> mutations,
        string directory) {
        string path = snapshot.Path;
        CheckParents(path);
        (FileMutationKind? kind, string? value) = ReadFileState(path);
        bool original = kind switch {
            FileMutationKind.Missing => snapshot.Backup == null && snapshot.LinkTarget == null,
            FileMutationKind.Contents => value == snapshot.Hash,
            FileMutationKind.SymbolicLink => value == snapshot.LinkTarget,
            _ => false
        };
        bool regularFile = kind == FileMutationKind.Contents;
        if (original || kind == FileMutationKind.Missing
            || (regularFile && value == snapshot.ExpectedModifiedHash))
            return new RestoreState(original, regularFile, null);

        string? link = kind == FileMutationKind.SymbolicLink
            ? Path.GetFullPath(value!, Path.GetDirectoryName(path)!)
            : null;
        FileMutation? mutation = mutations[NormalizePath(path)].LastOrDefault(item =>
            item.Kind == kind && (link == null ? item.Value == value : Same(item.Value!, link)));
        if (mutation != null)
            return new RestoreState(false, regularFile, mutation);

        throw new IOException("Cannot restore " + path +
            ": it changed outside the app or its expected state is unknown. It was preserved; " +
            "recovery data is retained in " + directory + ".");
    }

    private static (FileMutationKind? Kind, string? Value) ReadFileState(string path) {
        FileAttributes attributes;
        try {
            attributes = File.GetAttributes(path);
        } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            return (FileMutationKind.Missing, null);
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
            return Link(path) is { } link ? (FileMutationKind.SymbolicLink, link) : default;
        if ((attributes & FileAttributes.Directory) != 0)
            return default;

        return (FileMutationKind.Contents, Hash(path));
    }

    private static int? EnsureRegistryCanRestore(
        RegistrySnapshot snapshot, TransactionJournal journal, ILayerRegistry registry) {
        int? current = registry.Read(snapshot.Registration);
        if (current != snapshot.PreviousValue
            && !journal.RegistryMutations.Any(item => item.Registration == snapshot.Registration && item.Value == current))
        {
            throw new IOException("A Vulkan registry value changed outside the app; recovery data was retained: " +
                snapshot.Registration.Manifest);
        }
        return current;
    }

    private static void RestoreBackup(
        FileSnapshot snapshot, ILookup<string, FileMutation> mutations, string directory) {
        string backup = Contained(directory, snapshot.Backup!);
        CheckRecoveryFile(backup);
        CheckParents(snapshot.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(snapshot.Path)!);
        string temp = snapshot.Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            File.Copy(backup, temp, false);
            using (var file = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
                file.Flush(flushToDisk: true);
            }
            if (Hash(temp) != snapshot.Hash)
                throw new InvalidDataException("Recovery data changed while it was being restored: " + snapshot.Path);

            RestoreState current = CheckRestoreState(snapshot, mutations, directory);
            if (current.IsOriginal)
                return;
            if (current.Mutation != null)
                FileTransaction.DeleteClaimedFile(snapshot.Path, current.Mutation);
            MoveWithRetry(temp, snapshot.Path, overwrite: false);
        } finally {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    internal static void Cleanup(string directory, Action<string>? reportWarning) {
        try {
            CheckParents(Path.Combine(directory, "check"));
            string journalPath = Path.Combine(directory, "transaction.json");
            string[] files = Directory.GetFileSystemEntries(directory);
            if (files.Length == 0) {
                Directory.Delete(directory);
                return;
            }

            TransactionJournal journal = ReadJournal(directory);
            if (journal.Status is not ("committed" or "restored"))
                throw new IOException("An unfinished recovery folder cannot be removed.");

            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
                "transaction.json", "transaction.json.tmp", "events.jsonl"
            };
            foreach (FileSnapshot snapshot in journal.Files) {
                if (snapshot.Backup != null)
                    allowed.Add(snapshot.Backup);
            }

            var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in files) {
                if (!allowed.Contains(Path.GetFileName(file)))
                    throw new IOException("The recovery folder contains an unexpected file: " + file);
                CheckRecoveryFile(file);
                hashes[file] = Hash(file);
            }
            foreach (FileSnapshot snapshot in journal.Files.Where(item => item.Backup != null)) {
                string backup = Contained(directory, snapshot.Backup!);
                if (hashes.TryGetValue(backup, out string? actual) && actual != snapshot.Hash)
                    throw new InvalidDataException("Recovery data changed and was preserved: " + backup);
            }

            if (!hashes.TryGetValue(journalPath, out string? journalHash))
                throw new IOException("The recovery journal disappeared before cleanup: " + journalPath);

            foreach (string file in files.Where(file => !Same(file, journalPath))) {
                FileTransaction.DeleteClaimedFile(file,
                    new FileMutation { Path = file, Kind = FileMutationKind.Contents, Value = hashes[file] });
            }
            FileTransaction.DeleteClaimedFile(journalPath,
                new FileMutation { Path = journalPath, Kind = FileMutationKind.Contents, Value = journalHash });
            Directory.Delete(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            string message = "Could not remove temporary recovery data: " + directory + ". " + error.Message;
            ReportWarning(reportWarning, message);
        }
    }

    public static void RecoverPending(
        string recovery,
        ILayerRegistry registry,
        Action<string>? reportWarning = null) {
        if (!Directory.Exists(recovery))
            return;

        CheckParents(Path.Combine(recovery, "check"));
        foreach (string directory in Directory.GetDirectories(recovery).OrderDescending()) {
            CheckParents(Path.Combine(directory, "check"));
            if (!IsTransactionDirectory(directory)) {
                string message = "Unrecognized recovery folder was preserved: " + directory;
                ReportWarning(reportWarning, message);
                continue;
            }

            string journalPath = Path.Combine(directory, "transaction.json");
            if (!Exists(journalPath) && !Directory.Exists(journalPath)) {
                string[] entries = Directory.GetFileSystemEntries(directory);
                if (entries.Length == 0) {
                    Cleanup(directory, reportWarning);
                    continue;
                }

                if (entries.All(IsInitializationTemporary)) {
                    foreach (string file in entries) {
                        CheckRecoveryFile(file);
                    }
                    string message = "An incomplete recovery initialization was preserved: " + directory;
                    ReportWarning(reportWarning, message);
                    continue;
                }
            }

            TransactionJournal journal = ReadJournal(directory);
            if (journal.Status == "pending")
                Rollback(directory, registry, journal);

            Cleanup(directory, reportWarning);
        }
    }

    private static bool IsInitializationTemporary(string path) {
        string name = Path.GetFileName(path);
        const string prefix = "transaction.json.";
        const string suffix = ".tmp";
        if (name == "transaction.json.tmp")
            return true;

        return name.StartsWith(prefix, StringComparison.Ordinal)
            && name.EndsWith(suffix, StringComparison.Ordinal)
            && name.Length == prefix.Length + 32 + suffix.Length
            && name.AsSpan(prefix.Length, 32).ToString().All(Uri.IsHexDigit);
    }

    private static void ReportWarning(Action<string>? reportWarning, string message) {
        Trace.TraceWarning(message);
        try {
            reportWarning?.Invoke(message);
        } catch (Exception error) {
            Trace.TraceWarning("Could not report recovery warning: {0}", error.Message);
        }
    }

    private static bool IsTransactionDirectory(string directory) {
        string name = Path.GetFileName(directory);
        return name.Length == 32 && name[8] == '-' && name[15] == '-' && name[23] == '-'
            && name.AsSpan(0, 8).IndexOfAnyExceptInRange('0', '9') < 0
            && name.AsSpan(9, 6).IndexOfAnyExceptInRange('0', '9') < 0
            && name.AsSpan(16, 7).IndexOfAnyExceptInRange('0', '9') < 0
            && name.AsSpan(24, 8).ToString().All(Uri.IsHexDigit);
    }
}

public sealed class FileSnapshot {
    public string Path { get; set; } = "";
    public string? Backup { get; set; }

    public string? Hash { get; set; }

    public string? LinkTarget { get; set; }

    public bool RestoreOnlyIfMissing { get; set; }

    public string? ExpectedModifiedHash { get; set; }
}

public sealed class TransactionJournal {
    public string Description { get; set; } = "";
    public string Status { get; set; } = "pending";
    public List<FileSnapshot> Files { get; set; } = [];
    public List<FileMutation> Mutations { get; set; } = [];
    public List<RegistrySnapshot> Registry { get; set; } = [];
    public List<RegistryMutation> RegistryMutations { get; set; } = [];
}

public enum FileMutationKind {
    Missing,
    Contents,
    SymbolicLink
}

public sealed class FileMutation {
    public string Path { get; set; } = "";
    public FileMutationKind Kind { get; set; }
    public string? Value { get; set; }
}

public sealed record RegistryMutation(LayerRegistration Registration, int? Value);

public sealed class JournalEvent {
    public FileSnapshot? File { get; set; }

    public RegistrySnapshot? Registry { get; set; }

    public FileMutation? Mutation { get; set; }

    public RegistryMutation? RegistryMutation { get; set; }
}
