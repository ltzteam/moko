using System.Text.Json;

namespace Moko.Desktop.Services;

public static class UiPreferences
{
    private static readonly string PreferencePath = Path.Combine(
        Path.GetDirectoryName(Moko.Infrastructure.SqliteMokoStore.DefaultDatabasePath())!, "ui-preferences.json");

    public static string LoadThemeMode()
    {
        try
        {
            if (!File.Exists(PreferencePath)) return "System";
            var json = JsonDocument.Parse(File.ReadAllText(PreferencePath));
            var mode = json.RootElement.TryGetProperty("theme", out var value) ? value.GetString() : null;
            return mode is "Light" or "Dark" or "System" ? mode : "System";
        }
        catch { return "System"; }
    }

    public static void SaveThemeMode(string mode)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PreferencePath)!);
            File.WriteAllText(PreferencePath, JsonSerializer.Serialize(new { theme = mode }));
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
