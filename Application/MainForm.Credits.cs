namespace ReShadeCentralized;

public sealed partial class MainForm {
    private sealed record CreditSource(string Key, string Name, Func<string> Read) {
        public override string ToString() => Name;
    }

    private const string BuiltInNoticePrefix = "ReShade_Centralized.Notices.";
    private static readonly CreditSource[] embeddedCredits = [
        EmbeddedCredit("application", "ReShade Centralized", () =>
            "ReShade Centralized\r\nAgentGTS and original author OopyDoopy\r\n" +
            "https://github.com/AgentGTS/ReShade-Centralized\r\n" +
            "https://github.com/OopyDoopy/ReShade-Centralized\r\n\r\n" +
            NoticeResource("ReShadeCentralized.ApplicationLicense.txt")),
        EmbeddedCredit("reshade", "ReShade", () =>
            NoticeResource(BuiltInNoticePrefix + "ReShade-BSD-3-Clause.txt")),
        EmbeddedCredit("catalog", "Shader catalog and packages", () =>
            NoticeResource(BuiltInNoticePrefix + "Catalogs-and-Shaders.txt")),
        EmbeddedCredit("dotnet", ".NET and dependencies", () =>
            NoticeResource("ReShadeCentralized.ReleaseNotices.txt", BuiltInNoticePrefix + "DotNet-MIT.txt"))
    ];

    private List<CreditSource> creditDocuments = [];
    private bool refreshingCredits;
    private (string? Key, string Text) displayedCredit = (null, "");

    private readonly ListBox creditSources = new() {
        Dock = DockStyle.Fill,
        IntegralHeight = false,
        HorizontalScrollbar = true,
        AccessibleName = "Credit sources",
        Margin = new Padding(0, 0, 16, 0)
    };

    private readonly TextBox licenseText = new() {
        Multiline = true,
        ReadOnly = true,
        WordWrap = true,
        ScrollBars = ScrollBars.Vertical,
        Dock = DockStyle.Fill,
        Margin = Padding.Empty,
        AccessibleName = "License text"
    };

    private void BuildCredits() {
        TableLayoutPanel layout = CreatePage("Credits");
        Control? creditsTab = layout.Parent;
        var columns = new TableLayoutPanel {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Margin = Padding.Empty
        };
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28));
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 72));
        columns.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        columns.Controls.Add(creditSources, 0, 0);
        columns.Controls.Add(licenseText, 1, 0);
        layout.Controls.Add(columns, 0, 0);
        layout.SetRowSpan(columns, 3);

        creditSources.SelectedIndexChanged += (_, _) => ShowSelectedCredit();
        tabs.SelectedIndexChanged += (_, _) => {
            if (tabs.SelectedTab == creditsTab)
                RefreshCredits();
        };
    }

    private static CreditSource EmbeddedCredit(string key, string name, Func<string> read) {
        var text = new Lazy<string>(() => read().ReplaceLineEndings(Environment.NewLine));
        return new(key, name, () => text.Value);
    }

    private static string NoticeResource(string name, string? fallback = null) {
        var assembly = typeof(MainForm).Assembly;
        using Stream stream = assembly.GetManifestResourceStream(name)
            ?? (fallback == null ? null : assembly.GetManifestResourceStream(fallback))
            ?? throw new InvalidOperationException("Missing embedded notice: " + name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private void RefreshCredits() {
        const string noticesPrefix = "shaders/_notices/";
        var documents = new List<CreditSource>(embeddedCredits);
        ManagerState? state = storage.State;
        foreach (InstalledPackage package in state?.Packages ?? []) {
            string[] notices = package.Files.Keys
                .Where(key => key.StartsWith(noticesPrefix, StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            string packageKey = "package/" + package.Id;
            string detail = notices.Length == 0
                ? "No separate notices were retained for this installation. " +
                    "Reapply the package to collect its current notice documents; also consult its source repository."
                : "Select a document below to read its original text.";
            documents.Add(new(packageKey, package.Name, () =>
                $"{package.Name}\n{package.Repository}\n{package.DownloadUrl}\n\n{detail}"
                    .ReplaceLineEndings(Environment.NewLine)));

            if (notices.Length == 0)
                continue;

            string packageDirectory = ShaderFiles.PackageDirectory(state!.Paths.Shaders, package.Id);
            foreach (string notice in notices) {
                string relative = notice["shaders/".Length..];
                string path = LocalFiles.Contained(packageDirectory, relative);
                documents.Add(new(packageKey + "/" + notice, package.Name + ": " +
                    notice[noticesPrefix.Length..], () => ReadCreditFile(path)));
            }
        }

        creditDocuments = documents;
        if (!creditSources.Items.Cast<CreditSource>().Select(source => (source.Key, source.Name))
            .SequenceEqual(documents.Select(source => (source.Key, source.Name)))) {
            string? selected = (creditSources.SelectedItem as CreditSource)?.Key;
            int topIndex = creditSources.TopIndex;
            string? top = topIndex >= 0 && topIndex < creditSources.Items.Count
                ? ((CreditSource)creditSources.Items[topIndex]!).Key : null;

            refreshingCredits = true;
            creditSources.BeginUpdate();
            try {
                creditSources.Items.Clear();
                creditSources.Items.AddRange(documents.ToArray());
                creditSources.SelectedIndex = Math.Max(0, documents.FindIndex(source => source.Key == selected));
                int restoredTop = documents.FindIndex(source => source.Key == top);
                creditSources.TopIndex = restoredTop >= 0 ? restoredTop : Math.Clamp(topIndex, 0, documents.Count - 1);
            } finally {
                creditSources.EndUpdate();
                refreshingCredits = false;
            }
        }

        ShowSelectedCredit();
    }

    private static string ReadCreditFile(string path) {
        LocalFiles.CheckParents(path);
        if (LocalFiles.Link(path) != null)
            throw new IOException("The notice was replaced by a symbolic link: " + path);

        using FileStream file = File.OpenRead(path);
        if (file.Length > 8 * 1024 * 1024)
            return "This notice exceeds the display limit. Read the original file at:\r\n" + path;

        using var reader = new StreamReader(file);
        return reader.ReadToEnd().ReplaceLineEndings(Environment.NewLine);
    }

    private void ShowSelectedCredit() {
        if (refreshingCredits)
            return;

        int index = creditSources.SelectedIndex;
        CreditSource? source = index >= 0 ? creditDocuments[index] : null;
        string text;
        try {
            text = source?.Read() ?? "";
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            text = "Cannot read this notice: " + error.Message;
        }

        var display = (source?.Key, text);
        if (display == displayedCredit)
            return;

        displayedCredit = display;
        licenseText.Text = text;
        licenseText.Select(0, 0);
    }
}
