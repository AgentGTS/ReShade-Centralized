using System.IO.Compression;

namespace ReShadeCentralized.Tests;

[TestClass]
public sealed class RuntimeTests {
    private const string Standard = "<a href='/downloads/ReShade_Setup_6.9.1.exe'>";
    private const string Addon = "<a href=\"https://reshade.me/downloads/ReShade_Setup_6.9.1_Addon.exe\">";
    private static readonly Version Latest = new(6, 9, 1);

    [TestMethod]
    public void DiscoveryResolvesOfficialLinksAndAllowsIdenticalRepeats() {
        var (version, links) = RuntimeService.Discover(Addon + Standard + Standard);

        Assert.AreEqual("6.9.1", version);
        Assert.AreEqual("https://reshade.me/downloads/ReShade_Setup_6.9.1.exe", links[RuntimeBuild.Standard]);
        Assert.AreEqual("https://reshade.me/downloads/ReShade_Setup_6.9.1_Addon.exe", links[RuntimeBuild.FullAddon]);
    }

    [TestMethod]
    [DataRow(Standard)]
    [DataRow(Standard + "<a href='/downloads/ReShade_Setup_6.9.0_Addon.exe'>")]
    [DataRow(Standard + "<a href='https://example.org/downloads/ReShade_Setup_6.9.1_Addon.exe'>")]
    [DataRow(Standard + Addon + "<a href='https://www.reshade.me/downloads/ReShade_Setup_6.9.1.exe'>")]
    public void DiscoveryRejectsIncompleteMismatchedOrAmbiguousReleases(string html) {
        Assert.ThrowsExactly<InvalidDataException>(() => RuntimeService.Discover(html));
    }

    [TestMethod]
    public void InspectionDistinguishesAbsentPartialAndInvalidInstallations() {
        using var ws = new TestWorkspace();
        ManagerState state = ws.CreateState();
        InstalledRuntime Inspect() => RuntimeService.InspectInstalled(state, RuntimeBuild.Standard);
        void Validate() => RuntimeService.ValidateInstalledDll(state, RuntimeBuild.Standard, CpuArchitecture.X86);

        Assert.AreEqual(new InstalledRuntime(null), Inspect());
        File.WriteAllText(Path.Combine(state.Paths.StandardBinaries, "ReShade32.json"), "{}");
        Assert.AreEqual("Missing DLL", Inspect().Issue);
        Assert.ThrowsExactly<IOException>(Validate);

        File.WriteAllText(Path.Combine(state.Paths.StandardBinaries, "ReShade32.dll"), "Invalid image");
        Assert.AreEqual("Invalid DLL", Inspect().Issue);
        Assert.ThrowsExactly<IOException>(Validate);
    }

    [TestMethod]
    [DataRow("Wrong build")]
    [DataRow("Changed DLL")]
    [DataRow("Missing manifest")]
    public void CurrentVersionCannotMaskUnhealthyFiles(string issue) {
        var status = MainForm.UpdateStatus([new(Latest), new(Latest, issue)], Latest);
        Assert.AreEqual("Check runtime files", status.Text);
        Assert.IsTrue(status.Link);
    }

    [TestMethod]
    public void UpdateNoticeUsesTheLatestSuccessfulReleaseAfterAnUnavailableCheck() {
        InstalledRuntime[] installed = [new(Latest), new(new Version(6, 9, 1, 2251))];
        var unavailable = MainForm.UpdateStatus(installed, null);
        Assert.AreEqual("ReShade update unavailable", unavailable.Text);
        Assert.IsFalse(unavailable.Link);

        var current = MainForm.UpdateStatus(installed, Latest);
        Assert.AreEqual("ReShade is up to date", current.Text);
        Assert.IsFalse(current.Link);
        Assert.IsTrue(MainForm.UpdateStatus(installed, new Version(6, 9, 2)).Link);
    }

    [TestMethod]
    public void InstallerExtractsOnlyTheRequiredPayloadFromTheAppendedZip() {
        using var ws = new TestWorkspace();
        string installer = WriteInstaller(ws, [.. RuntimeService.PayloadFiles, "extra.txt"]);
        string destination = ws.PathOf("extracted");

        SafeArchive.ExtractInstaller(installer, destination);

        Assert.IsFalse(File.Exists(Path.Combine(destination, "extra.txt")));
        foreach (string name in RuntimeService.PayloadFiles)
            Assert.AreEqual(name, File.ReadAllText(Path.Combine(destination, name)).TrimEnd());
    }

    [TestMethod]
    [DataRow("../ReShade64.json")]
    [DataRow("nested/ReShade64.json")]
    [DataRow("ReShade32.dll")]
    public void InstallerRejectsMisplacedOrDuplicateFilesBeforeExtraction(string entry) {
        using var ws = new TestWorkspace();
        string[] names = entry == "ReShade32.dll"
            ? [.. RuntimeService.PayloadFiles, entry]
            : ["ReShade32.dll", "ReShade64.dll", "ReShade32.json", entry];
        string installer = WriteInstaller(ws, names);
        string destination = ws.PathOf("extracted");

        Assert.ThrowsExactly<InvalidDataException>(() => SafeArchive.ExtractInstaller(installer, destination));
        Assert.IsFalse(Directory.Exists(destination));
        Assert.IsFalse(File.Exists(ws.PathOf("ReShade64.json")));
    }

    [TestMethod]
    public void CancelledExtractionLeavesTheDestinationAbsent() {
        using var ws = new TestWorkspace();
        string installer = WriteInstaller(ws, RuntimeService.PayloadFiles);
        string destination = ws.PathOf("extracted");
        var cancelled = new CancellationToken(canceled: true);

        Assert.ThrowsExactly<OperationCanceledException>(() => SafeArchive.ExtractInstaller(
            installer, destination, cancelled));
        Assert.IsFalse(Directory.Exists(destination));
    }

    private static string WriteInstaller(TestWorkspace ws, string[] names) {
        using var payload = new MemoryStream();
        using (var zip = new ZipArchive(payload, ZipArchiveMode.Create, leaveOpen: true)) {
            foreach (string name in names) {
                using var writer = new StreamWriter(zip.CreateEntry(name, CompressionLevel.NoCompression).Open());
                writer.Write(name.PadRight(64));
            }
        }

        // The installer scan checks each 512-byte boundary. ZIP offsets start at the payload.
        string path = ws.PathOf("installer.bin");
        using FileStream output = File.Create(path);
        output.Write(new byte[512]);
        payload.WriteTo(output);
        return path;
    }
}
