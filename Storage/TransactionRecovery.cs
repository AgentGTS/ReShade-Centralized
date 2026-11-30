using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using static ReShadeCentralized.LocalFiles;
using static ReShadeCentralized.TransactionJournal;

namespace ReShadeCentralized;

public static partial class TransactionRecovery {
    private const long MaximumJournalBytes = 256L * 1024 * 1024;

    [GeneratedRegex(@"\A[0-9]{6,10}\.bak\z")]
    private static partial Regex BackupName();

    [GeneratedRegex(@"\A[0-9]{8}-[0-9]{6}-[0-9]{7}-[0-9A-Fa-f]{8}\z")]
    private static partial Regex RecoveryFolderName();

    [GeneratedRegex(@"\Atransaction\.json(?:\.[0-9A-Fa-f]{32})?\.tmp\z")]
    private static partial Regex InitializationTemporaryName();

    public static TransactionJournal ReadJournal(string directory) {
        CheckDirectory(directory);
        using var document = JsonDocument.Parse(ReadRecoveryText(Path.Combine(directory, JournalFileName)));
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("Status", out JsonElement status)
            || status.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("The recovery journal has no valid status.");

        TransactionJournal journal = root.Deserialize<TransactionJournal>(ManagerState.Json)!;
        if (journal.Status is not (Pending or Committed or Restored)
            || journal.Files == null || journal.Mutations == null || journal.Registry == null
            || journal.RegistryMutations == null)
            throw new InvalidDataException("The recovery journal has an invalid status or contents.");

        string events = Path.Combine(directory, EventFileName);
        if (journal.Status == Pending && (Exists(events) || Directory.Exists(events)))
            ReadEvents(events, journal);

        ValidateJournal(journal);
        return journal;
    }

    private static void ReadEvents(string path, TransactionJournal journal) {
        string text = ReadRecoveryText(path);
        int end = text.LastIndexOf('\n');
        if (end < 0)
            return;

        ReadOnlySpan<char> completeLines = text.AsSpan(0, end);
        foreach (Range range in completeLines.Split('\n')) {
            ReadOnlySpan<char> line = completeLines[range];
            if (line.IsEmpty)
                continue;

            journal.Add(JsonSerializer.Deserialize<JournalEvent>(line, ManagerState.Json));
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
            if (item == null || ValidatedFullPath(item.Path) is not { } path || !paths.Add(path))
                throw new InvalidDataException("A recovery file path is invalid or duplicated.");

            if (item.Backup != null && (!BackupName().IsMatch(item.Backup) || !backups.Add(item.Backup) || !IsHash(item.Hash))
                || item.Backup == null && item.Hash != null
                || item.LinkTarget != null && (item.Backup != null || item.Hash != null)
                || item.ExpectedModifiedHash != null && (item.Backup == null || !IsHash(item.ExpectedModifiedHash)))
                throw new InvalidDataException("A recovery file record is invalid: " + item.Path);
        }

        foreach (FileMutation mutation in journal.Mutations) {
            if (mutation == null || ValidatedFullPath(mutation.Path) is not { } path || !paths.Contains(path)
                || mutation.Kind switch {
                    FileMutationKind.Missing => mutation.Value != null,
                    FileMutationKind.Contents => !IsHash(mutation.Value),
                    FileMutationKind.SymbolicLink => ValidatedFullPath(mutation.Value) == null,
                    _ => true
                })
                throw new InvalidDataException("A recovery mutation record is invalid.");
        }

        var registrations = new HashSet<LayerRegistration>();
        foreach (RegistrySnapshot item in journal.Registry) {
            if (item == null || !IsValidRegistration(item.Registration) || !registrations.Add(item.Registration))
                throw new InvalidDataException("A recovery registry record is invalid or duplicated.");
        }

        if (journal.RegistryMutations.Any(item => item == null || !registrations.Contains(item.Registration)))
            throw new InvalidDataException("A recovery registry mutation record is invalid.");
    }

    private static string? ValidatedFullPath(string? path) {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
            || path.StartsWith(@"\\?\", StringComparison.Ordinal)
            || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return null;

        try {
            string root = Path.GetPathRoot(path)!;
            string contained = Contained(root, path[root.Length..]);
            return Same(contained, path) ? Path.GetFullPath(path) : null;
        } catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) {
            return null;
        }
    }

    private static bool IsValidRegistration(LayerRegistration? registration) => registration != null
        && registration.Hive is "HKCU" or "HKLM"
        && registration.View is "32" or "64"
        && registration.Kind is "Implicit" or "Explicit"
        && !string.IsNullOrWhiteSpace(registration.Manifest);

    public static void Rollback(string directory, ILayerRegistry? registry) =>
        Rollback(directory, registry, ReadJournal(directory));

    private static void Rollback(string directory, ILayerRegistry? registry, TransactionJournal journal) {
        if (journal.Status == Restored)
            return;
        if (journal.Status != Pending)
            throw new InvalidDataException("Only a pending transaction can be rolled back.");

        string journalPath = Path.Combine(directory, JournalFileName);
        CheckLegacyTemporaryJournal(journalPath);

        foreach (FileSnapshot item in journal.Files.Where(snapshot => snapshot.Backup != null)) {
            string backup = Contained(directory, item.Backup!);
            CheckRecoveryFile(backup);
            if (Hash(backup) != item.Hash)
                throw new InvalidDataException("Recovery data hash mismatch: " + item.Path);
        }

        if (journal.Registry.Count > 0 && registry == null)
            throw new InvalidOperationException("Registry access is required to recover this operation.");

        foreach (RegistrySnapshot item in journal.Registry)
            EnsureRegistryCanRestore(item, journal, registry!);

        ILookup<string, FileMutation> mutations = journal.Mutations.ToLookup(
            mutation => NormalizePath(mutation.Path), StringComparer.OrdinalIgnoreCase);
        var restore = new List<(FileSnapshot Snapshot, IEnumerable<FileMutation> Claims)>();
        foreach (FileSnapshot item in journal.Files.AsEnumerable().Reverse()) {
            IEnumerable<FileMutation> claims = mutations[NormalizePath(item.Path)];
            if (InspectRestore(item, claims, directory) is not { } current)
                continue;

            if (current.Kind == FileMutationKind.Contents) {
                using var handle = new FileStream(item.Path, FileMode.Open, FileAccess.ReadWrite,
                    FileShare.ReadWrite | FileShare.Delete);
            }

            restore.Add((item, claims));
        }

        foreach ((FileSnapshot item, IEnumerable<FileMutation> claims) in restore)
            RestoreFile(item, claims, directory);

        foreach (RegistrySnapshot item in journal.Registry.AsEnumerable().Reverse()) {
            int? current = EnsureRegistryCanRestore(item, journal, registry!);
            if (current != item.PreviousValue)
                registry!.Write(item.Registration, item.PreviousValue);
        }

        journal.Status = Restored;
        CheckLegacyTemporaryJournal(journalPath);
        FileTransaction.WriteJournal(journalPath, journal);
    }

    private static void CheckLegacyTemporaryJournal(string journalPath) {
        string temp = journalPath + ".tmp";
        if (Exists(temp) || Directory.Exists(temp))
            CheckRecoveryFile(temp);
    }

    private static FileState? InspectRestore(FileSnapshot snapshot, IEnumerable<FileMutation> claims, string directory) {
        string path = snapshot.Path;
        CheckParents(path);
        if (ReadFileState(path) is { } current) {
            if (current == snapshot.Original)
                return null;

            current = current.ResolveLink(path);
            if (current.Kind == FileMutationKind.Missing
                || current.Kind == FileMutationKind.Contents && current.Value == snapshot.ExpectedModifiedHash
                || claims.Any(claim => claim.State.Matches(current)))
                return current;
        }

        throw new IOException("Cannot restore " + path +
            ": it changed outside the app or its expected state is unknown. It was preserved; " +
            "recovery data is retained in " + directory + ".");
    }

    private static FileState? ReadFileState(string path) {
        if (AttributesIfPresent(path) is not { } attributes)
            return new FileState(FileMutationKind.Missing, null);

        if ((attributes & FileAttributes.ReparsePoint) != 0)
            return Link(path) is { } link ? new FileState(FileMutationKind.SymbolicLink, link) : null;
        if ((attributes & FileAttributes.Directory) != 0)
            return null;

        return new FileState(FileMutationKind.Contents, Hash(path));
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

    private static void RestoreFile(FileSnapshot snapshot, IEnumerable<FileMutation> claims, string directory) {
        if (snapshot.Backup == null || snapshot.ExpectedModifiedHash != null) {
            Restore();
            return;
        }

        string backup = Contained(directory, snapshot.Backup);
        CheckRecoveryFile(backup);
        CheckParents(snapshot.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(snapshot.Path)!);
        using var temp = new FileTransaction.TemporaryFile(snapshot.Path);
        FileTransaction.CopyAndFlush(backup, temp.Path);
        if (Hash(temp.Path) != snapshot.Hash)
            throw new InvalidDataException("Recovery data changed while it was being restored: " + snapshot.Path);
        Restore(temp.Path);

        void Restore(string? stagedBackup = null) {
            if (InspectRestore(snapshot, claims, directory) is not { } current)
                return;

            if (snapshot.ExpectedModifiedHash != null) {
                FileTransaction.RestoreValidatedRewrite(snapshot, Contained(directory, snapshot.Backup!));
                return;
            }

            if (current.Kind != FileMutationKind.Missing)
                FileTransaction.DeleteClaimedFile(snapshot.Path, current);

            if (stagedBackup != null)
                MoveWithRetry(stagedBackup, snapshot.Path, overwrite: false);
            if (snapshot.LinkTarget != null) {
                Directory.CreateDirectory(Path.GetDirectoryName(snapshot.Path)!);
                File.CreateSymbolicLink(snapshot.Path, snapshot.LinkTarget);
            }
        }
    }

    internal static void Cleanup(string directory, Action<string>? reportWarning) {
        try {
            CheckDirectory(directory);
            string journalPath = Path.Combine(directory, JournalFileName);
            string[] files = Directory.GetFileSystemEntries(directory);
            if (files.Length == 0) {
                Directory.Delete(directory);
                return;
            }

            TransactionJournal journal = ReadJournal(directory);
            if (journal.Status is not (Committed or Restored))
                throw new IOException("An unfinished recovery folder cannot be removed.");

            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
                JournalFileName, LegacyTemporaryJournalName, EventFileName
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

            if (!hashes.ContainsKey(journalPath))
                throw new IOException("The recovery journal disappeared before cleanup: " + journalPath);

            foreach (string file in files.Where(file => !Same(file, journalPath)).Append(journalPath))
                FileTransaction.DeleteClaimedFile(file, new FileState(FileMutationKind.Contents, hashes[file]));

            Directory.Delete(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            ReportWarning(reportWarning, "Could not remove temporary recovery data: " + directory + ". " + error.Message);
        }
    }

    public static void RecoverPending(
        string recovery,
        ILayerRegistry registry,
        Action<string>? reportWarning = null) {
        if (!Directory.Exists(recovery))
            return;

        CheckDirectory(recovery);
        foreach (string directory in Directory.GetDirectories(recovery).OrderDescending()) {
            CheckDirectory(directory);
            if (!RecoveryFolderName().IsMatch(Path.GetFileName(directory))) {
                ReportWarning(reportWarning, "Unrecognized recovery folder was preserved: " + directory);
                continue;
            }

            string journalPath = Path.Combine(directory, JournalFileName);
            if (!Exists(journalPath) && !Directory.Exists(journalPath)) {
                string[] entries = Directory.GetFileSystemEntries(directory);
                if (entries.Length == 0) {
                    Cleanup(directory, reportWarning);
                    continue;
                }

                if (entries.All(file => InitializationTemporaryName().IsMatch(Path.GetFileName(file)))) {
                    foreach (string file in entries)
                        CheckRecoveryFile(file);
                    ReportWarning(reportWarning, "An incomplete recovery initialization was preserved: " + directory);
                    continue;
                }
            }

            TransactionJournal journal = ReadJournal(directory);
            if (journal.Status == Pending)
                Rollback(directory, registry, journal);

            Cleanup(directory, reportWarning);
        }
    }

    private static void ReportWarning(Action<string>? reportWarning, string message) {
        Trace.TraceWarning(message);
        try {
            reportWarning?.Invoke(message);
        } catch (Exception error) {
            Trace.TraceWarning("Could not report recovery warning: {0}", error.Message);
        }
    }

}

public sealed class FileSnapshot {
    public string Path { get; set; } = "";
    public string? Backup { get; set; }

    public string? Hash { get; set; }

    public string? LinkTarget { get; set; }

    public bool RestoreOnlyIfMissing { get; set; }

    public string? ExpectedModifiedHash { get; set; }

    internal FileState Original => LinkTarget != null
        ? new FileState(FileMutationKind.SymbolicLink, LinkTarget)
        : Backup != null ? new FileState(FileMutationKind.Contents, Hash) : new FileState(FileMutationKind.Missing, null);

    internal FileState? Current { get; set; }
}

public sealed class TransactionJournal {
    internal const string JournalFileName = "transaction.json";
    internal const string EventFileName = "events.jsonl";
    internal const string LegacyTemporaryJournalName = JournalFileName + ".tmp";
    internal const string Pending = "pending";
    internal const string Committed = "committed";
    internal const string Restored = "restored";

    public string Description { get; set; } = "";
    public string Status { get; set; } = Pending;
    public List<FileSnapshot> Files { get; set; } = [];
    public List<FileMutation> Mutations { get; set; } = [];
    public List<RegistrySnapshot> Registry { get; set; } = [];
    public List<RegistryMutation> RegistryMutations { get; set; } = [];

    internal void Add(JournalEvent? entry) {
        switch (entry?.File, entry?.Registry, entry?.Mutation, entry?.RegistryMutation) {
            case ({ } file, null, null, null):
                Files.Add(file);
                break;
            case (null, { } registry, null, null):
                Registry.Add(registry);
                break;
            case (null, null, { } mutation, null):
                Mutations.Add(mutation);
                break;
            case (null, null, null, { } registryMutation):
                RegistryMutations.Add(registryMutation);
                break;
            default:
                throw new InvalidDataException("A transaction event must describe one change.");
        }
    }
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

    internal FileState State => new(Kind, Value);
}

internal readonly record struct FileState(FileMutationKind Kind, string? Value) {
    internal FileState ResolveLink(string path) => Kind == FileMutationKind.SymbolicLink
        ? this with { Value = Path.GetFullPath(Value!, Path.GetDirectoryName(path)!) } : this;

    internal bool Matches(FileState other) => Kind == other.Kind &&
        (Kind == FileMutationKind.SymbolicLink ? Same(Value!, other.Value!) : Value == other.Value);
}

public sealed record RegistryMutation(LayerRegistration Registration, int? Value);

public sealed class JournalEvent {
    public FileSnapshot? File { get; set; }

    public RegistrySnapshot? Registry { get; set; }

    public FileMutation? Mutation { get; set; }

    public RegistryMutation? RegistryMutation { get; set; }
}
