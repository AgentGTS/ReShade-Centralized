namespace ReShadeCentralized.Tests;

[TestClass]
public sealed class GameTests {
    private const string Preset = "Techniques=Tone@Tone.fx\n";

    [TestMethod]
    public void ReplacementNeedsConsentForTheExactReviewedFiles() {
        using var ws = new TestWorkspace();
        GameProfile game = ws.AddGame(ws.CreateState(), "Game");
        var link = new OwnedLink(ws.PathOf("games", "Game", "ReShade.ini"), ConfigurationService.ConfigPath(game));
        var file = new InstallationLink(link, true, null, LocalFiles.HashText("reviewed"));
        var plan = new InstallationPlan(game.Executable, game.Api, game.Build, game.Architecture,
            game.Directory, [file], [], [], null, null, null);
        var changed = plan with { Links = [file with { ExpectedHash = LocalFiles.HashText("edited") }] };

        Assert.Contains(GameFiles.ReplacementWarning, plan.Describe());
        Assert.DoesNotContain(GameFiles.ReplacementWarning, plan.Describe(includeReplacementWarning: false));
        Assert.ThrowsExactly<IOException>(() => InstallationPlanner.ValidatePlan(plan, null, true));
        Assert.ThrowsExactly<IOException>(() => InstallationPlanner.ValidatePlan(plan, plan, false));
        Assert.ThrowsExactly<IOException>(() => InstallationPlanner.ValidatePlan(changed, plan, true));
        InstallationPlanner.ValidatePlan(plan, plan, true);
    }

    [TestMethod]
    [DataRow("PresetPath")]
    [DataRow("StartupPresetPath")]
    [DataRow("PresetShortcutPaths")]
    public void UnregisterPreservesTheSharedPresetAndRemovesThePrivateOne(string key) {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        GameProfile owner = ws.AddGame(state, "Owner");
        GameProfile other = ws.AddGame(state, "Other");
        string shared = ConfigurationService.DefaultPresetPath(owner);
        string unshared = Path.Combine(owner.Directory, "Private.ini");
        File.WriteAllText(shared, Preset);
        File.WriteAllText(unshared, Preset);
        File.WriteAllText(ConfigurationService.ConfigPath(owner), "[GENERAL]\nPresetPath=Private.ini\n");
        string relative = IniDocument.Join([Path.GetRelativePath(other.Directory, shared)]);
        string shortcuts = key == "PresetShortcutPaths"
            ? "PresetShortcutKeys=70,0,0,0,71,0,0,0\nPresetShortcutPaths=First.ini\n" : "";
        File.WriteAllText(ConfigurationService.ConfigPath(other), $"[GENERAL]\n{shortcuts}{key}={relative}\n");

        using var transaction = new FileTransaction(ws.PathOf("recovery"), "Unregister");
        UnregisterResult result = GameRemoval.Remove(state, owner, transaction);
        transaction.Commit();

        Assert.Contains(shared, result.PreservedFiles);
        Assert.AreEqual(Preset, File.ReadAllText(shared));
        Assert.IsFalse(File.Exists(unshared));
    }

    [TestMethod]
    public void UnregisterKeepsPresetWhenAnotherConfigurationCannotBeChecked() {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        GameProfile owner = ws.AddGame(state, "Owner");
        GameProfile other = ws.AddGame(state, "Other");
        string preset = ConfigurationService.DefaultPresetPath(owner);
        File.WriteAllText(preset, Preset);
        File.WriteAllBytes(ConfigurationService.ConfigPath(other), [0, 0, 0]);

        using var transaction = new FileTransaction(ws.PathOf("recovery"), "Unregister");
        UnregisterResult result = GameRemoval.Remove(state, owner, transaction);
        transaction.Commit();

        Assert.Contains(preset, result.PreservedFiles);
        Assert.AreEqual(Preset, File.ReadAllText(preset));
    }

    [TestMethod]
    public void ImportFallsBackToAValidDefaultWhenNoPresetIsSelected() {
        using var ws = new TestWorkspace();
        string fallback = ws.PathOf("ReShadePreset.ini");
        File.WriteAllText(fallback, "[GENERAL]\nPerformanceMode=0\n");
        Assert.IsNull(ConfigurationService.ImportPreset(new IniDocument(), ws.Root));

        File.WriteAllText(fallback, Preset);
        Assert.AreEqual(fallback, ConfigurationService.ImportPreset(new IniDocument(), ws.Root));
        var config = new IniDocument("[GENERAL]\nPresetPath=Custom.ini\n");
        Assert.AreEqual(fallback, ConfigurationService.ImportPreset(config, ws.Root));

        string custom = ws.PathOf("Custom.ini");
        File.WriteAllText(custom, Preset);
        Assert.AreEqual(custom, ConfigurationService.ImportPreset(config, ws.Root));
    }

    [TestMethod]
    public void ImportRebasesStartupAndShortcutsAndRedirectsReferencesToTheCopiedPreset() {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        GameProfile game = ws.AddGame(state, "Game");
        string folder = Path.GetDirectoryName(game.Executable)!;
        string source = Directory.CreateDirectory(Path.Combine(folder, "Original")).FullName;
        string selected = Path.Combine(source, "Selected.ini");
        string other = Path.Combine(source, "Other.ini");
        File.WriteAllText(selected, Preset);
        File.WriteAllText(other, Preset);
        const string initial = """
            [INSTALL]
            BasePath=.\Original
            [GENERAL]
            PresetPath=Selected.ini
            StartupPresetPath=.\Other.ini
            PresetShortcutPaths=Other.ini
            PresetShortcutPaths=.\Selected.ini
            """;
        string? imported = ConfigurationService.ImportPreset(new IniDocument(initial), folder);
        Assert.AreEqual(selected, imported);
        string copy = ConfigurationService.DefaultPresetPath(game);
        File.Copy(selected, copy);

        using var transaction = new FileTransaction(ws.PathOf("recovery"), "Import");
        ConfigurationService.Update(state, game, transaction, initial, importedPresetPath: imported);
        transaction.Commit();

        IniDocument config = ConfigurationService.ReadConfiguration(ConfigurationService.ConfigPath(game));
        Assert.AreEqual(copy, ConfigurationService.SelectedPreset(config, game.Directory));
        Assert.AreEqual(other, ConfigurationService.EffectivePreset(config, game.Directory));
        string[] shortcuts = config.GetList("GENERAL", "PresetShortcutPaths");
        Assert.HasCount(2, shortcuts);
        Assert.AreEqual(other, shortcuts[0]);
        Assert.AreEqual(copy, shortcuts[1]);
    }

    [TestMethod]
    public void MovingGameDropsGeneratedSearchPathAndRetainsManualLocalPath() {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        GameProfile game = ws.AddGame(state, "Old");
        string old = Path.GetDirectoryName(game.Executable)!;
        string shaders = Directory.CreateDirectory(Path.Combine(old, "reshade-shaders", "Shaders")).FullName;
        string textures = Directory.CreateDirectory(Path.Combine(old, "reshade-shaders", "Textures")).FullName;
        string manual = Path.Combine(textures, "**");
        using (var install = new FileTransaction(ws.PathOf("recovery"), "Install")) {
            string initial = "[GENERAL]\nTextureSearchPaths=" + IniDocument.Join([manual]);
            ConfigurationService.Update(state, game, install, initial);
            install.Commit();
        }

        GameProfile moved = game.Clone();
        moved.Executable = Path.Combine(ws.CreateDirectory("New"), "Game.exe");
        string current = ws.CreateDirectory("New", "reshade-shaders", "Shaders");
        using var repair = new FileTransaction(ws.PathOf("recovery"), "Move");
        ConfigurationService.Update(state, moved, repair);
        repair.Commit();

        IniDocument config = ConfigurationService.ReadConfiguration(ConfigurationService.ConfigPath(moved));
        string[] paths = config.GetList("GENERAL", "EffectSearchPaths");
        Assert.Contains(Path.Combine(current, "**"), paths);
        Assert.DoesNotContain(Path.Combine(shaders, "**"), paths);
        Assert.Contains(manual, config.GetList("GENERAL", "TextureSearchPaths"));
    }

    [TestMethod]
    [DataRow(RenderApi.DXGI, "", true)]
    [DataRow(RenderApi.DXGI, "d3d9.dll", true)]
    [DataRow(RenderApi.DXGI, "dxgi.dll", false)]
    [DataRow(RenderApi.DXGI, "d3d10.dll", false)]
    [DataRow(RenderApi.DXGI, "D3D11.DLL", false)]
    [DataRow(RenderApi.DXGI, "d3d12.dll", false)]
    [DataRow(RenderApi.Vulkan, "", false)]
    public void InstallationHealthChecksTheRequiredInjectorRole(RenderApi api, string proxy, bool missing) {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        GameProfile game = ws.AddGame(state, "Game", api);
        string folder = Path.GetDirectoryName(game.Executable)!;
        game.Links.Add(new(Path.Combine(folder, "ReShade.ini"), ConfigurationService.ConfigPath(game)));
        if (proxy.Length > 0) {
            string target = GameFiles.RuntimePath(state.Paths, game.Build, game.Architecture);
            game.Links.Add(new(Path.Combine(folder, proxy), target));
        }

        // The link files are deliberately absent. Missing records have a separate diagnostic.
        string? warning = InstallationInspection.GetInstallationWarning(state.Paths, game, new());
        Assert.IsNotNull(warning);
        Assert.AreEqual(missing, warning.Contains("No valid injector link"));
        Assert.DoesNotContain("No valid ReShade.ini link", warning);
    }

    [TestMethod]
    public void InstallationHealthRequiresAConfigurationRecordEvenWithAProxy() {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        GameProfile game = ws.AddGame(state, "Game");
        game.Links.Add(GameFiles.ExpectedLinks(state.Paths, game)
            .Single(link => Path.GetExtension(link.Path) == ".dll"));

        string? warning = InstallationInspection.GetInstallationWarning(state.Paths, game, new());

        Assert.IsNotNull(warning);
        Assert.Contains("No valid ReShade.ini link", warning);
        Assert.DoesNotContain("No valid injector link", warning);
    }
}
