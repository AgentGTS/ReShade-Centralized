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
    private bool journalWriteFailed;

    private static readonly JsonSerializerOptions CompactJson = new(ManagerState.Json) {
        WriteIndented = false
    };

    internal bool IsComplete { get; private set; }
    internal void ReportWarning(string message) => reportWarning?.Invoke(message);

    public FileTransaction(
        string recovery,
        string description,
        ILayerRegistry? registry = null,
        Action<string>? reportWarning = null) {
        this.registry = registry;
        this.reportWarning = reportWarning;
        journal.RecoveryDirectory = NormalizePath(recovery);
        directory = Path.Combine(
            journal.RecoveryDirectory,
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
            if (attributes.HasFlag(FileAttributes.ReadOnly))
                throw new UnauthorizedAccessException("Cannot replace a read-only file: " + target);

            using FileStream contents = File.OpenRead(target);
            string original = HashStream(contents);
            if (!original.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                return null;
            RecordSnapshot(new FileSnapshot { Path = target, Hash = original }, contents);
            expectedHash = original;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var temp = new TemporaryFile(target);
        string hash = stage(temp.Path);
        RecordPublication(target, temp.Path, FileMutationKind.Contents, hash);
        if (expectedHash != null)
            DeleteClaimedFile(target, new FileState(FileMutationKind.Contents, expectedHash));

        MoveWithRetry(temp.Path, target, overwrite: false);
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
                Hash = contents == null ? null : expectedHash
            }, contents));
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
            Hash = expectedHash,
            ExpectedModifiedHash = HashBytes(replacement)
        };

        RecordSnapshot(entry, contents);

        try {
            using var update = new MemoryStream(replacement, writable: false);
            ReplaceContents(contents, update);
        } catch {
            using var backup = File.OpenRead(Path.Combine(directory, entry.Backup!));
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

    private void BackUpContents(FileStream contents, FileSnapshot snapshot) {
        snapshot.Backup = NextBackupName();
        contents.Position = 0;
        string path = Path.Combine(directory, snapshot.Backup);
        using SafeFileHandle handle = CreateFileW(path, ReadWriteAccess | ReadDeleteAccess, FileShare.None,
            0, FileMode.CreateNew, 0, 0);
        if (handle.IsInvalid)
            throw Win32Failure("Cannot create recovery backup: " + path);
        using var backup = new FileStream(handle, FileAccess.Write);
        try {
            contents.CopyTo(backup);
            backup.Flush(flushToDisk: true);
            Append(new JournalEvent { File = snapshot });
        } catch {
            // Even a complete copy is unclaimed if the journal append fails.
            byte deleteFile = 1;
            SetFileInformationByHandle(handle, 4, ref deleteFile, 1);
            throw;
        }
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
        if (expected.FileId != null && FileIdentity(handle) != expected.FileId)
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

    internal static string FileIdentity(string path) {
        using SafeFileHandle handle = OpenLockedFile(path, 0, "Cannot identify transaction file");
        return FileIdentity(handle);
    }

    private static string FileIdentity(SafeFileHandle handle) {
        // FILE_ID_INFO consists of the volume serial and the file's 128-bit identifier.
        byte[] identity = new byte[24];
        if (GetFileInformationByHandleEx(handle, 18, identity, identity.Length)
            && identity.AsSpan(8).ContainsAnyExcept((byte)0))
            return Convert.ToHexString(identity);

        // Some file systems expose only the older 64-bit file index.
        if (!GetFileInformationByHandle(handle, out FileIndex legacy))
            throw Win32Failure("Cannot identify the transaction file on this volume.");
        if (legacy.High == 0 && legacy.Low == 0)
            throw new IOException("The volume does not provide a usable file identifier for safe recovery.");
        return $"{legacy.Volume:X8}{legacy.High:X8}{legacy.Low:X8}";
    }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct FileIndex {
        [FieldOffset(28)] public uint Volume;
        [FieldOffset(44)] public uint High;
        [FieldOffset(48)] public uint Low;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileIndex information);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle handle, int informationClass, [Out] byte[] information, int size);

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
        using var temp = new TemporaryFile(path);
        File.CreateSymbolicLink(temp.Path, absoluteTarget);
        RecordPublication(path, temp.Path, FileMutationKind.SymbolicLink, absoluteTarget);
        MoveWithRetry(temp.Path, path, overwrite: false);
        if (Link(path) == null || !Same(new FileInfo(path).ResolveLinkTarget(true)!.FullName, target))
            throw new IOException("Could not verify symbolic link: " + path);
    }

    public void SetRegistry(LayerRegistration key, int? value) {
        EnsureActive();
        if (registry == null)
            throw new InvalidOperationException("No registry backend.");
        if (!TrySetRegistry(key, registry.Read(key), value))
            throw new IOException("The Vulkan registry value changed during this operation: " + key.Manifest);
    }

    public bool TrySetRegistry(LayerRegistration key, int? expected, int? value) {
        EnsureActive();
        if (registry == null)
            throw new InvalidOperationException("No registry backend.");

        RegistryMutation? last = journal.RegistryMutations.LastOrDefault(item => item.Registration == key);
        if ((last != null && last.Value != expected) || registry.Read(key) != expected)
            return false;
        if (expected == value)
            return true;

        var intent = new JournalEvent {
            Registry = last == null ? new RegistrySnapshot(key, expected) : null,
            RegistryMutation = new RegistryMutation(key, value)
        };
        if (!Append(intent, () => registry.Read(key) == expected))
            return false;

        registry.Write(key, value);
        return true;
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
        if (journalWriteFailed)
            throw new IOException("The recovery journal could not be written. The transaction must roll back.");
    }

    private void RecordSnapshot(FileSnapshot snapshot, FileStream? contents = null) {
        if (contents == null)
            Append(new JournalEvent { File = snapshot });
        else
            BackUpContents(contents, snapshot);
        captured.Add(snapshot.Path);
    }

    private void RecordPublication(string path, string staged, FileMutationKind kind, string value) {
        // A same-directory rename preserves identity. An unrelated file can have the same contents or link target.
        Append(new JournalEvent {
            Mutation = new FileMutation {
                Path = path,
                Kind = kind,
                Value = value,
                FileId = FileIdentity(staged),
                StagedPath = staged
            }
        });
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

    private bool Append(JournalEvent entry, Func<bool>? stillValid = null) {
        EnsureActive();
        journalWriteFailed = true;
        string path = Path.Combine(directory, TransactionJournal.EventFileName);
        CheckTransactionFile(path);
        using var events = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        long start = events.Position;
        bool accepted = false;
        try {
            JsonSerializer.Serialize(events, entry, CompactJson);
            events.WriteByte((byte)'\n');
            events.Flush(flushToDisk: true);
            accepted = stillValid == null || stillValid();
            if (accepted)
                journal.Add(entry);
        } finally {
            if (!accepted) {
                // Retract a rejected intent while we still hold the writer. A second append
                // could fail and wrongly claim an outside registry change during rollback.
                events.SetLength(start);
                events.Flush(flushToDisk: true);
            }
        }
        journalWriteFailed = false;
        return accepted;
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
