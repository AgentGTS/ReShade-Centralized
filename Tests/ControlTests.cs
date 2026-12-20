namespace ReShadeCentralized.Tests;

[STATestClass]
[DoNotParallelize]
public sealed class ControlTests {
    [TestMethod]
    public void RemovingSelectedCreditScrollsToTheFallbackDocument() {
        using var owner = new Form { ShowInTaskbar = false };
        using var list = new ListBox { Parent = owner, Height = 80 };
        _ = list.Handle;
        Assert.IsFalse(list.Visible);
        string[] names = Enumerable.Range(1, 50).Select(n => $"Notice {n}").ToArray();
        void Refresh(string[] items) =>
            ListViewport.Replace(list, items, item => item, StringComparer.Ordinal, missingSelection: 0);

        Refresh(names);
        list.SelectedIndex = 42;
        list.TopIndex = 40;
        Refresh(names[..^1]);
        Assert.AreEqual(42, list.SelectedIndex);
        Assert.AreEqual(40, list.TopIndex);

        Refresh(names[..42]);
        Assert.AreEqual(0, list.SelectedIndex);
        Assert.AreEqual(0, list.TopIndex);

        Refresh([]);
        Assert.AreEqual(-1, list.SelectedIndex);
    }

    [TestMethod]
    public void FilteringPackagesPreservesChecksWithoutSimulatingUserEdits() {
        using var owner = new Form { ShowInTaskbar = false };
        using var grid = new PackagesGrid { Parent = owner };
        var standard = new ShaderPackage { Id = "standard", Required = true, Name = "Standard" };
        var extra = new ShaderPackage { Id = "extra", Name = "Optional" };
        var selected = new HashSet<string> { standard.Id, extra.Id };
        var edits = new List<(ShaderPackage, bool)>();
        grid.PackageChecked += (package, value) => edits.Add((package, value));
        void Filter(string query) => grid.SetPackages([standard, extra], query, selected, null);

        Filter("");
        Assert.IsFalse(grid.Visible);
        Assert.IsTrue(grid["Selected", 0].ReadOnly);
        Filter("optional");
        Assert.AreEqual(1, grid.RowCount);
        Assert.AreSame(extra, grid.Rows[0].Tag);
        Assert.IsTrue(grid["Selected", 0].Value is true);
        Assert.IsEmpty(edits);

        grid["Selected", 0].Value = false;
        Assert.AreEqual((extra, false), edits.Single());
    }
}
