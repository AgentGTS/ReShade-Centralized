using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReShadeCentralized;

public sealed class ManagerState {
    public int SchemaVersion { get; set; } = StateStore.CurrentSchemaVersion;
    public CentralPaths Paths { get; set; } = new();

    public Dictionary<RuntimeBuild, string> RuntimeVersions { get; set; } = [];
    public Dictionary<string, string> RuntimeHashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<GameProfile> Games { get; set; } = [];
    public List<InstalledPackage> Packages { get; set; } = [];
    public List<string> SelectedPackages { get; set; } = [];

    public RuntimeBuild VulkanBuild { get; set; }
    public bool VulkanManaged { get; set; }
    public string? VulkanLayerDirectory { get; set; }
    public Dictionary<string, string> VulkanLayerFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<LayerRegistration> OwnedVulkanRegistrations { get; set; } = [];
    public List<VulkanAppEntry> OwnedVulkanApps { get; set; } = [];

    public static JsonSerializerOptions Json { get; } = new() {
        WriteIndented = true,
        Converters = {
            new JsonStringEnumConverter()
        }
    };

    public ManagerState Clone() {
        var clone = (ManagerState)MemberwiseClone();
        clone.Paths = new() { Root = Paths.Root };
        clone.RuntimeVersions = new(RuntimeVersions);
        clone.RuntimeHashes = new(RuntimeHashes, StringComparer.OrdinalIgnoreCase);
        clone.Games = Games.Select(game => game.Clone()).ToList();
        clone.Packages = Packages.Select(package => package.Clone()).ToList();
        clone.SelectedPackages = [.. SelectedPackages];
        clone.VulkanLayerFiles = new(VulkanLayerFiles, StringComparer.OrdinalIgnoreCase);
        clone.OwnedVulkanRegistrations = [.. OwnedVulkanRegistrations];
        clone.OwnedVulkanApps = [.. OwnedVulkanApps];
        return clone;
    }
}

public sealed class CentralPaths {
    public string Root { get; set; } = "";

    [JsonIgnore]
    public string ShaderRoot => Path.Combine(Root, "reshade-shaders");

    [JsonIgnore]
    public string Shaders => Path.Combine(ShaderRoot, "shaders");

    [JsonIgnore]
    public string Textures => Path.Combine(ShaderRoot, "textures");

    [JsonIgnore]
    public string Profiles => Path.Combine(Root, "presets");

    [JsonIgnore]
    public string Screenshots => Path.Combine(Root, "screenshots");

    [JsonIgnore]
    public string StandardBinaries => Path.Combine(Root, "reshade-files");

    [JsonIgnore]
    public string AddonBinaries => Path.Combine(Root, "reshade-files-mod");

    public static CentralPaths At(string root) => new() { Root = Path.GetFullPath(root) };

    public string Binaries(RuntimeBuild build) => build == RuntimeBuild.Standard ? StandardBinaries : AddonBinaries;

    public IEnumerable<string> Directories() =>
        [Shaders, Textures, Profiles, Screenshots, StandardBinaries, AddonBinaries];
}
