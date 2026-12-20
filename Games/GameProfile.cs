namespace ReShadeCentralized;

public enum RenderApi {
    Direct3D9,
    DXGI,
    OpenGL,
    Vulkan
}

public enum CpuArchitecture {
    X86,
    X64
}

public sealed class GameProfile {
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Executable { get; set; } = "";
    public RenderApi Api { get; set; }
    public RuntimeBuild Build { get; set; }
    public CpuArchitecture Architecture { get; set; }
    public string Directory { get; set; } = "";
    public List<OwnedLink> Links { get; set; } = [];

    // Older profiles predate tracking the local search paths inserted by the app.
    public string[]? GeneratedLocalSearchPaths { get; set; }

    internal bool HasDefinedRenderSettings() =>
        Enum.IsDefined(Api) && Enum.IsDefined(Build) && Enum.IsDefined(Architecture);

    public GameProfile Clone() {
        var copy = (GameProfile)MemberwiseClone();
        copy.Links = [.. Links];
        copy.GeneratedLocalSearchPaths = GeneratedLocalSearchPaths?.ToArray();
        return copy;
    }
}

public sealed record OwnedLink(string Path, string Target);

internal static class ProfilePaths {
    internal static string DirectoryFor(CentralPaths paths, string executable, string id) =>
        LocalFiles.Contained(paths.Profiles, Path.GetFileNameWithoutExtension(executable) + "_" + id);
}
