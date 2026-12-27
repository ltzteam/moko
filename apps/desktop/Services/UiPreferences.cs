using System.Text.Json;
using System.Text.Json.Nodes;

namespace Moko.Desktop.Services;

public static class UiPreferences
{
    private static readonly string PreferencePath = Path.Combine(
        Path.GetDirectoryName(Moko.Infrastructure.SqliteMokoStore.DefaultDatabasePath())!, "ui-preferences.json");

    public static string LoadThemeMode(string? path = null) =>
        ReadObject(ResolvePath(path))["theme"]?.GetValue<string>() is { } mode and ("Light" or "Dark" or "System") ? mode : "System";

    public static void SaveThemeMode(string mode, string? path = null) => Mutate(path, obj => obj["theme"] = mode);

    public static double LoadSidebarWidth(string? path = null)
    {
        try
        {
            var node = ReadObject(ResolvePath(path))["sidebarWidth"];
            var width = node is not null ? node.GetValue<double>() : 232;
            return double.IsFinite(width) ? Math.Clamp(width, 200, 420) : 232;
        }
        catch { return 232; }
    }

    public static void SaveSidebarWidth(double width, string? path = null)
    {
        var clamped = Math.Clamp(width, 200, 420);
        Mutate(path, obj => obj["sidebarWidth"] = clamped);
    }

    public static bool LoadPublicLikeCollectNoConfirm(string? path = null)
    {
        try { return ReadObject(ResolvePath(path))["publicLikeCollectNoConfirm"]?.GetValue<bool>() ?? false; }
        catch { return false; }
    }

    public static void SavePublicLikeCollectNoConfirm(bool value, string? path = null) =>
        Mutate(path, obj => obj["publicLikeCollectNoConfirm"] = value);

    private static string ResolvePath(string? path) => path ?? PreferencePath;

    private static JsonObject ReadObject(string path)
    {
        try
        {
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject obj) return obj;
        }
        catch { }
        return new JsonObject();
    }

    private static void Mutate(string? path, Action<JsonObject> update)
    {
        try
        {
            var file = ResolvePath(path);
            var obj = ReadObject(file);
            update(obj);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, obj.ToJsonString());
        }
        catch { }
    }

    public static Avalonia.Styling.ThemeVariant ResolveVariant(string mode) => mode switch
    {
        "Light" => Avalonia.Styling.ThemeVariant.Light,
        "Dark" => Avalonia.Styling.ThemeVariant.Dark,
        _ => Avalonia.Styling.ThemeVariant.Default,
    };
}
