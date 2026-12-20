using System.Text.Json;

namespace ReShadeCentralized.Tests;

internal sealed class TestWorkspace : IDisposable {
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("ReShadeCentralized-");

    public string Root => directory.FullName;
    public MemoryLayerRegistry Registry { get; } = new();

    public string PathOf(params string[] parts) => Path.Combine(Root, Path.Combine(parts));

    public string CreateDirectory(params string[] parts) => Directory.CreateDirectory(PathOf(parts)).FullName;

    public CentralStorage CreateStorage() => new(new StateStore(PathOf("app")), Registry);

    public ManagerState CreateState() {
        var state = new ManagerState { Paths = CentralPaths.At(PathOf("store")) };
        foreach (string folder in state.Paths.Directories())
            Directory.CreateDirectory(folder);
        return state;
    }

    public GameProfile AddGame(ManagerState state, string name, RenderApi api = RenderApi.DXGI) {
        var game = new GameProfile {
            Name = name + ".exe",
            Executable = Path.Combine(CreateDirectory("games", name), name + ".exe"),
            Directory = CreateDirectory("store", "presets", name),
            Api = api,
            Architecture = CpuArchitecture.X64
        };
        state.Games.Add(game);
        return game;
    }

    public async Task<CentralStorage> OpenStorageAsync(ManagerState state) {
        string manifest = PathOf("store", "ReShadeCentralized.json");
        File.WriteAllBytes(manifest, JsonSerializer.SerializeToUtf8Bytes(state, ManagerState.Json));
        CentralStorage storage = CreateStorage();
        try {
            await storage.OpenAsync(PathOf("store"), CancellationToken.None);
            return storage;
        } catch {
            storage.Dispose();
            throw;
        }
    }

    public void Dispose() => directory.Delete(recursive: true);
}

internal sealed class MemoryLayerRegistry : ILayerRegistry {
    public Dictionary<LayerRegistration, int> Values { get; } = [];

    public IEnumerable<LayerRegistration> Enumerate() => Values.Keys;

    public int? Read(LayerRegistration key) => Values.TryGetValue(key, out int value) ? value : null;

    public void Write(LayerRegistration key, int? value) {
        if (value is int setting)
            Values[key] = setting;
        else
            Values.Remove(key);
    }
}
