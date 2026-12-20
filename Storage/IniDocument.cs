using System.Text;

namespace ReShadeCentralized;

public sealed class IniDocument {
    private readonly List<string> lines;

    public IniDocument(string text = "") => lines = text.Replace("\r\n", "\n").Split('\n').ToList();

    private static string? Section(string line) {
        line = line.Trim();
        if (!line.StartsWith('['))
            return null;
        // ReShade ignores trailing text (for example a comment) after the first closing bracket.
        int end = line.IndexOf(']');
        return line[1..(end < 0 ? line.Length : end)].Trim();
    }

    internal IReadOnlyList<IReadOnlyDictionary<string, string>> ReadSections() {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase) {
            [""] = values
        };
        var ordered = new List<IReadOnlyDictionary<string, string>>();
        foreach (string line in lines) {
            if (Section(line) is { } name) {
                if (!sections.TryGetValue(name, out values)) {
                    values = new(StringComparer.OrdinalIgnoreCase);
                    sections.Add(name, values);
                }

                ordered.Add(values);
                continue;
            }

            int equals = line.IndexOf('=');
            if (equals >= 0)
                values.TryAdd(line[..equals].Trim(), line[(equals + 1)..].Trim());
        }

        return ordered;
    }

    public string? Get(string section, string key) => Entries(section, key).FirstOrDefault().Value;

    // ReShade appends each occurrence. Decode each line separately so a trailing comma
    // and the next line's separator never turn into an escaped comma.
    public string[] GetList(string section, string key) =>
        Entries(section, key).SelectMany(entry => Split(entry.Value)).ToArray();

    // Keep repeated shortcut rows separate. A blank shortcut still occupies a hotkey slot.
    internal void MapList(string section, string key, Func<string, string> map) {
        foreach (var (index, value) in Entries(section, key)) {
            string updated = Join(Split(value).Select(map));
            if (updated != value)
                lines[index] = key + "=" + updated;
        }
    }

    private IEnumerable<(int Index, string Value)> Entries(string section, string key) {
        string current = "";
        for (int i = 0; i < lines.Count; i++) {
            string line = lines[i];
            if (Section(line) is { } name) {
                current = name;
                continue;
            }

            int equals = line.IndexOf('=');
            if (equals >= 0
                && current.Equals(section, StringComparison.OrdinalIgnoreCase)
                && line[..equals].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                yield return (i, line[(equals + 1)..].Trim());
        }
    }

    public void Set(string section, string key, string value) {
        if (value.Contains('\n') || value.Contains('\r'))
            throw new ArgumentException("INI values must fit one line.");

        string assignment = key + "=" + value;
        string current = "";
        int end = section.Length == 0 ? 0 : -1;
        var matches = new List<int>();
        for (int i = 0; i < lines.Count; i++) {
            if (Section(lines[i]) is { } name) {
                current = name;
                if (current != section && current.Equals(section, StringComparison.OrdinalIgnoreCase)) {
                    int close = lines[i].IndexOf(']');
                    lines[i] = "[" + section + "]" + (close < 0 ? "" : lines[i][(close + 1)..]);
                }
            }

            if (!current.Equals(section, StringComparison.OrdinalIgnoreCase))
                continue;

            end = i + 1;
            int equals = lines[i].IndexOf('=');
            if (equals >= 0 && lines[i][..equals].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                matches.Add(i);
        }

        if (matches.Count != 0) {
            lines[matches[0]] = assignment;
            for (int i = matches.Count - 1; i > 0; i--)
                lines.RemoveAt(matches[i]);
            return;
        }

        if (end < 0)
            lines.Add("[" + section + "]");
        lines.Insert(end < 0 ? lines.Count : end, assignment);
    }

    public void SetDefault(string section, string key, string value) {
        if (Get(section, key) == null)
            Set(section, key, value);
    }

    public static string Join(IEnumerable<string> values) =>
        string.Join(',', values.Select(value => value.Replace(",", ",,")));

    public static string[] Split(string? value) {
        if (string.IsNullOrEmpty(value))
            return [];

        var values = new List<string>();
        var part = new StringBuilder();
        for (int i = 0; i < value.Length; i++) {
            if (value[i] != ',')
                part.Append(value[i]);
            else if (i + 1 < value.Length && value[i + 1] == ',') {
                part.Append(',');
                i++;
            } else {
                values.Add(part.ToString());
                part.Clear();
            }
        }

        values.Add(part.ToString());
        return values.ToArray();
    }

    public override string ToString() => string.Join(Environment.NewLine, lines).TrimEnd() + Environment.NewLine;
}
