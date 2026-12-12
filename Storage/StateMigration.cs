using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReShadeCentralized;

internal static class StateMigration {
    private static readonly string[] ObjectSettings = ["RuntimeVersions", "RuntimeHashes", "VulkanLayerFiles"];
    private static readonly string[] ListSettings =
        ["Games", "Packages", "SelectedPackages", "OwnedVulkanApps", "OwnedVulkanRegistrations"];

    public static ManagerState Read(string text, string directory, out IReadOnlyList<string> repairs) {
        var changes = new List<string>();
        JsonNode? parsed;

        try {
            parsed = JsonNode.Parse(text);
        } catch (JsonException) {
            parsed = JsonNode.Parse(
                text,
                documentOptions: new JsonDocumentOptions {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
            changes.Add("Removed JSON comments or trailing commas from storage settings.");
        }

        JsonObject document = parsed as JsonObject ??
            throw new InvalidDataException("Central storage settings must contain a JSON object.");
        int version = ReadVersion(document, changes);

        if (version > StateStore.CurrentSchemaVersion)
            throw new InvalidDataException("This storage requires a newer app version. Update the app to open it.");

        if (version < 2) {
            throw new InvalidDataException("This storage predates the central data layout and requires a fresh setup. "
                + "Unregister games with the previous build before clearing its storage.");
        }

        if (version != StateStore.CurrentSchemaVersion)
            changes.Add($"Migrated central storage format {version} to {StateStore.CurrentSchemaVersion}.");

        document["SchemaVersion"] = StateStore.CurrentSchemaVersion;
        JsonObject pathsNode = Ensure<JsonObject>(document, "Paths", changes);
        string root = Text(pathsNode, "Root");

        if (root.Length == 0 || root == ".") {
            Repair(pathsNode, "Root", directory, changes, "Recovered the central storage path from the selected folder.");
        } else if (!Path.IsPathFullyQualified(root) || !LocalFiles.Same(root, directory)) {
            throw new InvalidDataException("Storage settings refer to a different location: " + root +
                ". Return storage to its original path before opening it; game links still use that path.");
        }

        foreach (string key in ObjectSettings)
            Ensure<JsonObject>(document, key, changes);
        foreach (string key in ListSettings)
            Ensure<JsonArray>(document, key, changes);

        CentralPaths paths = CentralPaths.At(directory);

        foreach (JsonNode? entry in (JsonArray)document["Games"]!) {
            JsonObject game = entry as JsonObject ?? throw new InvalidDataException("A game record is not an object.");
            NormalizeGame(game, paths, changes);
        }

        var packageFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonNode? entry in (JsonArray)document["Packages"]!) {
            JsonObject package = entry as JsonObject ??
                throw new InvalidDataException("A shader package record is not an object.");
            string id = Text(package, "Id");
            if (!packageFolders.Add(ShaderFiles.PackageDirectory(paths.Shaders, id)))
                throw new InvalidDataException("Multiple packages use the same shader folder: " + id);
            Ensure<JsonObject>(package, "Files", changes);
        }

        ManagerState state = document.Deserialize<ManagerState>(ManagerState.Json) ??
            throw new InvalidDataException("Central storage settings are empty.");

        if (version < 4) {
            state.SelectedPackages = state.SelectedPackages
                .Concat(state.Packages.Select(package => package.Id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            changes.Add("Kept installed shader packages selected for the new selection workflow.");
        }

        if (!Enum.IsDefined(state.VulkanBuild))
            throw new InvalidDataException("Storage contains an unknown Vulkan runtime build.");

        foreach (GameProfile game in state.Games)
            RecoverLinks(paths, game, changes);

        int gameCount = state.Games.Count;

        bool HasDuplicate(Func<GameProfile, string?> key) =>
            state.Games.DistinctBy(key, StringComparer.OrdinalIgnoreCase).Count() != gameCount;
        if (HasDuplicate(game => game.Id) || HasDuplicate(game => game.Directory)
            || HasDuplicate(game => Path.GetDirectoryName(game.Executable))) {
            throw new InvalidDataException("Multiple game records use the same profile or game folder. " +
                "Resolve the duplicate settings.");
        }

        repairs = changes;
        return state;
    }

    private static int ReadVersion(JsonObject document, List<string> changes) {
        JsonNode? version = document["SchemaVersion"];
        if (version is JsonValue value) {
            if (value.TryGetValue(out int number))
                return number;
            if (value.TryGetValue(out string? text) && int.TryParse(text, out number)) {
                changes.Add("Repaired the storage format version.");
                return number;
            }
        } else if (version == null && document["Paths"] is JsonObject && document["Games"] is JsonArray) {
            changes.Add("Recovered the missing storage format version.");
            return 2;
        }

        throw new InvalidDataException("Cannot identify this storage format. Restore a valid settings file " +
            "or use a fresh setup.");
    }

    private static void NormalizeGame(JsonObject game, CentralPaths paths, List<string> changes) {
        JsonArray links = Ensure<JsonArray>(game, "Links", changes);
        string executable = Text(game, "Executable");

        if (!Path.IsPathFullyQualified(executable)) {
            string[] folders = LinkFolders(links.OfType<JsonObject>(), "Path");
            string name = executable.Length > 0 ? executable : Text(game, "Name");

            if (folders.Length != 1 || name.Length == 0 || Path.GetFileName(name) != name
                || !Path.GetExtension(name).Equals(".exe", StringComparison.OrdinalIgnoreCase)) {
                throw new InvalidDataException("Cannot recover a game's executable path. " +
                    "Restore its Executable field in ReShadeCentralized.json; existing files have been preserved.");
            }

            executable = Path.Combine(folders[0], name);
            Repair(game, "Executable", executable, changes, "Recovered a game's executable path from its recorded links.");
        }

        string savedProfile = Text(game, "Directory");
        string profile = savedProfile;
        if (profile.Length == 0) {
            string[] candidates = LinkFolders(links.OfType<JsonObject>()
                .Where(link => Path.GetFileName(Text(link, "Path"))
                    .Equals("ReShade.ini", StringComparison.OrdinalIgnoreCase)), "Target");

            if (candidates.Length > 1)
                throw new InvalidDataException("A game has conflicting central configuration links.");

            profile = candidates.SingleOrDefault() ?? "";
        }

        string id = Text(game, "Id");
        if (id.Length == 0) {
            string candidate = Path.GetFileName(profile.TrimEnd(Path.DirectorySeparatorChar)).Split('_')[^1];
            if (!Guid.TryParseExact(candidate, "N", out _))
                throw new InvalidDataException("Cannot recover a game's profile ID from its directory.");

            id = candidate;
            Repair(game, "Id", id, changes, "Recovered a game's ID from its profile folder.");
        }

        LocalFiles.Contained(paths.Screenshots, id);

        if (profile.Length == 0)
            profile = ProfilePaths.DirectoryFor(paths, executable, id);

        if (savedProfile != profile)
            Repair(game, "Directory", profile, changes, "Recovered a game's central profile path.");

        LocalFiles.ContainedPath(paths.Profiles, profile);
        string displayName = Path.GetFileName(executable);

        if (Text(game, "Name") != displayName)
            Repair(game, "Name", displayName, changes, "Updated the game label for " + displayName + ".");

        if (game["Architecture"] == null && File.Exists(executable)) {
            Repair(game, "Architecture", PortableExecutable.Architecture(executable).ToString(), changes,
                "Recovered the executable architecture for " + displayName + ".");
        }

        if (game["Api"] == null || game["Build"] == null || game["Architecture"] == null)
            throw new InvalidDataException("Restore the graphics API, build and architecture for " + displayName + ".");
    }

    private static void RecoverLinks(CentralPaths paths, GameProfile game, List<string> changes) {
        if (!game.HasDefinedRenderSettings())
            throw new InvalidDataException("Unknown graphics API, build or architecture for " + game.Name + ".");

        OwnedLink[] expected = GameFiles.ExpectedLinks(paths, game).ToArray();
        var recordedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < game.Links.Count; i++) {
            OwnedLink link = game.Links[i];
            if (string.IsNullOrEmpty(link?.Path) || !Path.IsPathFullyQualified(link.Path)
                || !recordedPaths.Add(Path.GetFullPath(link.Path)))
                throw new InvalidDataException("A managed link has an invalid or duplicate file path.");

            if (string.IsNullOrEmpty(link.Target)
                && expected.SingleOrDefault(item => LocalFiles.Same(item.Path, link.Path)) is { } known) {
                game.Links[i] = link with { Target = known.Target };
                changes.Add("Recovered the managed target for " + link.Path + ".");
            } else if (string.IsNullOrEmpty(link.Target) || !Path.IsPathFullyQualified(link.Target))
                throw new InvalidDataException("A managed link target cannot be recovered: " + link.Path);
        }

        foreach (OwnedLink link in expected) {
            if (!recordedPaths.Contains(link.Path) && HasMatchingLink(link)) {
                game.Links.Add(link);
                changes.Add("Recovered the managed link record for " + link.Path + ".");
            }
        }
    }

    private static string[] LinkFolders(IEnumerable<JsonObject> links, string key) => links
        .Select(link => Text(link, key))
        .Where(Path.IsPathFullyQualified)
        .Select(path => Path.GetDirectoryName(path)!)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    private static bool HasMatchingLink(OwnedLink link) {
        try {
            LocalFiles.CheckParents(link.Path);
            return GameFiles.IsOwnedLink(link);
        } catch (Exception error) when (LocalFiles.IsPathError(error)) {
            return false;
        }
    }

    private static string Text(JsonObject document, string key) => document[key] switch {
        null => "",
        JsonValue value when value.TryGetValue(out string? text) => text ?? "",
        _ => throw new InvalidDataException("Storage setting " + key + " must be text.")
    };

    private static T Ensure<T>(JsonObject document, string key, List<string> changes) where T : JsonNode {
        if (document[key] is T typed)
            return typed;

        bool collection = typeof(T) == typeof(JsonArray);
        if (document[key] != null)
            throw new InvalidDataException($"Storage setting {key} must be {(collection ? "a list" : "an object")}.");

        JsonNode restored = collection ? new JsonArray() : new JsonObject();
        Repair(document, key, restored, changes, $"Restored the missing {key} {(collection ? "collection" : "settings")}.");
        return (T)restored;
    }

    private static void Repair(JsonObject document, string key, JsonNode value, List<string> changes, string message) {
        document[key] = value;
        changes.Add(message);
    }
}
