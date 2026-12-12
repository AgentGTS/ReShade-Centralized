using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using static ReShadeCentralized.LocalFiles;

namespace ReShadeCentralized;

public sealed class FileTransaction : IDisposable {
    private const uint ReadWriteAccess = 0xC0000000;
    private const uint ReadDeleteAccess = 0x80010000;
    private const FileAttributes UnsupportedFile = FileAttributes.Directory | FileAttributes.ReparsePoint;

    private readonly string directory;
    private readonly ILayerRegistry? registry;
    private readonly Action<string>? reportWarning;
    private readonly TransactionJournal journal = new();
    private readonly HashSet<string> captured = new(StringComparer.OrdinalIgnoreCase);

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
        CreateDirectory(directory);
        journal.Description = description;
        Flush();
    }

    private string BeginChange(string path, bool requireFirst = true) {
        EnsureActive();
        path = Path.GetFullPath(path);
        CheckParents(path);
        if (requireFirst && captured.Contains(path))
            throw new InvalidOperationException("The transaction has already changed this file: " + path);
        return path;
    }

    private bool CaptureAbsent(string path) {
        if (Occupied(path))
            return false;

        // A reviewed file may already have been removed to make room for its managed link.
        if (!captured.Contains(path))
            RecordSnapshot(new FileSnapshot { Path = path });
        return true;
    }

    internal bool WriteTextIfAbsent(string path, string text) =>
        WriteBytesIfAbsent(path, Encoding.UTF8.GetBytes(text));

    internal bool WriteBytesIfAbsent(string path, byte[] bytes) =>
        WriteBytesIfUnchanged(path, expectedHash: null, bytes) != null;

    internal string? WriteBytesIfUnchanged(string path, string? expectedHash, byte[] bytes) =>
        InstallStaged(path, expectedHash, temp => {
            WriteTemporaryFile(temp, bytes);
            return HashBytes(bytes);
        });

    internal string? CopyValidated(
        string source,
        string target,
        string? expectedHash,
        CancellationToken cancellationToken,
        string? expectedSourceHash = null) {
        cancellationToken.ThrowIfCancellationRequested();
        string? copiedHash = InstallStaged(target, expectedHash, StageCopy);
        if (copiedHash != null && Hash(target, cancellationToken) != copiedHash)
            throw new IOException("The copied file changed during installation: " + target);

        return copiedHash;

        string StageCopy(string temp) {
            string copiedHash;
            using (var input = File.OpenRead(source))
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                copiedHash = HashChunks(input, cancellationToken, output);
                output.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (expectedSourceHash != null
                && !string.Equals(copiedHash, expectedSourceHash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The source file changed before installation: " + source);

            return copiedHash;
        }
    }

    private string? InstallStaged(string target, string? expectedHash, Func<string, string> stage) {
        target = BeginChange(target, requireFirst: expectedHash != null);
        if (expectedHash == null) {
            if (!CaptureAbsent(target))
                return null;
        } else {
            if (AttributesIfPresent(target) is not { } attributes || (attributes & UnsupportedFile) != 0)
                return null;

            string backup = NextBackupName();
            string backupPath = Path.Combine(directory, backup);
            CopyAndFlush(target, backupPath, FileShare.Read);
            string original = Hash(backupPath);
            RecordSnapshot(new FileSnapshot { Path = target, Backup = backup, Hash = original });
            if (!original.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                return null;
            expectedHash = original;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var temp = new TemporaryFile(target);
        string hash = stage(temp.Path);
        if (expectedHash != null) {
            DeleteClaimedFile(target, new FileState(FileMutationKind.Contents, expectedHash));
            RecordMutation(target, FileMutationKind.Missing, null);
        }

        MoveWithRetry(temp.Path, target, overwrite: false);
        RecordMutation(target, FileMutationKind.Contents, hash);
        return hash;
    }

    internal bool DeleteIfUnchanged(string path, string? expectedTarget = null, string? expectedHash = null) {
        path = BeginChange(path);

        FileMutationKind kind = expectedTarget == null ? FileMutationKind.Contents : FileMutationKind.SymbolicLink;
        return DeleteMatchingFile(path, new FileState(kind, expectedTarget ?? expectedHash), (link, contents) =>
            RecordSnapshot(new FileSnapshot {
                Path = path,
                RestoreOnlyIfMissing = true,
                LinkTarget = link,
                Hash = contents == null ? null : expectedHash,
                Backup = contents == null ? null : BackUpContents(contents)
            }));
    }

    internal bool RewriteIfUnchanged(string path, string expectedHash, string text) {
        path = BeginChange(path);
        using SafeFileHandle handle = OpenLockedFile(path, ReadWriteAccess, "Cannot open file for editing");

        using var contents = OpenRewriteContents(handle, path);
        if (contents == null || HashStream(contents) != expectedHash)
            return false;

        byte[] replacement = Encoding.UTF8.GetBytes(text);
        var entry = new FileSnapshot {
            Path = path,
            Backup = BackUpContents(contents),
            Hash = expectedHash,
            ExpectedModifiedHash = HashBytes(replacement)
        };

        RecordSnapshot(entry);

        try {
            using var update = new MemoryStream(replacement, writable: false);
            ReplaceContents(contents, update);
        } catch {
            using var backup = File.OpenRead(Path.Combine(directory, entry.Backup));
            ReplaceContents(contents, backup);
            throw;
        }

        return true;
    }

    internal static void RestoreValidatedRewrite(FileSnapshot snapshot, string backupPath) {
        CheckParents(snapshot.Path);
        using SafeFileHandle handle = OpenLockedFile(snapshot.Path, ReadWriteAccess, "Cannot safely restore edited file");
        using var contents = OpenRewriteContents(handle, snapshot.Path)
            ?? throw new IOException("The edited file was replaced. Recovery data was kept: " + snapshot.Path);
        string currentHash = HashStream(contents);
        if (currentHash == snapshot.Hash)
            return;

        if (currentHash != snapshot.ExpectedModifiedHash)
            throw new IOException("The edited file changed. Recovery data was kept: " + snapshot.Path);

        if ((File.GetAttributes(backupPath) & UnsupportedFile) != 0)
            throw new InvalidDataException("A recovery backup is a directory or reparse point: " + backupPath);
        using var backup = File.OpenRead(backupPath);
        if (HashStream(backup) != snapshot.Hash)
            throw new InvalidDataException("Recovery data changed while it was being restored: " + snapshot.Path);

        ReplaceContents(contents, backup);
    }

    private static FileStream? OpenRewriteContents(SafeFileHandle handle, string path) {
        CheckParents(path);
        if ((File.GetAttributes(handle) & UnsupportedFile) != 0)
            return null;

        EnsureSingleLink(handle);
        return new FileStream(handle, FileAccess.ReadWrite);
    }

    private string NextBackupName() => journal.Files.Count.ToString("D6") + ".bak";

    private string BackUpContents(FileStream contents) {
        string backupName = NextBackupName();
        contents.Position = 0;
        using var backup = new FileStream(Path.Combine(directory, backupName), FileMode.CreateNew, FileAccess.Write,
            FileShare.None);
        contents.CopyTo(backup);
        backup.Flush(flushToDisk: true);
        return backupName;
    }

    private static void ReplaceContents(FileStream contents, Stream source) {
        source.Position = 0;
        contents.Position = 0;
        source.CopyTo(contents);
        contents.SetLength(source.Length);
        contents.Flush(flushToDisk: true);
    }

    private static string? ReadLockedLink(SafeFileHandle handle) {
        byte[] data = new byte[16 * 1024];
        if (!DeviceIoControl(handle, 0x000900A8, 0, 0, data, data.Length, out int length, 0))
            throw Win32Failure("Cannot inspect symbolic link for safe removal.");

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

    internal static void DeleteClaimedFile(string path, FileState expected) {
        CheckParents(path);
        if (!DeleteMatchingFile(path, expected))
            throw new IOException("The transaction file changed or disappeared: " + path);
    }

    private static bool DeleteMatchingFile(string path, FileState expected,
        Action<string?, FileStream?>? capture = null) {
        using SafeFileHandle handle = OpenLockedFile(path, ReadDeleteAccess,
            "Cannot open file for safe removal", allowMissing: true);
        if (handle.IsInvalid)
            return false;

        CheckParents(path);
        FileAttributes attributes = File.GetAttributes(handle);
        if (attributes.HasFlag(FileAttributes.Directory))
            return false;

        bool reparse = attributes.HasFlag(FileAttributes.ReparsePoint);
        string? link = expected.Kind == FileMutationKind.SymbolicLink && reparse ? ReadLockedLink(handle) : null;
        using var contents = expected.Kind == FileMutationKind.Contents && !reparse && expected.Value != null
            ? new FileStream(handle, FileAccess.Read) : null;
        bool matches = contents != null ? HashStream(contents) == expected.Value
            : link != null && expected.Matches(new FileState(FileMutationKind.SymbolicLink, link).ResolveLink(path));
        if (!matches)
            return false;

        capture?.Invoke(link, contents);
        byte deleteFile = 1;
        if (!SetFileInformationByHandle(handle, 4, ref deleteFile, 1))
            throw Win32Failure("Cannot remove validated file: " + path);
        return true;
    }

    private static string HashStream(Stream contents) => Convert.ToHexString(SHA256.HashData(contents));

    private static SafeFileHandle OpenLockedFile(string path, uint access, string failure, bool allowMissing = false) {
        SafeFileHandle handle = CreateFileW(path, access, FileShare.Read, 0, FileMode.Open, 0x00200000, 0);
        if (!handle.IsInvalid)
            return handle;

        int error = Marshal.GetLastWin32Error();
        if (allowMissing && error is 2 or 3)
            return handle;

        handle.Dispose();
        throw new IOException(failure + ": " + path, new Win32Exception(error));
    }

    private static IOException Win32Failure(string message) =>
        new(message, new Win32Exception(Marshal.GetLastWin32Error()));

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle handle,
        uint control,
        nint input,
        int inputSize,
        [Out] byte[] output,
        int outputSize,
        out int returned,
        nint overlapped);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle handle,
        int informationClass,
        ref byte information,
        int size);

    internal void SymlinkIfAbsent(string path, string target) {
        if (!File.Exists(target))
            throw new FileNotFoundException("Symlink target is missing.", target);

        path = BeginChange(path, requireFirst: false);
        if (!CaptureAbsent(path))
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
        }

        RegistryMutation? last = journal.RegistryMutations.LastOrDefault(item => item.Registration == key);
        int? expected = last == null ? snapshot.PreviousValue : last.Value;
        if (registry.Read(key) != expected)
            throw new IOException("The Vulkan registry value changed during this operation: " + key.Manifest);

        registry.Write(key, value);
        var mutation = new RegistryMutation(key, value);
        Append(new JournalEvent { RegistryMutation = mutation });
    }

    public void Commit() {
        EnsureActive();
        journal.Status = TransactionJournal.Committed;
        Flush();
        Finish();
    }

    private void EnsureActive() {
        if (IsComplete)
            throw new InvalidOperationException("This file transaction has already completed.");
    }

    private void RecordSnapshot(FileSnapshot snapshot) {
        Append(new JournalEvent { File = snapshot });
        captured.Add(snapshot.Path);
    }

    private void RecordMutation(string path, FileMutationKind kind, string? value) {
        var mutation = new FileMutation { Path = path, Kind = kind, Value = value };
        Append(new JournalEvent { Mutation = mutation });
    }

    private static void WriteTemporaryFile(string path, byte[] bytes) {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes);
        file.Flush(flushToDisk: true);
    }

    internal static void CopyAndFlush(string source, string destination, FileShare share = FileShare.None) {
        File.Copy(source, destination);
        using var file = new FileStream(destination, FileMode.Open, FileAccess.ReadWrite, share);
        file.Flush(flushToDisk: true);
    }

    private void Append(JournalEvent entry) {
        string path = Path.Combine(directory, TransactionJournal.EventFileName);
        CheckTransactionFile(path);
        using var events = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        JsonSerializer.Serialize(events, entry, CompactJson);
        events.WriteByte((byte)'\n');
        events.Flush(flushToDisk: true);
        journal.Add(entry);
    }

    private void Flush() => WriteJournal(Path.Combine(directory, TransactionJournal.JournalFileName), journal);

    internal static void WriteJournal(string path, TransactionJournal journal) {
        CheckTransactionFile(path);
        using var temp = new TemporaryFile(path);
        WriteTemporaryFile(temp.Path, JsonSerializer.SerializeToUtf8Bytes(journal, ManagerState.Json));
        AtomicMove(temp.Path, path);
    }

    internal readonly struct TemporaryFile(string path) : IDisposable {
        public string Path { get; } = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

        public void Dispose() {
            if (File.Exists(Path))
                File.Delete(Path);
        }
    }

    private static void CheckTransactionFile(string path) =>
        RequireRegularFileIfPresent(path, "A transaction file is a directory or reparse point: " + path);

    public void Dispose() {
        if (IsComplete)
            return;

        TransactionRecovery.Rollback(directory, registry);
        Finish();
    }

    private void Finish() {
        IsComplete = true;
        TransactionRecovery.Cleanup(directory, reportWarning);
    }
}
