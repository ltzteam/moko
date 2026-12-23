using System.Text.Json;

namespace Moko.Infrastructure;

public sealed record ClaudeEndpointSettings(string? BaseUrl = null, string? Model = null);

public interface IClaudeEndpointStore
{
    ClaudeEndpointSettings Load();
    void Save(ClaudeEndpointSettings settings);
}

public sealed class ClaudeEndpointStore(string? path = null) : IClaudeEndpointStore
{
    private readonly string _path = path ?? DefaultPath();

    public static string DefaultPath() => Path.Combine(
        Path.GetDirectoryName(SqliteMokoStore.DefaultDatabasePath())!, "claude-endpoint.json");

    public ClaudeEndpointSettings Load()
    {
        try
        {
            if (!File.Exists(_path)) return new ClaudeEndpointSettings();
            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            var root = document.RootElement;
            var baseUrl = root.TryGetProperty("baseUrl", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
            var model = root.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            return new ClaudeEndpointSettings(NonEmpty(baseUrl), NonEmpty(model));
        }
        catch
        {
            return new ClaudeEndpointSettings();
        }
    }

    public void Save(ClaudeEndpointSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, JsonSerializer.Serialize(new { baseUrl = settings.BaseUrl, model = settings.Model }));
    }

    internal static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record ClaudeEndpointOptions(
    string BaseUrl,
    string Model,
    string? ApiKey,
    bool UseBearerAuth)
{
    public const string DefaultBaseUrl = "https://api.anthropic.com";
    public const string DefaultModel = "claude-opus-5-5";

    public bool IsOfficialEndpoint =>
        Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
        uri.Host.Equals("api.anthropic.com", StringComparison.OrdinalIgnoreCase);

    public string MessagesUrl
    {
        get
        {
            var trimmed = BaseUrl.TrimEnd('/');
            return trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? trimmed + "/messages"
                : trimmed + "/v1/messages";
        }
    }

    public static ClaudeEndpointOptions Resolve(
        ClaudeEndpointSettings? settings,
        Func<string, string?>? environment = null,
        string? keychainKey = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        // Explicit UI-saved settings and Keychain keys win over process environment variables.
        // A terminal running Claude Code injects ANTHROPIC_* for its own subprocesses; those must not
        // silently override what the user configured in Moko.
        var baseUrl = (ClaudeEndpointStore.NonEmpty(settings?.BaseUrl)
            ?? ClaudeEndpointStore.NonEmpty(environment("ANTHROPIC_BASE_URL"))
            ?? DefaultBaseUrl).TrimEnd('/');

        var model = ClaudeEndpointStore.NonEmpty(settings?.Model)
            ?? ClaudeEndpointStore.NonEmpty(environment("ANTHROPIC_MODEL"))
            ?? ClaudeEndpointStore.NonEmpty(environment("ANTHROPIC_DEFAULT_OPUS_MODEL"))
            ?? DefaultModel;

        var savedKey = ClaudeEndpointStore.NonEmpty(keychainKey);
        var authToken = savedKey is null ? ClaudeEndpointStore.NonEmpty(environment("ANTHROPIC_AUTH_TOKEN")) : null;
        var apiKey = savedKey
            ?? authToken
            ?? ClaudeEndpointStore.NonEmpty(environment("ANTHROPIC_API_KEY"));

        return new ClaudeEndpointOptions(baseUrl, model, apiKey, UseBearerAuth: authToken is not null);
    }
}
