namespace ReShadeCentralized.Tests;

[TestClass]
public sealed class VulkanTests {
    [TestMethod]
    public void AppListReadsRepeatedKeysAndDecodesEscapedCommasPerLine() {
        var ini = new IniDocument("Apps=\nApps=C:\\One.exe,\nApps=C:\\Two,,Three.exe,C:\\Four.exe\n" +
            "[Other]\nApps=C:\\Ignored.exe\n");

        CollectionAssert.AreEqual(new[] { @"C:\One.exe", @"C:\Two,Three.exe", @"C:\Four.exe" },
            VulkanService.ReadAppEntries(ini));
    }

    [TestMethod]
    public void LaterConsumerBlocksRemovalEvenWhenFirstAppsRowIsEmpty() {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        LayerRegistration layer = RegisterOwnedLayer(ws, state);
        string list = ws.PathOf("store", "Vulkan", "ReShadeApps.ini");
        const string original = "Apps=\nApps=C:\\Other.exe\n";
        File.WriteAllText(list, original);
        using var tx = new FileTransaction(ws.PathOf("recovery"), "Remove layers", ws.Registry);

        var error = Assert.ThrowsExactly<InvalidOperationException>(() =>
            new VulkanService(ws.Registry).RemoveOwnedRegistrations(state, tx));

        Assert.Contains(@"C:\Other.exe", error.Message);
        Assert.AreEqual(original, File.ReadAllText(list));
        Assert.AreEqual(0, ws.Registry.Values[layer]);
        Assert.AreEqual(layer, state.OwnedVulkanRegistrations.Single());
    }

    [TestMethod]
    public void RemovalKeepsExternalRegistrationAndOwnedRuntimeFiles() {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        LayerRegistration owned = RegisterOwnedLayer(ws, state);
        var external = new LayerRegistration("HKLM", "32", ws.PathOf("external", "ReShade32.json"));
        ws.Registry.Values.Add(external, 0);
        using var tx = new FileTransaction(ws.PathOf("recovery"), "Remove layers", ws.Registry);

        var result = new VulkanService(ws.Registry).RemoveOwnedRegistrations(state, tx);
        tx.Commit();

        Assert.AreEqual(1, result.RemovedCount);
        Assert.AreEqual(external, ws.Registry.Values.Keys.Single());
        Assert.IsEmpty(state.OwnedVulkanRegistrations);
        Assert.IsFalse(state.VulkanManaged);
        Assert.IsTrue(File.Exists(owned.Manifest));
        Assert.IsTrue(File.Exists(Path.ChangeExtension(owned.Manifest, ".dll")));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public void RemovalPreservesRegistrationDisabledDuringValidation(int changeAfterRead) {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        LayerRegistration layer = RegisterOwnedLayer(ws, state);
        var registry = new DisablingRegistry(ws.Registry, changeAfterRead);
        using var tx = new FileTransaction(ws.PathOf("recovery"), "Remove layers", registry);

        var result = new VulkanService(registry).RemoveOwnedRegistrations(state, tx);
        tx.Commit();

        Assert.AreEqual(0, result.RemovedCount);
        Assert.AreEqual(1, ws.Registry.Values[layer]);
        Assert.AreEqual(layer, state.OwnedVulkanRegistrations.Single());
        Assert.Contains(layer.Manifest, result.Preserved.Single());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void UnregisterDetachesOnlyThisGameFromStaleListAndReportsPath(bool switchingApi) {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        GameProfile game = ws.AddGame(state, "First", RenderApi.Vulkan);
        GameProfile other = ws.AddGame(state, "Second", RenderApi.Vulkan);
        string path = Path.Combine(ws.CreateDirectory("old"), "ReShadeApps.ini");
        string original = "Apps=" + IniDocument.Join([game.Executable, other.Executable]);
        File.WriteAllText(path, original);
        state.OwnedVulkanApps.Add(new(path, game.Executable));
        var retained = new VulkanAppEntry(path, other.Executable);
        state.OwnedVulkanApps.Add(retained);
        state.Games.Remove(game);
        var messages = new List<string>();
        UnregisterResult? result = switchingApi ? null : new();
        using var tx = new FileTransaction(ws.PathOf("recovery"), "Unregister", ws.Registry, messages.Add);

        new VulkanService(ws.Registry).UnregisterGame(state, game, tx, result);
        tx.Commit();

        Assert.AreEqual(original, File.ReadAllText(path));
        Assert.AreEqual(retained, state.OwnedVulkanApps.Single());
        Assert.Contains(path, (result?.PreservedFiles ?? messages).Single());
    }

    [TestMethod]
    public void InspectionNeverSubstitutesPreferredBuildForUnverifiedOrMissingLayers() {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        state.VulkanBuild = RuntimeBuild.FullAddon;
        GameProfile game = ws.AddGame(state, "Example", RenderApi.Vulkan);
        ws.AddGame(state, "Other", RenderApi.DXGI);
        LayerRegistration layer = RegisterOwnedLayer(ws, state);
        File.WriteAllText(layer.Manifest, "invalid manifest");

        VulkanInspection report = new VulkanService(ws.Registry).Inspect(state);

        Assert.IsFalse(report.IsApplied);
        Assert.IsNull(report.BuildFor(CpuArchitecture.X86));
        Assert.IsNull(report.BuildFor(CpuArchitecture.X64));
        Assert.AreEqual(game.Executable, report.Consumers.Single());
        Assert.IsNotNull(report.Error);
        Assert.Contains(layer.Manifest, report.Error);
        Assert.AreEqual(0, ws.Registry.Values[layer]);
    }

    private static LayerRegistration RegisterOwnedLayer(TestWorkspace ws, ManagerState state) {
        string directory = ws.CreateDirectory("store", "Vulkan");
        state.VulkanLayerDirectory = directory;
        state.VulkanManaged = true;
        var layer = new LayerRegistration("HKLM", "64", Path.Combine(directory, "ReShade64.json"));
        state.OwnedVulkanRegistrations.Add(layer);
        ws.Registry.Values.Add(layer, 0);
        foreach (string file in new[] { layer.Manifest, Path.ChangeExtension(layer.Manifest, ".dll") }) {
            File.WriteAllText(file, "{}");
            state.VulkanLayerFiles.Add(file, LocalFiles.Hash(file));
        }
        return layer;
    }

    private sealed class DisablingRegistry(ILayerRegistry inner, int changeAfterRead) : ILayerRegistry {
        private int reads;
        public IEnumerable<LayerRegistration> Enumerate() => inner.Enumerate();
        public void Write(LayerRegistration key, int? value) => inner.Write(key, value);

        public int? Read(LayerRegistration key) {
            int? value = inner.Read(key);
            if (++reads == changeAfterRead)
                inner.Write(key, 1);
            return value;
        }
    }
}
