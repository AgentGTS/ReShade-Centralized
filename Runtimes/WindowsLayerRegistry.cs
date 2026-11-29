using System.Runtime.Versioning;
using Microsoft.Win32;

namespace ReShadeCentralized;

public sealed record LayerRegistration(string Hive, string View, string Manifest, string Kind = "Implicit");
public sealed record RegistrySnapshot(LayerRegistration Registration, int? PreviousValue);
public interface ILayerRegistry {
    IEnumerable<LayerRegistration> Enumerate();

    int? Read(LayerRegistration key);

    void Write(LayerRegistration key, int? value);
}

[SupportedOSPlatform("windows")]
public sealed class WindowsLayerRegistry : ILayerRegistry {
    private static readonly string[] Hives = ["HKLM", "HKCU"];
    private static readonly string[] Views = Environment.Is64BitOperatingSystem ? ["64", "32"] : ["32"];
    private static readonly string[] Kinds = ["Implicit", "Explicit"];

    private static string KeyPath(string kind) => @"SOFTWARE\Khronos\Vulkan\" + kind + "Layers";

    private static RegistryKey OpenBase(string hive, string view) =>
        RegistryKey.OpenBaseKey(
            hive == "HKLM" ? RegistryHive.LocalMachine : RegistryHive.CurrentUser,
            view == "32" ? RegistryView.Registry32 : RegistryView.Registry64);

    public IEnumerable<LayerRegistration> Enumerate() {
        foreach (string hive in Hives) {
            foreach (string view in Views) {
                using RegistryKey root = OpenBase(hive, view);
                foreach (string kind in Kinds) {
                    using RegistryKey? key = root.OpenSubKey(KeyPath(kind));
                    foreach (string name in key?.GetValueNames() ?? []) {
                        yield return new(hive, view, name, kind);
                    }
                }
            }
        }
    }

    public int? Read(LayerRegistration item) {
        using RegistryKey root = OpenBase(item.Hive, item.View);
        using RegistryKey? key = root.OpenSubKey(KeyPath(item.Kind));
        object? value = key?.GetValue(item.Manifest);
        if (value == null)
            return null;

        if (value is not int number)
            throw new InvalidDataException("Vulkan registration is not a DWORD: " + item.Manifest);

        return number;
    }

    public void Write(LayerRegistration item, int? value) {
        using RegistryKey root = OpenBase(item.Hive, item.View);
        if (value == null) {
            using RegistryKey? existing = root.OpenSubKey(KeyPath(item.Kind), true);
            existing?.DeleteValue(item.Manifest, false);
        } else {
            using RegistryKey key = root.CreateSubKey(KeyPath(item.Kind), true);
            key.SetValue(item.Manifest, value.Value, RegistryValueKind.DWord);
        }
    }
}
