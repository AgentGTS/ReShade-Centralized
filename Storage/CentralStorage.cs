using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ReShadeCentralized;

public sealed class CentralStorage(StateStore store, ILayerRegistry registry) : IDisposable {
    private readonly SemaphoreSlim operationGate = new(1, 1);
    private FileTransaction? previousTransaction;

    public StateStore Store { get; } = store;
    public ManagerState? State { get; private set; }
    public event Action<string>? Warning;

    public ManagerState RequireState() => State ??
        throw new InvalidOperationException("Choose central storage in Setup first.");

    internal void ResetForRetry() {
        if (!operationGate.Wait(0))
            throw new InvalidOperationException("Cannot reset storage while an operation is in progress.");

        try {
            State = null;
            previousTransaction = null;
            Store.ResetLoadedState();
        } finally {
            operationGate.Release();
        }
    }

    internal void ReportWarning(string message) {
        try {
            Warning?.Invoke(message);
        } catch (Exception error) {
            System.Diagnostics.Trace.TraceWarning("Could not display a storage warning: {0}. {1}", message, error.Message);
        }
    }

    internal FileTransaction BeginTransaction(string description) {
        bool needsRecovery = previousTransaction?.IsComplete != true;
        previousTransaction = null;
        if (needsRecovery)
            RecoverPending();

        return previousTransaction = CreateTransaction(description);
    }

    private void RecoverPending() =>
        TransactionRecovery.RecoverPending(Store.Recovery, registry, reportWarning: ReportWarning);

    private FileTransaction CreateTransaction(string description) =>
        new(Store.Recovery, description, registry, ReportWarning);

    internal void Commit(ManagerState state, FileTransaction transaction, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        string savedHash = Store.Save(state, transaction);
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        Store.AcceptSavedState(savedHash);
        State = state;
    }

    // A saved path must still contain its state. Only an explicit folder choice can create a store.
    internal Task OpenAsync(string? folder, CancellationToken cancellationToken) =>
        RunWithGateAsync(() => {
            if (State != null)
                throw new InvalidOperationException("A central folder is already configured.");

            string? path = folder ?? Store.ReadSelection();
            if (path == null)
                return Task.CompletedTask;

            Store.SelectDirectory(path);
            bool exists = Directory.Exists(Store.DirectoryPath);
            if (folder == null && !exists)
                throw new IOException("Saved central storage is unavailable: " + Store.DirectoryPath +
                    ". Reconnect its drive or choose a folder in Setup.");

            // A pending operation may have removed the settings file partway through a replacement.
            if (folder != null && exists && !LocalFiles.Occupied(Store.StatePath) && !Directory.Exists(Store.Recovery))
                CheckNewStorage(CentralPaths.At(Store.DirectoryPath));

            using SafeFileHandle lease = StorageLease.Acquire(Store.DirectoryPath, temporaryIfNew: exists);
            State = LoadStorage(cancellationToken);
            if (State == null) {
                if (folder == null)
                    throw new InvalidDataException("Saved central storage has no registration state: " +
                        Store.DirectoryPath + ". Select the existing central folder in Setup.");

                CentralPaths paths = CentralPaths.At(Store.DirectoryPath);
                CheckNewStorage(paths);
                using FileTransaction transaction = CreateTransaction("Initialize central storage");
                foreach (string directory in paths.Directories())
                    LocalFiles.CreateDirectory(directory);
                Commit(new ManagerState { Paths = paths }, transaction, cancellationToken);
            }

            if (folder != null) {
                try {
                    Store.RememberSelection();
                } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
                    ReportWarning("Central storage is ready, but its location could not be saved beside the app. " +
                        "Select the same central folder on the next launch. " + error.Message);
                }
            }

            return Task.CompletedTask;
        }, cancellationToken);

    private ManagerState? LoadStorage(CancellationToken cancellationToken) {
        Store.CheckRecoveryLocation();
        RecoverPending();
        cancellationToken.ThrowIfCancellationRequested();
        ManagerState? state = Store.Load(out IReadOnlyList<string> repairs, out byte[] originalSettings);
        if (state == null || repairs.Count == 0)
            return state;

        using FileTransaction transaction = CreateTransaction("Migrate / repair central storage settings");
        cancellationToken.ThrowIfCancellationRequested();
        string backup = LocalFiles.Contained(Store.DirectoryPath,
            Path.Combine("Backups", "settings-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" +
                Guid.NewGuid().ToString("N") + ".json"));
        if (!transaction.WriteBytesIfAbsent(backup, originalSettings))
            throw new IOException("Cannot preserve the original settings before migration: " + backup);
        Commit(state, transaction, cancellationToken);
        ReportWarning("Original storage settings were backed up before migration: " + backup);
        foreach (string repair in repairs)
            ReportWarning(repair);

        return state;
    }

    internal Task RunAsync(Func<Task> operation, CancellationToken cancellationToken) =>
        RunWithGateAsync(async () => {
            using SafeFileHandle lease = StorageLease.Acquire(Store.DirectoryPath);
            try {
                await operation();
            } finally {
                previousTransaction = null;
            }
        }, cancellationToken);

    private async Task RunWithGateAsync(Func<Task> operation, CancellationToken cancellationToken) {
        await operationGate.WaitAsync(cancellationToken);
        try {
            await Task.Run(operation, cancellationToken);
        } finally {
            operationGate.Release();
        }
    }

    internal Task ChangeAsync(
        string description,
        Func<ManagerState, FileTransaction, Task> action,
        CancellationToken cancellationToken) =>
        RunAsync(
            async () => {
                ManagerState updatedState = RequireState().Clone();
                using FileTransaction transaction = BeginTransaction(description);
                await action(updatedState, transaction);
                Commit(updatedState, transaction, cancellationToken);
            },
            cancellationToken);

    internal Task ChangeSyncAsync(string description, Action<ManagerState, FileTransaction> action,
        CancellationToken cancellationToken) => ChangeAsync(description, (state, transaction) => {
            action(state, transaction);
            return Task.CompletedTask;
        }, cancellationToken);

    internal async Task<TResult> ChangeSyncAsync<TResult>(string description,
        Func<ManagerState, FileTransaction, TResult> action, CancellationToken cancellationToken) {
        TResult result = default!;
        await ChangeSyncAsync(description, (state, transaction) => {
            result = action(state, transaction);
        }, cancellationToken);
        return result;
    }

    private void CheckNewStorage(CentralPaths paths) {
        string root = paths.Root;
        var allowed = paths.Directories().Append(paths.ShaderRoot).Append(Store.Recovery).Append(Store.Staging)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string lockPath = Path.Combine(root, StorageLease.FileName);
        var pending = new Stack<string>([root]);
        while (pending.TryPop(out string? directory)) {
            LocalFiles.CheckDirectory(directory);
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory)) {
                if (StringComparer.OrdinalIgnoreCase.Equals(entry, lockPath))
                    continue;
                if (!allowed.Contains(entry) || !Directory.Exists(entry)) {
                    throw new IOException("The selected folder contains files without central storage settings. " +
                        "They were preserved. Choose an empty folder or restore ReShadeCentralized.json: " + root);
                }
                pending.Push(entry);
            }
        }
    }

    public void Dispose() => operationGate.Dispose();
}

internal static class StorageLease {
    internal const string FileName = ".ReShadeCentralized.lock";

    internal static SafeFileHandle Acquire(string root, bool temporaryIfNew = false) {
        root = Path.GetFullPath(root);
        string path = Path.Combine(root, FileName);
        LocalFiles.CreateDirectory(root);
        LocalFiles.CheckParents(path);

        // Never delete an existing lock. A lease created while testing a folder expires with this handle.
        bool temporary = temporaryIfNew && LocalFiles.AttributesIfPresent(path) == null;
        const uint openReparsePoint = 0x00200000;
        const uint deleteOnClose = 0x04000000;
        SafeFileHandle handle = LocalFiles.CreateFileW(path, 0x80000000, FileShare.None, 0,
            temporary ? FileMode.CreateNew : FileMode.OpenOrCreate,
            temporary ? openReparsePoint | deleteOnClose : openReparsePoint, 0);
        if (handle.IsInvalid) {
            int code = Marshal.GetLastWin32Error();
            handle.Dispose();
            string message = code is 32 or 33 or 80 or 183
                ? "Central storage is in use by another app instance: "
                : "Cannot lock central storage: ";
            throw new IOException(message + root, new Win32Exception(code));
        }

        try {
            LocalFiles.CheckParents(path);
            if ((File.GetAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                || RandomAccess.GetLength(handle) != 0)
                throw new IOException("The central storage lock must be an empty regular file; it was preserved: " + path);

            LocalFiles.EnsureSingleLink(handle);

            return handle;
        } catch {
            handle.Dispose();
            throw;
        }
    }
}

internal sealed class StagingDirectory : IDisposable {
    private readonly Action<string> reportWarning;
    private readonly string marker;
    public string Path { get; }

    public StagingDirectory(StateStore store, Action<string> reportWarning) {
        this.reportWarning = reportWarning;
        Path = System.IO.Path.Combine(store.Staging, Guid.NewGuid().ToString("N"));
        marker = System.IO.Path.Combine(Path, ".reshade-centralized-" + Guid.NewGuid().ToString("N"));

        try {
            LocalFiles.CheckDirectory(Path);
            if (LocalFiles.Occupied(Path))
                throw new IOException("The temporary folder already exists.");
            Directory.CreateDirectory(Path);
            LocalFiles.CheckDirectory(Path);
            using FileStream ownership = new(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        } catch (IOException error) {
            throw new IOException($"Cannot prepare the download folder {store.Staging}. " +
                "Make sure this path is a writable folder rather than a file, then retry the download.", error);
        }
    }

    public void Dispose() {
        try {
            LocalFiles.CheckDirectory(Path);
            if (!Directory.Exists(Path))
                return;
            if (LocalFiles.Link(marker) != null || !File.Exists(marker))
                throw new IOException("The temporary folder ownership marker is missing or changed.");
            Directory.Delete(Path, recursive: true);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            reportWarning("Could not safely remove temporary files: " + Path + ". " + error.Message);
        }
    }
}
