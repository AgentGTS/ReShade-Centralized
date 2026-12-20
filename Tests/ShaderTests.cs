namespace ReShadeCentralized.Tests;

[TestClass]
public sealed class ShaderTests {
    [TestMethod]
    [DataRow("PresetPath")]
    [DataRow("StartupPresetPath")]
    [DataRow("PresetShortcutPaths")]
    public async Task PurgePreservesReferencedPresetsUntilMovedOutsideShaderTree(string key) {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        GameProfile game = ws.AddGame(state, "Example");
        string config = ConfigurationService.ConfigPath(game);
        string preset = Path.Combine(state.Paths.ShaderRoot, "Custom.ini");
        string effect = Path.Combine(state.Paths.Shaders, "Tone.fx");
        File.WriteAllText(preset, "Techniques=Tone@Tone.fx");
        File.WriteAllText(effect, "original shader");
        File.WriteAllText(config, $"[GENERAL]\n{key}={IniDocument.Join([preset])}\n");
        using var storage = await ws.OpenStorageAsync(state);
        using var downloads = new Downloads();
        var library = new ShaderLibrary(storage, downloads);

        IOException error = await Assert.ThrowsAsync<IOException>(() => library.PurgeShaderFolderAsync(null, default));
        StringAssert.Contains(error.Message, preset);
        Assert.AreEqual("original shader", File.ReadAllText(effect));
        Assert.AreEqual("Techniques=Tone@Tone.fx", File.ReadAllText(preset));

        string moved = Path.Combine(game.Directory, "Custom.ini");
        File.Move(preset, moved);
        File.WriteAllText(config, $"[GENERAL]\n{key}={IniDocument.Join([moved])}\n");
        await library.PurgeShaderFolderAsync(null, default);
        Assert.IsFalse(File.Exists(effect));
        Assert.AreEqual("Techniques=Tone@Tone.fx", File.ReadAllText(moved));
    }

    [TestMethod]
    public async Task ConflictInSecondPackageStopsAllRemovalsBeforeSavingSelection() {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        GameProfile game = ws.AddGame(state, "Example");
        var first = new ShaderPackage { Id = "first", Name = "First" };
        var second = new ShaderPackage { Id = "second", Name = "Second" };
        Install(ws, state, first, "Shaders/First.fx");
        Install(ws, state, second, "Shaders/Second.fx");
        string preset = Path.Combine(state.Paths.Shaders, second.Id, "Custom.ini");
        File.WriteAllText(preset, "Techniques=Second@Second.fx");
        File.WriteAllText(ConfigurationService.ConfigPath(game),
            $"[GENERAL]\nPresetShortcutPaths=Other.ini\nPresetShortcutPaths={IniDocument.Join([preset])}\n");
        using var storage = await ws.OpenStorageAsync(state);
        using var downloads = new Downloads();
        var library = new ShaderLibrary(storage, downloads);
        ManagerState loaded = storage.RequireState();
        var catalog = new[] { first, second }.ToDictionary(p => p.Id);
        var plan = new ShaderSelectionPlan(loaded, catalog, [], loaded.Packages);

        IOException error = await Assert.ThrowsAsync<IOException>(() =>
            library.ApplyShaderSelectionAsync(plan, null, default, removalsConfirmed: true));

        StringAssert.Contains(error.Message, preset);
        Assert.AreSame(loaded, storage.RequireState());
        Assert.IsTrue(File.Exists(Path.Combine(state.Paths.Shaders, first.Id, "First.fx")));
        Assert.IsTrue(File.Exists(preset));
    }

    [TestMethod]
    public void ScreenshotOnlyUpdateCannotReplaceInstalledEffectsEvenWithoutACatalogList() {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        var package = new ShaderPackage { Id = "tone", Name = "Tone" };
        InstalledPackage original = Install(ws, state, package, "Shaders/Tone.fx");

        Assert.ThrowsExactly<InvalidDataException>(() => Install(ws, state, package, "docs/screenshot.png"));

        Assert.AreSame(original, state.Packages.Single());
        Assert.AreEqual("Shaders/Tone.fx", File.ReadAllText(Path.Combine(state.Paths.Shaders, package.Id, "Tone.fx")));
        Assert.IsFalse(Directory.Exists(Path.Combine(state.Paths.Textures, package.Id)));
        InstalledPackage renamed = Install(ws, state, package, "Shaders/Renamed.fx");
        Assert.IsTrue(ShaderFiles.IsPackageComplete(renamed, state.Paths));
        Assert.IsFalse(File.Exists(Path.Combine(state.Paths.Shaders, package.Id, "Tone.fx")));
    }

    [TestMethod]
    public void FreshInstallRequiresAdvertisedEffectsButAcceptsTextureAndIncludePackages() {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        var effects = new ShaderPackage { Id = "tone", Name = "Tone", EffectFiles = ["Tone.fx"] };
        Assert.ThrowsExactly<InvalidDataException>(() => Install(ws, state, effects, "docs/screenshot.png"));
        Assert.IsEmpty(state.Packages);

        var textures = new ShaderPackage { Id = "textures", Name = "Textures" };
        var includes = new ShaderPackage {
            Id = "includes",
            Name = "Headers",
            EffectFiles = ["Demo.fx"],
            DeniedEffects = ["Demo.fx"]
        };
        InstalledPackage texture = Install(ws, state, textures, "Textures/Lut.png");
        InstalledPackage header = Install(ws, state, includes, "Shaders/Common.fxh", "Shaders/Demo.fx");
        Assert.AreEqual("textures/Lut.png", texture.Files.Keys.Single());
        Assert.AreEqual("shaders/Common.fxh", header.Files.Keys.Single());
    }

    [TestMethod]
    public void StartupPresetAndProfileSearchPathsDetermineWarnings() {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        GameProfile game = ws.AddGame(state, "Example");
        var package = new ShaderPackage { Id = "tone", Name = "Tone Pack" };
        Install(ws, state, package, "Shaders/Tone.fx");
        File.WriteAllText(Path.Combine(game.Directory, "Last.ini"), "Techniques=Tone@Tone.fx");
        File.WriteAllText(Path.Combine(game.Directory, "Start.ini"), "Techniques=Tone@Tone.fx\nTechniques=New@New.fx");
        var sources = PresetShaderCheck.PackageSources(state, []);
        var index = new PresetShaderCheck.EffectIndex();
        string central = IniDocument.Join([Path.Combine(state.Paths.Shaders, "**")]);
        string external = ws.CreateDirectory("Custom, effects");
        File.WriteAllText(Path.Combine(ws.CreateDirectory("Custom, effects", "Nested"), "New.fx"), "new shader");

        string Warning(string settings) {
            File.WriteAllText(ConfigurationService.ConfigPath(game), $"[GENERAL]\nPresetPath=Last.ini\n{settings}");
            return PresetShaderCheck.GetWarning(game, index, sources);
        }

        string current = $"EffectSearchPaths={central}\n";
        string startup = current + "StartupPresetPath=Start.ini\n";
        Assert.AreEqual("", Warning(current));
        StringAssert.Contains(Warning(startup), "New.fx");
        StringAssert.Contains(Warning($"EffectSearchPaths={IniDocument.Join([external])}"), "Tone Pack");
        StringAssert.Contains(Warning(startup + $"EffectSearchPaths={IniDocument.Join([external])}"), "New.fx");
        string recursive = IniDocument.Join([Path.Combine(external, "**")]);
        Assert.AreEqual("", Warning(startup + $"EffectSearchPaths={recursive}"));
    }

    [TestMethod]
    public void UnavailableSearchRootIsReportedOnlyForUnresolvedEffects() {
        using var ws = new TestWorkspace();
        GameProfile game = ws.AddGame(ws.CreateState(), "Example");
        File.WriteAllText(ConfigurationService.ConfigPath(game), "[GENERAL]\nEffectSearchPaths=Offline,.\n");
        string preset = ConfigurationService.DefaultPresetPath(game);
        File.WriteAllText(preset, "Techniques=Tone@Tone.fx");
        StringAssert.Contains(PresetShaderCheck.GetWarning(game, new PresetShaderCheck.EffectIndex()), "Offline");

        File.WriteAllText(Path.Combine(game.Directory, "Tone.fx"), "shader");
        Assert.AreEqual("", PresetShaderCheck.GetWarning(game, new PresetShaderCheck.EffectIndex()));
    }

    private static InstalledPackage Install(
        TestWorkspace ws, ManagerState state, ShaderPackage package, params string[] files) {
        string extracted = ws.CreateDirectory("staging", Guid.NewGuid().ToString("N"));
        foreach (string file in files) {
            string path = Path.Combine(extracted, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file);
        }

        using var transaction = new FileTransaction(ws.PathOf("recovery"), "Test shader install");
        InstalledPackage installed = ShaderFiles.InstallExtracted(package, extracted, state, transaction, default);
        transaction.Commit();
        return installed;
    }
}
