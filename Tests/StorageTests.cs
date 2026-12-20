using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReShadeCentralized.Tests;

[TestClass]
public sealed class StorageTests {
    [TestMethod]
    public async Task CancellingBeforeCommitRollsBackFilesAndKeepsTheLastSavedState() {
        using var ws = new TestWorkspace();
        using var storage = await ws.OpenStorageAsync(ws.CreateState());
        using var cancel = new CancellationTokenSource();
        ManagerState before = storage.RequireState();
        string hash = LocalFiles.Hash(storage.Store.StatePath);
        string newFile = ws.PathOf("store", "pending.ini");

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            storage.ChangeSyncAsync("Cancelled change", (state, tx) => {
                state.SelectedPackages.Add("pending");
                Assert.IsTrue(tx.WriteTextIfAbsent(newFile, "temporary"));
                cancel.Cancel();
            }, cancel.Token));

        Assert.IsFalse(File.Exists(newFile));
        Assert.AreSame(before, storage.RequireState());
        Assert.IsEmpty(before.SelectedPackages);
        Assert.AreEqual(hash, LocalFiles.Hash(storage.Store.StatePath));
        Assert.IsEmpty(Directory.GetFileSystemEntries(storage.Store.Recovery));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OpeningMidInstallCopyLeavesCommittedSourceAndCopiedJournalUntouched(bool copySettings) {
        using var ws = new TestWorkspace();
        using var source = ws.CreateStorage();
        await source.OpenAsync(ws.PathOf("store"), CancellationToken.None);
        string copy = ws.CreateDirectory("copy");

        await source.ChangeSyncAsync("Create profile", (state, transaction) => {
            ws.AddGame(state, "Example");
            ConfigurationService.Update(state, state.Games.Single(), transaction);

            // Snapshot the pending transaction before its source commits and cleans up the journal.
            string journal = Directory.GetDirectories(source.Store.Recovery).Single();
            string destination = ws.CreateDirectory("copy", "Recovery-v2", Path.GetFileName(journal));
            foreach (string file in Directory.GetFiles(journal))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
            if (copySettings)
                File.Copy(source.Store.StatePath, Path.Combine(copy, "ReShadeCentralized.json"));
        }, CancellationToken.None);

        GameProfile game = source.RequireState().Games.Single();
        string config = ConfigurationService.ConfigPath(game);
        string preset = ConfigurationService.DefaultPresetPath(game);
        string[] files = [
            config, preset, source.Store.StatePath, ws.PathOf("app", "CentralStorage.txt"),
            .. Directory.GetFiles(copy, "*", SearchOption.AllDirectories)
        ];
        var originals = files.ToDictionary(file => file, File.ReadAllBytes);

        using var candidate = ws.CreateStorage();
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => candidate.OpenAsync(copy, CancellationToken.None));

        Assert.IsNull(candidate.State);
        foreach (var (file, bytes) in originals)
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(file), file);
    }

    [TestMethod]
    [DataRow("trailing")]
    [DataRow("nested")]
    [DataRow("executable")]
    public void EquivalentGameFoldersAndOverlappingProfilesAreRejected(string alias) {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        ws.AddGame(state, "First");
        ws.AddGame(state, "Second");
        GameProfile first = state.Games[0];
        GameProfile second = state.Games[1];
        if (alias == "executable")
            second.Executable = Path.Combine(Path.GetDirectoryName(first.Executable)!, "sub", "..", "Second.exe");
        else if (alias == "nested")
            second.Directory = Path.Combine(first.Directory, "child");
        else
            second.Directory = first.Directory + "\\";

        string json = JsonSerializer.Serialize(state, ManagerState.Json);
        Assert.ThrowsExactly<InvalidDataException>(() => StateMigration.Read(json, state.Paths.Root, out _));
    }

    [TestMethod]
    public async Task CamelCaseSettingsPreserveGameAndOriginalBackup() {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        ws.AddGame(state, "Example");
        string path = ws.PathOf("store", "ReShadeCentralized.json");
        byte[] original = JsonSerializer.SerializeToUtf8Bytes(state, new JsonSerializerOptions(ManagerState.Json) {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        File.WriteAllBytes(path, original);

        using var storage = ws.CreateStorage();
        await storage.OpenAsync(state.Paths.Root, CancellationToken.None);

        GameProfile expected = state.Games.Single();
        Assert.AreEqual(expected.Id, storage.RequireState().Games.Single().Id);
        var saved = JsonSerializer.Deserialize<ManagerState>(File.ReadAllBytes(path), ManagerState.Json)!;
        Assert.AreEqual(expected.Executable, saved.Games.Single().Executable);
        string backup = Directory.GetFiles(ws.PathOf("store", "Backups")).Single();
        CollectionAssert.AreEqual(original, File.ReadAllBytes(backup));
    }

    [TestMethod]
    public async Task ConflictingSettingsAreRejectedWithoutRewritingTheManifest() {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        ws.AddGame(state, "Example");
        JsonObject document = JsonSerializer.SerializeToNode(state, ManagerState.Json)!.AsObject();
        document["games"] = new JsonArray();
        string original = document.ToJsonString();
        string path = ws.PathOf("store", "ReShadeCentralized.json");
        File.WriteAllText(path, original);

        using var storage = ws.CreateStorage();
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            storage.OpenAsync(state.Paths.Root, CancellationToken.None));
        Assert.AreEqual(original, File.ReadAllText(path));
        Assert.IsFalse(File.Exists(ws.PathOf("store", StorageLease.FileName)));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RejectedFolderRetainsItsOriginalFiles(bool existingLock) {
        using var ws = new TestWorkspace();
        string folder = ws.CreateDirectory("unrelated");
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "keep");
        if (existingLock)
            File.WriteAllText(Path.Combine(folder, StorageLease.FileName), "");
        string[] before = Directory.GetFileSystemEntries(folder);

        using var storage = ws.CreateStorage();
        await Assert.ThrowsExactlyAsync<IOException>(() => storage.OpenAsync(folder, CancellationToken.None));
        CollectionAssert.AreEquivalent(before, Directory.GetFileSystemEntries(folder));
        Assert.AreEqual("keep", File.ReadAllText(Path.Combine(folder, "notes.txt")));
    }

    [TestMethod]
    public void SharePathsAcceptSubfoldersAndRejectTraversalWithoutAccessingTheNetwork() {
        const string unc = @"\\server\share\folder";
        Assert.AreEqual(unc, LocalFiles.ContainedAbsolutePath(unc));
        Assert.AreEqual(unc, LocalFiles.ContainedAbsolutePath("//server/share/folder"));
        Assert.ThrowsExactly<InvalidDataException>(() => LocalFiles.ContainedAbsolutePath(@"\\server\share"));
        Assert.ThrowsExactly<InvalidDataException>(() => LocalFiles.ContainedAbsolutePath(@"\\server\share\..\dir"));

        using var ws = new TestWorkspace();
        string directory = ws.CreateDirectory("Recovery-v2", "journal");
        string file = Path.Combine(unc, "ReShade.ini");
        FileTransaction.WriteJournal(Path.Combine(directory, TransactionJournal.JournalFileName), new() {
            RecoveryDirectory = ws.PathOf("Recovery-v2"),
            Files = [new FileSnapshot { Path = file }]
        });
        Assert.AreEqual(file, TransactionRecovery.ReadJournal(directory).Files.Single().Path);
    }

    [TestMethod]
    public async Task RetryRevalidatesDiskAndAllowsSelectingAnotherFolder() {
        using var ws = new TestWorkspace();
        using var storage = ws.CreateStorage();
        await storage.OpenAsync(ws.PathOf("store"), CancellationToken.None);
        storage.ResetForRetry();
        File.WriteAllText(ws.PathOf("store", "ReShadeCentralized.json"), "invalid json");

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => storage.OpenAsync(null, CancellationToken.None));
        Assert.IsNull(storage.State);
        await storage.OpenAsync(ws.PathOf("other"), CancellationToken.None);
        Assert.AreEqual(ws.PathOf("other"), storage.RequireState().Paths.Root);
    }

    [TestMethod]
    public async Task LegacyStoreKeepsInstalledPackagesSelectedAcrossReopen() {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        state.SchemaVersion = 3;
        state.Packages.Add(new InstalledPackage { Id = "legacy" });
        string path = ws.PathOf("store", "ReShadeCentralized.json");
        File.WriteAllText(path, JsonSerializer.Serialize(state, ManagerState.Json));
        using (var storage = ws.CreateStorage())
            await storage.OpenAsync(state.Paths.Root, CancellationToken.None);

        using var reopened = ws.CreateStorage();
        await reopened.OpenAsync(null, CancellationToken.None);
        Assert.AreEqual(StateStore.CurrentSchemaVersion, reopened.RequireState().SchemaVersion);
        Assert.AreEqual("legacy", reopened.RequireState().SelectedPackages.Single());
        Assert.HasCount(1, Directory.GetFiles(ws.PathOf("store", "Backups")));
    }
}
