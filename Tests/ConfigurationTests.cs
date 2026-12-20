namespace ReShadeCentralized.Tests;

[TestClass]
public sealed class ConfigurationTests {
    [TestMethod]
    [DataRow(null, "5", "1")]
    [DataRow("[GENERAL]\nPerformanceMode=0", "5", "1")]
    [DataRow("[OVERLAY]\nTutorialProgress=2", "2", "1")]
    [DataRow("[GENERAL]\nSkipLoadingDisabledEffects=0", "5", "0")]
    [DataRow("[GENERAL]\nSkipLoadingDisabledEffects=0\n[OVERLAY]\nTutorialProgress=4", "4", "0")]
    public void RegistrationFillsMissingDefaultsWithoutOverridingPreferences(
        string? imported, string tutorial, string enabledOnly) {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        GameProfile game = ws.AddGame(state, "Example, 1");

        using var tx = new FileTransaction(ws.PathOf("recovery"), "Register");
        ConfigurationService.Update(state, game, tx, imported);
        tx.Commit();

        IniDocument ini = ConfigurationService.ReadConfiguration(ConfigurationService.ConfigPath(game));
        Assert.AreEqual(tutorial, ini.GetList("OVERLAY", "TutorialProgress").Single());
        Assert.AreEqual(enabledOnly, ini.GetList("GENERAL", "SkipLoadingDisabledEffects").Single());
        Assert.AreEqual("36,0,0,0", ini.Get("INPUT", "KeyOverlay"));
        Assert.AreEqual(ConfigurationService.DefaultPresetPath(game),
            ConfigurationService.SelectedPreset(ini, game.Directory));
    }

    [TestMethod]
    public void BulkRefreshKeepsCustomSettingsAndSkipsByteIdenticalLockedProfiles() {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        GameProfile unchanged = ws.AddGame(state, "First");
        GameProfile edited = ws.AddGame(state, "Second");
        string recovery = ws.PathOf("recovery");
        using (var setup = new FileTransaction(recovery, "Create profiles")) {
            ConfigurationService.UpdateAll(state, setup, CancellationToken.None);
            setup.Commit();
        }

        string first = ConfigurationService.ConfigPath(unchanged);
        string second = ConfigurationService.ConfigPath(edited);
        File.WriteAllText(second, "[GENERAL]\nPerformanceMode=1\nSkipLoadingDisabledEffects=0\n[OTHER]\nKeep=1");
        using var reader = File.OpenRead(first);
        using var tx = new FileTransaction(recovery, "Refresh");
        ConfigurationService.UpdateAll(state, tx, CancellationToken.None);
        var journal = TransactionRecovery.ReadJournal(Directory.GetDirectories(recovery).Single());
        Assert.AreEqual(second, journal.Files.Single().Path);
        tx.Commit();

        IniDocument ini = ConfigurationService.ReadConfiguration(second);
        Assert.AreEqual("5", ini.Get("OVERLAY", "TutorialProgress"));
        Assert.AreEqual("0", ini.Get("GENERAL", "SkipLoadingDisabledEffects"));
        Assert.AreEqual("1", ini.Get("GENERAL", "PerformanceMode"));
        Assert.AreEqual("1", ini.Get("OTHER", "Keep"));
    }

    [TestMethod]
    public void RepairKeepsRepeatedSearchPathsCommasAndEnvironmentExpressions() {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        GameProfile game = ws.AddGame(state, "Example");
        string config = ConfigurationService.ConfigPath(game);
        const string macro = @"%USERPROFILE%\My shaders\**";
        string custom = ws.CreateDirectory("Custom, effects");
        File.WriteAllText(config, $"[GENERAL] ; user paths\nEffectSearchPaths={macro}\n" +
            $"EffectSearchPaths={IniDocument.Join([custom])}\nTextureSearchPaths=Textures\n" +
            "TextureSearchPaths=Other\n[OVERLAY]\nShowFPS=1\n");

        using var tx = new FileTransaction(ws.PathOf("recovery"), "Repair");
        ConfigurationService.Update(state, game, tx);
        tx.Commit();

        IniDocument ini = ConfigurationService.ReadConfiguration(config);
        CollectionAssert.AreEqual(new[] { macro, custom }, ini.GetList("GENERAL", "EffectSearchPaths"));
        string directory = Path.GetDirectoryName(game.Executable)!;
        CollectionAssert.AreEqual(new[] { Path.Combine(directory, "Textures"), Path.Combine(directory, "Other") },
            ini.GetList("GENERAL", "TextureSearchPaths"));
        Assert.AreEqual("1", ini.Get("OVERLAY", "ShowFPS"));
    }

    [TestMethod]
    public void RewritingShortcutRowsPreservesBlankSlotsAndEscapedCommas() {
        var ini = new IniDocument("[GENERAL]\nPresetShortcutPaths=A,,B.ini,\nPresetShortcutPaths=C.ini\n");
        ini.MapList("GENERAL", "PresetShortcutPaths", path => path.Length == 0 ? path : @"D:\New\" + path);

        var saved = new IniDocument(ini.ToString());
        CollectionAssert.AreEqual(new[] { @"D:\New\A,B.ini", "", @"D:\New\C.ini" },
            saved.GetList("GENERAL", "PresetShortcutPaths"));
    }
}
