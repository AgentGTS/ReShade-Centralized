namespace ReShadeCentralized.Tests;

[TestClass]
public sealed class TransactionTests {
    [TestMethod]
    public void DisposingUncommittedChangesRestoresFilesAndRegistry() {
        using var ws = new TestWorkspace();
        string recovery = ws.PathOf("Recovery-v2");
        string added = ws.PathOf("new.ini");
        string edited = ws.PathOf("edit.ini");
        string deleted = ws.PathOf("delete.ini");
        File.WriteAllText(edited, "old");
        File.WriteAllText(deleted, "keep");
        var key = new LayerRegistration("HKLM", "64", ws.PathOf("layer.json"));
        ws.Registry.Values[key] = 0;

        using (var tx = new FileTransaction(recovery, "rollback", ws.Registry)) {
            Assert.IsTrue(tx.WriteTextIfAbsent(added, "temporary"));
            Assert.IsTrue(tx.RewriteIfUnchanged(edited, LocalFiles.Hash(edited), "replacement"));
            Assert.IsTrue(tx.DeleteIfUnchanged(deleted, expectedHash: LocalFiles.Hash(deleted)));
            Assert.IsTrue(tx.TrySetRegistry(key, expected: 0, value: null));
            Assert.IsFalse(File.Exists(deleted));
            Assert.IsFalse(ws.Registry.Values.ContainsKey(key));
        }

        Assert.IsFalse(File.Exists(added));
        Assert.AreEqual("old", File.ReadAllText(edited));
        Assert.AreEqual("keep", File.ReadAllText(deleted));
        Assert.AreEqual(0, ws.Registry.Values[key]);
        Assert.IsEmpty(Directory.GetFileSystemEntries(recovery));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PendingReplacementRecoversOnEitherSideOfPublication(bool published) {
        using var ws = new TestWorkspace();
        string recovery = ws.PathOf("Recovery-v2");
        string path = ws.PathOf("effect.fx");
        File.WriteAllText(path, "old");
        // Simulate process exit by leaving the journal pending instead of disposing the transaction.
        var tx = new FileTransaction(recovery, "replacement");
        Assert.IsNotNull(tx.WriteBytesIfUnchanged(path, LocalFiles.Hash(path), "new"u8.ToArray()));
        string directory = Directory.GetDirectories(recovery).Single();
        var change = TransactionRecovery.ReadJournal(directory).Mutations.Single();
        Assert.IsNotNull(change.StagedPath);
        Assert.AreEqual(Path.GetDirectoryName(path), Path.GetDirectoryName(change.StagedPath));
        if (!published)
            File.Move(path, change.StagedPath);
        File.AppendAllText(Path.Combine(directory, TransactionJournal.EventFileName), "{\"Mutation\":");

        TransactionRecovery.RecoverPending(recovery, ws.Registry);
        TransactionRecovery.RecoverPending(recovery, ws.Registry);

        Assert.AreEqual("old", File.ReadAllText(path));
        Assert.IsFalse(File.Exists(change.StagedPath));
        Assert.IsEmpty(Directory.GetFileSystemEntries(recovery));
    }

    [TestMethod]
    public void RollbackPreservesAnOutsideReplacementWithIdenticalBytes() {
        using var ws = new TestWorkspace();
        string recovery = ws.PathOf("Recovery-v2");
        string path = ws.PathOf("profile.ini");
        string outside = ws.PathOf("outside.ini");
        File.WriteAllText(outside, "same");
        var tx = new FileTransaction(recovery, "install");
        Assert.IsTrue(tx.WriteTextIfAbsent(path, "same"));
        File.Move(outside, path, overwrite: true);

        Assert.ThrowsExactly<IOException>(tx.Dispose);
        Assert.AreEqual("same", File.ReadAllText(path));
        string directory = Directory.GetDirectories(recovery).Single();
        Assert.AreEqual(TransactionJournal.Pending, TransactionRecovery.ReadJournal(directory).Status);
    }

    [TestMethod]
    public void CopiedJournalBlocksReplayBeforeAnyLocalTransactionIsUndone() {
        using var ws = new TestWorkspace();
        string source = ws.PathOf("source", "Recovery-v2");
        string destination = ws.PathOf("copy", "Recovery-v2");
        string path = ws.PathOf("source", "presets", "game", "ReShade.ini");
        // Recovery visits the local journal first and must still check this older journal before replay.
        string copy = ws.CreateDirectory("copy", "Recovery-v2", "20000101-000000-0000000-00000001");
        using (var tx = new FileTransaction(source, "install")) {
            Assert.IsTrue(tx.WriteTextIfAbsent(path, "committed"));
            string directory = Directory.GetDirectories(source).Single();
            foreach (string file in Directory.GetFiles(directory))
                File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
            tx.Commit();
        }
        using var local = new FileTransaction(destination, "local");
        string localPath = ws.PathOf("copy", "pending.ini");
        Assert.IsTrue(local.WriteTextIfAbsent(localPath, "pending"));

        Assert.ThrowsExactly<InvalidDataException>(() => TransactionRecovery.RecoverPending(destination, ws.Registry));
        Assert.AreEqual("committed", File.ReadAllText(path));
        Assert.AreEqual("pending", File.ReadAllText(localPath));
        Assert.IsTrue(File.Exists(Path.Combine(copy, TransactionJournal.JournalFileName)));
    }

    [TestMethod]
    public void ReadOnlyTargetLeavesNoOrphanedBackup() {
        using var ws = new TestWorkspace();
        string recovery = ws.PathOf("Recovery-v2");
        string path = ws.PathOf("protected.fx");
        File.WriteAllText(path, "original");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try {
            using var tx = new FileTransaction(recovery, "update");
            Assert.ThrowsExactly<UnauthorizedAccessException>(() =>
                tx.WriteBytesIfUnchanged(path, LocalFiles.Hash(path), "new"u8.ToArray()));
        } finally {
            File.SetAttributes(path, FileAttributes.Normal);
        }

        Assert.AreEqual("original", File.ReadAllText(path));
        Assert.IsEmpty(Directory.GetFileSystemEntries(recovery));
    }

    [TestMethod]
    public void FailedSnapshotAppendDiscardsOnlyTheUnrecordedBackup() {
        using var ws = new TestWorkspace();
        string recovery = ws.PathOf("Recovery-v2");
        string first = ws.PathOf("first.ini");
        string second = ws.PathOf("second.ini");
        File.WriteAllText(first, "one");
        File.WriteAllText(second, "two");
        using (var tx = new FileTransaction(recovery, "update")) {
            Assert.IsTrue(tx.RewriteIfUnchanged(first, LocalFiles.Hash(first), "changed"));
            string directory = Directory.GetDirectories(recovery).Single();
            using var reader = File.OpenRead(Path.Combine(directory, TransactionJournal.EventFileName));
            Assert.ThrowsExactly<IOException>(() => tx.RewriteIfUnchanged(second, LocalFiles.Hash(second), "changed"));
            Assert.ThrowsExactly<IOException>(tx.Commit);
        }

        Assert.AreEqual("one", File.ReadAllText(first));
        Assert.AreEqual("two", File.ReadAllText(second));
        Assert.IsEmpty(Directory.GetFileSystemEntries(recovery));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void RegistryChangeDuringIntentLoggingIsPreserved(bool create) {
        using var ws = new TestWorkspace();
        var key = new LayerRegistration("HKLM", "64", ws.PathOf("layer.json"));
        int? expected = create ? null : 0;
        var registry = new RegistryProbe(expected) { ChangeOnSecondRead = true };
        using (var tx = new FileTransaction(ws.PathOf("Recovery-v2"), "layer", registry))
            Assert.IsFalse(tx.TrySetRegistry(key, expected, create ? 0 : null));

        Assert.AreEqual(1, registry.Value);
        Assert.AreEqual(0, registry.Writes);
    }

    [TestMethod]
    public void RegistryIntentIsRecoverableIfTheWriteThrowsAfterApplying() {
        using var ws = new TestWorkspace();
        var key = new LayerRegistration("HKLM", "64", ws.PathOf("layer.json"));
        var registry = new RegistryProbe(null) { InterruptFirstWrite = true };
        using (var tx = new FileTransaction(ws.PathOf("Recovery-v2"), "layer", registry)) {
            Assert.ThrowsExactly<IOException>(() => tx.TrySetRegistry(key, expected: null, value: 0));
            Assert.AreEqual(0, registry.Value);
        }

        Assert.IsNull(registry.Value);
        Assert.AreEqual(2, registry.Writes);
    }

    private sealed class RegistryProbe(int? initial) : ILayerRegistry {
        public int? Value { get; private set; } = initial;
        public int Writes { get; private set; }
        public bool ChangeOnSecondRead { get; init; }
        public bool InterruptFirstWrite { get; init; }
        private int reads;

        public IEnumerable<LayerRegistration> Enumerate() => [];

        public int? Read(LayerRegistration key) {
            if (++reads == 2 && ChangeOnSecondRead)
                Value = 1;
            return Value;
        }

        public void Write(LayerRegistration key, int? value) {
            Value = value;
            if (++Writes == 1 && InterruptFirstWrite)
                throw new IOException("Simulated interruption after write.");
        }
    }
}
