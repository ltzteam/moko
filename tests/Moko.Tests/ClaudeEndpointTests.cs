using System.Net;
using System.Text;
using System.Text.Json;
using Moko.Application;
using Moko.Desktop.ViewModels;
using Moko.Infrastructure;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class ClaudeEndpointTests
{
    [Fact]
    public void Resolve_prefers_explicit_saved_settings_and_keychain_over_process_env()
    {
        var env = new Dictionary<string, string?>
        {
            ["ANTHROPIC_BASE_URL"] = "https://env.example.com/coding/",
            ["ANTHROPIC_MODEL"] = "env-model",
            ["ANTHROPIC_AUTH_TOKEN"] = "token-from-env",
            ["ANTHROPIC_API_KEY"] = "key-from-env",
        };
        var saved = new ClaudeEndpointSettings("https://saved.example.com", "saved-model");
        var options = ClaudeEndpointOptions.Resolve(saved, k => env.GetValueOrDefault(k), "keychain-key");

        Assert.Equal("https://saved.example.com", options.BaseUrl);
        Assert.Equal("https://saved.example.com/v1/messages", options.MessagesUrl);
        Assert.Equal("saved-model", options.Model);
        Assert.Equal("keychain-key", options.ApiKey);
        Assert.False(options.UseBearerAuth);
        Assert.False(options.IsOfficialEndpoint);

        var envOnly = ClaudeEndpointOptions.Resolve(new ClaudeEndpointSettings(), k => env.GetValueOrDefault(k), null);
        Assert.Equal("https://env.example.com/coding", envOnly.BaseUrl);
        Assert.Equal("env-model", envOnly.Model);
        Assert.Equal("token-from-env", envOnly.ApiKey);
        Assert.True(envOnly.UseBearerAuth);
    }

    [Fact]
    public void Resolve_uses_saved_settings_and_opus_alias_when_primary_env_missing()
    {
        var env = new Dictionary<string, string?> { ["ANTHROPIC_DEFAULT_OPUS_MODEL"] = "opus-alias" };
        var saved = new ClaudeEndpointSettings("https://open.bigmodel.cn/api/anthropic/v1", null);
        var options = ClaudeEndpointOptions.Resolve(saved, k => env.GetValueOrDefault(k), "keychain-key");

        Assert.Equal("https://open.bigmodel.cn/api/anthropic/v1/messages", options.MessagesUrl);
        Assert.Equal("opus-alias", options.Model);
        Assert.Equal("keychain-key", options.ApiKey);
        Assert.False(options.UseBearerAuth);

        var defaults = ClaudeEndpointOptions.Resolve(null, _ => null);
        Assert.True(defaults.IsOfficialEndpoint);
        Assert.Equal("https://api.anthropic.com/v1/messages", defaults.MessagesUrl);
        Assert.Equal("claude-opus-5-5", defaults.Model);
    }

    [Fact]
    public async Task Third_party_request_omits_official_only_fields_and_sends_compatible_headers()
    {
        var handler = new CaptureHandler();
        using var http = new HttpClient(handler);
        var model = new ClaudeChatModel(http, () => new ClaudeEndpointOptions("https://api.longcat.chat/anthropic", "LongCat-2.5", "secret-key", false));

        var events = await CollectAsync(model.StreamAsync(SampleRequest()));
        Assert.Single(events.OfType<TextDelta>());
        Assert.Equal("https://api.longcat.chat/anthropic/v1/messages", handler.Uri!.ToString());

        using var body = JsonDocument.Parse(handler.Body!);
        var root = body.RootElement;
        Assert.Equal("LongCat-2.5", root.GetProperty("model").GetString());
        Assert.False(root.TryGetProperty("fallbacks", out _));
        Assert.False(root.TryGetProperty("output_config", out _));
        Assert.False(root.TryGetProperty("thinking", out _));
        Assert.True(root.GetProperty("tools").GetArrayLength() > 0);

        Assert.Equal("2023-06-01", handler.Headers["anthropic-version"]);
        Assert.False(handler.Headers.ContainsKey("anthropic-beta"));
        Assert.Equal("secret-key", handler.Headers["x-api-key"]);
        Assert.Equal("Bearer secret-key", handler.Headers["Authorization"]);
    }

    [Fact]
    public async Task Auth_token_sends_bearer_only_and_official_keeps_fallbacks()
    {
        var tokenHandler = new CaptureHandler();
        using var tokenHttp = new HttpClient(tokenHandler);
        var tokenModel = new ClaudeChatModel(tokenHttp, () => new ClaudeEndpointOptions("https://api.kimi.com/coding", "k3.2-flash[1m]", "tok", true));
        await CollectAsync(tokenModel.StreamAsync(SampleRequest()));
        Assert.False(tokenHandler.Headers.ContainsKey("x-api-key"));
        Assert.Equal("Bearer tok", tokenHandler.Headers["Authorization"]);

        var officialHandler = new CaptureHandler();
        using var officialHttp = new HttpClient(officialHandler);
        var officialModel = new ClaudeChatModel(officialHttp, "sk-ant");
        await CollectAsync(officialModel.StreamAsync(SampleRequest()));
        using var body = JsonDocument.Parse(officialHandler.Body!);
        Assert.True(body.RootElement.TryGetProperty("fallbacks", out _));
        Assert.True(body.RootElement.TryGetProperty("thinking", out _));
        Assert.Equal("claude-opus-5-5", body.RootElement.GetProperty("model").GetString());
        Assert.True(officialHandler.Headers.ContainsKey("anthropic-beta"));
        Assert.False(officialHandler.Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Http_error_surfaces_provider_message_and_effective_model()
    {
        using var http = new HttpClient(new ErrorHandler(400,
            "{\"error\":{\"type\":\"invalid_request_error\",\"message\":\"Your model id does not exist: bad-model\"}}"));
        var model = new ClaudeChatModel(http, () => new ClaudeEndpointOptions("https://api.kimi.com/coding", "bad-model", "key", false));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await CollectAsync(model.StreamAsync(SampleRequest())));
        Assert.Contains("HTTP 400", error.Message);
        Assert.Contains("Your model id does not exist: bad-model", error.Message);
        Assert.Contains("bad-model", error.Message);
        Assert.Contains("api.kimi.com", error.Message);
    }

    [Fact]
    public async Task Missing_key_fails_with_actionable_message()
    {
        var model = new ClaudeChatModel(new HttpClient(new CaptureHandler()), () =>
            ClaudeEndpointOptions.Resolve(null, _ => null, null));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await CollectAsync(model.StreamAsync(SampleRequest())));
        Assert.Contains("ANTHROPIC_API_KEY", error.Message);
    }

    [Fact]
    public void Endpoint_store_roundtrips_and_survives_corrupt_file()
    {
        var path = Path.Combine(Path.GetTempPath(), "moko-endpoint-test-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var store = new ClaudeEndpointStore(path);
            store.Save(new ClaudeEndpointSettings("https://api.longcat.chat/anthropic", "LongCat-2.5"));
            Assert.Equal(new ClaudeEndpointSettings("https://api.longcat.chat/anthropic", "LongCat-2.5"), store.Load());

            File.WriteAllText(path, "{not json");
            Assert.Equal(new ClaudeEndpointSettings(), store.Load());
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Settings_view_model_saves_endpoint_without_requiring_new_key_and_shows_status()
    {
        var store = new MemoryStore();
        var keyStore = new FakeKeyStore { Configured = true };
        var vm = new SettingsViewModel(keyStore, new StubTransport(), new StubInteractions(), endpointStore: store, environment: _ => null);
        vm.BaseUrl = "https://api.longcat.chat/anthropic/";
        vm.Model = "LongCat-2.5";
        vm.SaveKeyCommand.Execute(null);

        Assert.False(vm.KeyFeedbackIsError);
        Assert.Equal(new ClaudeEndpointSettings("https://api.longcat.chat/anthropic/", "LongCat-2.5"), store.Settings);
        Assert.Contains("已保存到 Keychain", vm.ApiKeyWatermark);
        Assert.Equal("已配置", vm.ModelStatusBadge);
        Assert.Contains("LongCat-2.5", vm.ModelStatus);
        Assert.Contains("https://api.longcat.chat", vm.ModelStatus);

        vm.ResetEndpointCommand.Execute(null);
        Assert.Equal(new ClaudeEndpointSettings(), store.Settings);
        Assert.Equal(ClaudeEndpointOptions.DefaultBaseUrl, vm.BaseUrl);
        Assert.Equal(ClaudeEndpointOptions.DefaultModel, vm.Model);
    }

    private static ChatModelRequest SampleRequest() => new(
        "claude-opus-5-5",
        "system",
        [new ModelMessage("user", "hello")],
        [new ModelToolDefinition("ping", "ping tool", new System.Text.Json.Nodes.JsonObject { ["type"] = "object" })]);

    private static async Task<List<ChatModelEvent>> CollectAsync(IAsyncEnumerable<ChatModelEvent> stream)
    {
        var list = new List<ChatModelEvent>();
        await foreach (var item in stream) list.Add(item);
        return list;
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public Uri? Uri { get; private set; }
        public string? Body { get; private set; }
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri = request.RequestUri;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            foreach (var header in request.Headers) Headers[header.Key] = string.Join(",", header.Value);
            var sse = "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"hi\"}}\n\n" +
                      "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"}}\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
        }
    }

    private sealed class ErrorHandler(int status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private sealed class MemoryStore : IClaudeEndpointStore
    {
        public ClaudeEndpointSettings Settings { get; private set; } = new();
        public ClaudeEndpointSettings Load() => Settings;
        public void Save(ClaudeEndpointSettings settings) => Settings = settings;
    }

    private sealed class FakeKeyStore : IApiKeyStore
    {
        public bool Configured;
        public bool IsConfigured() => Configured;
        public void SaveApiKey(string apiKey) => Configured = true;
        public void Clear() => Configured = false;
    }

    private sealed class StubTransport : IObservationTransport
    {
        public bool IsConnected => false;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class StubInteractions : IUserInteractions
    {
        public Task<bool> ConfirmAsync(string title, string message, string confirmLabel) => Task.FromResult(false);
        public Task<IReadOnlyList<string>> PickImagesAsync() => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<string>> PickDocumentsAsync() => Task.FromResult<IReadOnlyList<string>>([]);
    }
}
