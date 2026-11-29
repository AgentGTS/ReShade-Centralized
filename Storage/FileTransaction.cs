using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using static ReShadeCentralized.LocalFiles;

namespace ReShadeCentralized;

public sealed class FileTransaction : IDisposable {
    private readonly string directory;
    private readonly ILayerRegistry? registry;
    private readonly Action<string>? reportWarning;
    private readonly TransactionJournal journal = new();
    private readonly Dictionary<string, FileSnapshot> snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileMutation> currentMutations = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions CompactJson = new(ManagerState.Json) {
        WriteIndented = false
    };

    internal bool IsComplete { get; private set; }

    public FileTransaction(
        string recovery,
        string description,
        ILayerRegistry? registry = null,
        Action<string>? reportWarning = null) {
        this.registry = registry;
        this.reportWarning = reportWarning;
        directory = Path.Combine(
            recovery,
            DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff") + "-" + Guid.NewGuid().ToString("N")[..8]);
        CheckParents(Path.Combine(directory, "check"));
        Directory.CreateDirectory(directory);
        journal.Description = description;
        Flush();
    }

    private FileSnapshot Capture(string path) {
        EnsureActive();
        path = Path.GetFullPath(path);
        CheckParents(path);

        if (snapshots.TryGetValue(path, out FileSnapshot? snapshot))
            return snapshot;

        if (Directory.Exists(path))
            throw new IOException("Expected a file, found a directory: " + path);

        var entry = new FileSnapshot {
            Path = path,
            LinkTarget = Link(path)
        };
        if (entry.LinkTarget == null && File.Exists(path)) {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Cannot capture an unsupported file reparse point: " + path);
            entry.Backup = journal.Files.Count.ToString("D6") + ".bak";
            string backupPath = Path.Combine(directory, entry.Backup);
            File.Copy(path, backupPath);
            using (var backup = new FileStream(backupPath, FileMode.Open, FileAccess.ReadWrite)) {
                backup.Flush(flushToDisk: true);
            }
            entry.Hash = Hash(backupPath);
        }

        RecordSnapshot(entry);
        return entry;
    }

    public void WriteText(string path, string text) =>
        WriteBytes(Capture(path).Path, Encoding.UTF8.GetBytes(text), requireAbsent: false);

    private string WriteBytes(string path, byte[] bytes, bool requireAbsent) {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            WriteTemporaryFile(temp, bytes);
            if (!requireAbsent)
                DeleteTargetIfUnchanged(path);

            MoveWithRetry(temp, path, overwrite: false);
            string hash = Convert.ToHexString(SHA256.HashData(bytes));
            RecordMutation(path, FileMutationKind.Contents, hash);
            return hash;
        } finally {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    public void Copy(string source, string target) => Copy(source, target, CancellationToken.None);

    public void Copy(string source, string target, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        target = Path.GetFullPath(target);
        Capture(target);
        CopyStaged(source, target, false, cancellationToken);
    }

    internal bool CopyIfUnchanged(
        string source, string target, string? expectedHash, CancellationToken cancellationToken = default) =>
        CopyIfTargetUnchanged(source, target, expectedHash, cancellationToken) != null;

    internal string? CopyValidated(
        string source,
        string target,
        string? expectedHash,
        CancellationToken cancellationToken,
        string? expectedSourceHash = null) {
        string? copiedHash = CopyIfTargetUnchanged(source, target, expectedHash, cancellationToken, expectedSourceHash);
        if (copiedHash != null && Hash(target, cancellationToken) != copiedHash)
            throw new IOException("The copied file changed during installation: " + target);

        return copiedHash;
    }

    private string? CopyIfTargetUnchanged(
        string source,
        string target,
        string? expectedHash,
        CancellationToken cancellationToken,
        string? expectedSourceHash = null) {
        cancellationToken.ThrowIfCancellationRequested();
        target = Path.GetFullPath(target);
        bool canCopy = expectedHash == null ? CaptureIfAbsent(target) : CaptureIfUnchanged(target, expectedHash);
        return canCopy
            ? CopyStaged(source, target, expectedHash == null, cancellationToken, expectedSourceHash)
            : null;
    }

    internal bool WriteTextIfAbsent(string path, string text) =>
        WriteBytesIfAbsent(path, Encoding.UTF8.GetBytes(text));

    internal string? WriteBytesIfUnchanged(string path, string? expectedHash, byte[] bytes) {
        path = Path.GetFullPath(path);
        bool canWrite = expectedHash == null ? CaptureIfAbsent(path) : CaptureIfUnchanged(path, expectedHash);

        return canWrite ? WriteBytes(path, bytes, requireAbsent: expectedHash == null) : null;
    }

    private bool CaptureIfUnchanged(string path, string expectedHash) {
        if (snapshots.ContainsKey(path))
            throw new InvalidOperationException("A validated replacement must be the first change to this file: " + path);

        FileSnapshot snapshot = Capture(path);
        return snapshot.Backup != null && string.Equals(snapshot.Hash, expectedHash, StringComparison.OrdinalIgnoreCase);
    }

    internal bool CopyIfAbsent(string source, string target, CancellationToken cancellationToken = default) =>
        CopyIfTargetUnchanged(source, target, null, cancellationToken) != null;

    private bool CaptureIfAbsent(string path) {
        EnsureActive();
        CheckParents(path);
        if (Exists(path) || Directory.Exists(path))
            return false;

        Capture(path);
        return true;
    }

    private string CopyStaged(
        string source,
        string target,
        bool requireAbsent,
        CancellationToken cancellationToken,
        string? expectedSourceHash = null) {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                byte[] buffer = new byte[128 * 1024];
                int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) != 0) {
                    cancellationToken.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, count);
                    hash.AppendData(buffer, 0, count);
                }
                output.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            string copiedHash = Convert.ToHexString(hash.GetHashAndReset());
            if (expectedSourceHash != null
                && !string.Equals(copiedHash, expectedSourceHash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The source file changed before installation: " + source);

            if (!requireAbsent)
                DeleteTargetIfUnchanged(target);
            MoveWithRetry(temp, target, overwrite: false);
            RecordMutation(target, FileMutationKind.Contents, copiedHash);
            return copiedHash;
        } finally {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    internal bool WriteBytesIfAbsent(string path, byte[] bytes) =>
        WriteBytesIfUnchanged(path, expectedHash: null, bytes) != null;

    public void Delete(string path) {
        DeleteTargetIfUnchanged(Capture(path).Path);
    }

    internal bool DeleteIfUnchanged(string path, string? expectedTarget = null, string? expectedHash = null) {
        EnsureActive();
        path = Path.GetFullPath(path);
        CheckParents(path);
        if (snapshots.ContainsKey(path))
            throw new InvalidOperationException("A validated removal must be the first change to this file: " + path);

        using SafeFileHandle handle = OpenUnregisterFile(path, 0x80010000, FileShare.Read, 0, 3, 0x00200000, 0);
        if (handle.IsInvalid) {
            int error = Marshal.GetLastWin32Error();
            if (error is 2 or 3)
                return false;

            throw new IOException("Cannot open file for safe removal: " + path, new Win32Exception(error));
        }

        CheckParents(path);
        FileAttributes attributes = File.GetAttributes(handle);
        if ((attributes & FileAttributes.Directory) != 0)
            return false;

        var entry = new FileSnapshot { Path = path, RestoreOnlyIfMissing = true };
        bool reparsePoint = (attributes & FileAttributes.ReparsePoint) != 0;
        if (expectedTarget != null) {
            entry.LinkTarget = reparsePoint ? ReadUnregisterLink(handle) : null;
            if (entry.LinkTarget == null
                || !Same(Path.GetFullPath(entry.LinkTarget, Path.GetDirectoryName(path)!), expectedTarget))
                return false;

        } else if (reparsePoint || expectedHash == null)
            return false;

        using FileStream? contents = expectedTarget == null ? new FileStream(handle, FileAccess.Read) : null;
        if (contents != null) {
            entry.Hash = Convert.ToHexString(SHA256.HashData(contents));
            if (entry.Hash != expectedHash)
                return false;
            entry.Backup = journal.Files.Count.ToString("D6") + ".bak";
            BackUpContents(contents, entry.Backup);
        }

        RecordSnapshot(entry);
        byte deleteFile = 1;
        if (!MarkUnregisterFileForDeletion(handle, 4, ref deleteFile, 1)) {
            throw new IOException(
                "Cannot remove validated file: " + path,
                new Win32Exception(Marshal.GetLastWin32Error()));
        }

        return true;
    }

    internal bool RewriteIfUnchanged(string path, string expectedHash, string text) {
        EnsureActive();
        path = Path.GetFullPath(path);
        CheckParents(path);
        if (snapshots.ContainsKey(path))
            throw new InvalidOperationException("A validated rewrite must be the first change to this file: " + path);

        using SafeFileHandle handle = OpenUnregisterFile(path, 0xC0000000, FileShare.Read, 0, 3, 0x00200000, 0);
        if (handle.IsInvalid) {
            throw new IOException(
                "Cannot open shared application list: " + path,
                new Win32Exception(Marshal.GetLastWin32Error()));
        }

        CheckParents(path);
        if ((File.GetAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            return false;
        EnsureSingleLink(handle);

        using var contents = new FileStream(handle, FileAccess.ReadWrite);
        string hash = Convert.ToHexString(SHA256.HashData(contents));
        if (hash != expectedHash)
            return false;

        byte[] replacement = Encoding.UTF8.GetBytes(text);
        var entry = new FileSnapshot {
            Path = path,
            Backup = journal.Files.Count.ToString("D6") + ".bak",
            Hash = hash,
            ExpectedModifiedHash = Convert.ToHexString(SHA256.HashData(replacement))
        };

        BackUpContents(contents, entry.Backup);
        RecordSnapshot(entry);

        try {
            contents.Position = 0;
            contents.Write(replacement);
            contents.SetLength(replacement.Length);
            contents.Flush(flushToDisk: true);
        } catch {
            using var backup = File.OpenRead(Path.Combine(directory, entry.Backup));
            RestoreContents(backup, contents);
            throw;
        }

        return true;
    }

    internal static void RestoreValidatedRewrite(FileSnapshot snapshot, string backupPath) {
        CheckParents(snapshot.Path);
        using SafeFileHandle handle = OpenUnregisterFile(
            snapshot.Path,
            0xC0000000,
            FileShare.Read,
            0,
            3,
            0x00200000,
            0);
        if (handle.IsInvalid) {
            throw new IOException(
                "Cannot safely restore shared application list: " + snapshot.Path,
                new Win32Exception(Marshal.GetLastWin32Error()));
        }

        CheckParents(snapshot.Path);
        if ((File.GetAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) {
            throw new IOException(
                "The shared application list was replaced; recovery data was kept: " + snapshot.Path);
        }
        EnsureSingleLink(handle);

        using var contents = new FileStream(handle, FileAccess.ReadWrite);
        string currentHash = Convert.ToHexString(SHA256.HashData(contents));
        if (currentHash == snapshot.Hash)
            return;

        if (currentHash != snapshot.ExpectedModifiedHash)
            throw new IOException("The shared application list changed; recovery data was kept: " + snapshot.Path);

        if ((File.GetAttributes(backupPath) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("A recovery backup is a directory or reparse point: " + backupPath);
        using var backup = new FileStream(backupPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Convert.ToHexString(SHA256.HashData(backup)) != snapshot.Hash)
            throw new InvalidDataException("Recovery data changed while it was being restored: " + snapshot.Path);

        RestoreContents(backup, contents);
    }

    private void BackUpContents(FileStream contents, string backupName) {
        contents.Position = 0;
        using var backup = File.Create(Path.Combine(directory, backupName));
        contents.CopyTo(backup);
        backup.Flush(flushToDisk: true);
    }

    private static void RestoreContents(FileStream backup, FileStream contents) {
        backup.Position = 0;
        contents.Position = 0;
        backup.CopyTo(contents);
        contents.SetLength(backup.Length);
        contents.Flush(flushToDisk: true);
    }

    private static string? ReadUnregisterLink(SafeFileHandle handle) {
        byte[] data = new byte[16 * 1024];
        if (!ReadUnregisterReparsePoint(handle, 0x000900A8, 0, 0, data, data.Length, out int length, 0)) {
            throw new IOException(
                "Cannot inspect symbolic link for safe removal.",
                new Win32Exception(Marshal.GetLastWin32Error()));
        }

        if (length < 20 || BitConverter.ToUInt32(data, 0) != 0xA000000C)
            return null;

        int offset = BitConverter.ToUInt16(data, 8);
        int bytes = BitConverter.ToUInt16(data, 10);
        uint flags = BitConverter.ToUInt32(data, 16);
        if (bytes == 0
            || 20 + offset + bytes > length
            || (bytes % 2) != 0
            || (offset % 2) != 0
            || (flags & ~1u) != 0
            || BitConverter.ToUInt16(data, 4) + 8 > length)
            return null;

        string target = Encoding.Unicode.GetString(data, 20 + offset, bytes);
        target = target.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase)
            ? @"\\" + target[8..]
            : target.StartsWith(@"\??\", StringComparison.Ordinal)
                ? target[4..]
                : target;

        bool relative = flags == 1;

        return target.Contains('\0') || (relative ? Path.IsPathRooted(target) : !Path.IsPathFullyQualified(target))
            ? null
            : target;
    }

    internal static void DeleteClaimedFile(string path, FileMutation mutation) {
        CheckParents(path);
        using SafeFileHandle handle = OpenUnregisterFile(path, 0x80010000, FileShare.Read, 0, 3, 0x00200000, 0);
        if (handle.IsInvalid) {
            throw new IOException("Cannot safely remove a transaction file: " + path,
                new Win32Exception(Marshal.GetLastWin32Error()));
        }

        CheckParents(path);
        FileAttributes attributes = File.GetAttributes(handle);
        bool reparse = (attributes & FileAttributes.ReparsePoint) != 0;
        if ((attributes & FileAttributes.Directory) != 0)
            throw new IOException("A directory replaced a transaction file: " + path);

        using FileStream? contents = mutation.Kind == FileMutationKind.Contents && !reparse
            ? new FileStream(handle, FileAccess.Read) : null;
        bool matches = mutation.Kind switch {
            FileMutationKind.Contents when contents != null => Convert.ToHexString(SHA256.HashData(contents)) == mutation.Value,
            FileMutationKind.SymbolicLink when reparse => ReadUnregisterLink(handle) is string target
                && Same(Path.GetFullPath(target, Path.GetDirectoryName(path)!), mutation.Value!),
            _ => false
        };
        if (!matches)
            throw new IOException("The transaction file changed and was preserved: " + path);

        byte deleteFile = 1;
        if (!MarkUnregisterFileForDeletion(handle, 4, ref deleteFile, 1)) {
            throw new IOException("Cannot safely remove a transaction file: " + path,
                new Win32Exception(Marshal.GetLastWin32Error()));
        }
    }

    [DllImport(
        "kernel32.dll",
        EntryPoint = "CreateFileW",
        CharSet = CharSet.Unicode,
        ExactSpelling = true,
        SetLastError = true)]
    private static extern SafeFileHandle OpenUnregisterFile(
        string path,
        uint access,
        FileShare share,
        nint security,
        uint disposition,
        uint flags,
        nint template);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadUnregisterReparsePoint(
        SafeFileHandle handle,
        uint control,
        nint input,
        int inputSize,
        [Out] byte[] output,
        int outputSize,
        out int returned,
        nint overlapped);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MarkUnregisterFileForDeletion(
        SafeFileHandle handle,
        int informationClass,
        ref byte information,
        int size);

    internal void SymlinkIfAbsent(string path, string target) {
        if (!File.Exists(target))
            throw new FileNotFoundException("Symlink target is missing.", target);

        path = Path.GetFullPath(path);
        Capture(path);
        if (Exists(path) || Directory.Exists(path))
            throw new IOException("A file already occupies the link path: " + path);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string absoluteTarget = Path.GetFullPath(target);
        File.CreateSymbolicLink(path, absoluteTarget);
        RecordMutation(path, FileMutationKind.SymbolicLink, absoluteTarget);
        if (Link(path) == null || !Same(new FileInfo(path).ResolveLinkTarget(true)!.FullName, target))
            throw new IOException("Could not verify symbolic link: " + path);
    }

    public void SetRegistry(LayerRegistration key, int? value) {
        EnsureActive();
        if (registry == null)
            throw new InvalidOperationException("No registry backend.");

        RegistrySnapshot? snapshot = journal.Registry.Find(item => item.Registration == key);
        if (snapshot == null) {
            snapshot = new RegistrySnapshot(key, registry.Read(key));
            Append(new JournalEvent { Registry = snapshot });
            journal.Registry.Add(snapshot);
        }

        RegistryMutation? last = journal.RegistryMutations.LastOrDefault(item => item.Registration == key);
        int? expected = last == null ? snapshot.PreviousValue : last.Value;
        if (registry.Read(key) != expected)
            throw new IOException("The Vulkan registry value changed during this operation: " + key.Manifest);

        registry.Write(key, value);
        var mutation = new RegistryMutation(key, value);
        Append(new JournalEvent { RegistryMutation = mutation });
        journal.RegistryMutations.Add(mutation);
    }

    public void Commit() {
        EnsureActive();
        journal.Status = "committed";
        Flush();
        IsComplete = true;
        TransactionRecovery.Cleanup(directory, reportWarning);
    }

    private void EnsureActive() {
        if (IsComplete)
            throw new InvalidOperationException("This file transaction has already completed.");
    }

    private void RecordSnapshot(FileSnapshot snapshot) {
        Append(new JournalEvent { File = snapshot });
        journal.Files.Add(snapshot);
        snapshots.Add(snapshot.Path, snapshot);
    }

    private void RecordMutation(string path, FileMutationKind kind, string? value) {
        var mutation = new FileMutation { Path = path, Kind = kind, Value = value };
        Append(new JournalEvent { Mutation = mutation });
        journal.Mutations.Add(mutation);
        currentMutations[path] = mutation;
    }

    private static void WriteTemporaryFile(string path, byte[] bytes) {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes);
        file.Flush(flushToDisk: true);
    }

    private void DeleteTargetIfUnchanged(string path) {
        CheckParents(path);
        if (!currentMutations.TryGetValue(path, out FileMutation? mutation)) {
            FileSnapshot snapshot = snapshots[path];
            if (snapshot.LinkTarget is { } linkTarget) {
                if (Link(path) != linkTarget)
                    throw new IOException("The symbolic link changed and was preserved: " + path);

                mutation = new FileMutation {
                    Path = path,
                    Kind = FileMutationKind.SymbolicLink,
                    Value = Path.GetFullPath(linkTarget, Path.GetDirectoryName(path)!)
                };
            } else if (snapshot.Hash != null) {
                mutation = new FileMutation { Path = path, Kind = FileMutationKind.Contents, Value = snapshot.Hash };
            }
        }

        if (mutation == null || mutation.Kind == FileMutationKind.Missing) {
            if (Exists(path) || Directory.Exists(path))
                throw new IOException("The file changed during this operation and was preserved: " + path);

            return;
        }

        // Validate the current bytes on the same exclusive handle used for removal.
        DeleteClaimedFile(path, mutation);
        RecordMutation(path, FileMutationKind.Missing, null);
    }

    private void Append(JournalEvent entry) {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry, CompactJson) + "\n");
        string path = Path.Combine(directory, "events.jsonl");
        CheckTransactionFile(path);
        using var events = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        events.Write(bytes);
        events.Flush(flushToDisk: true);
    }

    private void Flush() {
        WriteJournal(Path.Combine(directory, "transaction.json"), journal);
    }

    internal static void WriteJournal(string path, TransactionJournal journal) {
        CheckTransactionFile(path);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            WriteTemporaryFile(temp, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(journal, ManagerState.Json)));
            AtomicMove(temp, path);
        } finally {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    private static void CheckTransactionFile(string path) {
        CheckParents(path);
        if ((Exists(path) || Directory.Exists(path))
            && (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("A transaction file is a directory or reparse point: " + path);
    }

    public void Dispose() {
        if (IsComplete)
            return;

        TransactionRecovery.Rollback(directory, registry);
        IsComplete = true;
        TransactionRecovery.Cleanup(directory, reportWarning);
    }
}
