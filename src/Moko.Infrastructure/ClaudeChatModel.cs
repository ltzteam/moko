using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Moko.Infrastructure;

public sealed class ClaudeChatModel : Application.IChatModel
{
    private readonly HttpClient _http;
    private readonly Func<ClaudeEndpointOptions> _optionsProvider;

    public ClaudeChatModel(HttpClient http, string apiKey)
        : this(http, () => new ClaudeEndpointOptions(ClaudeEndpointOptions.DefaultBaseUrl, ClaudeEndpointOptions.DefaultModel, apiKey, false))
    {
        if (string.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("请先配置 Claude API Key");
    }

    public ClaudeChatModel(HttpClient http, Func<ClaudeEndpointOptions> optionsProvider)
    {
        _http = http;
        _optionsProvider = optionsProvider;
    }

    public async IAsyncEnumerable<Application.ChatModelEvent> StreamAsync(
        Application.ChatModelRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var options = _optionsProvider();
        if (string.IsNullOrWhiteSpace(options.ApiKey))
            throw new InvalidOperationException("请先配置 API Key（可在设置中保存，或设置环境变量 ANTHROPIC_API_KEY / ANTHROPIC_AUTH_TOKEN）");
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, options.MessagesUrl);
        if (options.UseBearerAuth)
            httpRequest.Headers.TryAddWithoutValidation("Authorization", $"Bearer {options.ApiKey}");
        else
        {
            httpRequest.Headers.TryAddWithoutValidation("x-api-key", options.ApiKey);
            if (!options.IsOfficialEndpoint)
                httpRequest.Headers.TryAddWithoutValidation("Authorization", $"Bearer {options.ApiKey}");
        }
        httpRequest.Headers.TryAddWithoutValidation("anthropic-version", options.IsOfficialEndpoint ? "2026-10-21" : "2023-06-01");
        if (options.IsOfficialEndpoint)
            httpRequest.Headers.TryAddWithoutValidation("anthropic-beta", "server-side-fallback-2026-07-01");
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        httpRequest.Content = new StringContent(BuildRequest(request, options).ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException($"模型接口返回 HTTP {(int)response.StatusCode}：{ExtractErrorDetail(body)}（接口 {options.BaseUrl}，模型 {options.Model}）");
        }
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        var toolBuilders = new Dictionary<int, ToolBuilder>();
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var payload = line[5..].Trim();
            if (payload.Length == 0 || payload == "[DONE]") continue;
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            var type = root.GetProperty("type").GetString();
            if (type == "error") throw new InvalidOperationException("Claude 暂时无法完成本次请求");
            if (type == "message_delta" && root.TryGetProperty("delta", out var delta))
            {
                var reason = delta.TryGetProperty("stop_reason", out var stop) ? stop.GetString() : null;
                if (reason == "refusal") throw new InvalidOperationException("Claude 无法完成这项写作请求");
                if (reason == "max_tokens") throw new InvalidOperationException("生成内容过长被截断，请缩小范围后重试");
            }
            if (type == "content_block_start")
            {
                var index = root.GetProperty("index").GetInt32();
                var block = root.GetProperty("content_block");
                if (block.GetProperty("type").GetString() == "tool_use")
                {
                    toolBuilders[index] = new ToolBuilder(block.GetProperty("id").GetString()!, block.GetProperty("name").GetString()!);
                }
            }
            else if (type == "content_block_delta")
            {
                var index = root.GetProperty("index").GetInt32();
                var contentDelta = root.GetProperty("delta");
                switch (contentDelta.GetProperty("type").GetString())
                {
                    case "text_delta":
                        yield return new Application.TextDelta(contentDelta.GetProperty("text").GetString() ?? "");
                        break;
                    case "input_json_delta":
                        if (toolBuilders.TryGetValue(index, out var builder)) builder.Json.Append(contentDelta.GetProperty("partial_json").GetString());
                        break;
                }
            }
            else if (type == "content_block_stop")
            {
                var index = root.GetProperty("index").GetInt32();
                if (toolBuilders.Remove(index, out var builder))
                {
                    var arguments = string.IsNullOrWhiteSpace(builder.Json.ToString())
                        ? new JsonObject()
                        : JsonNode.Parse(builder.Json.ToString())?.AsObject() ?? new JsonObject();
                    yield return new Application.ToolCallDelta(new Application.ModelToolCall(builder.Id, builder.Name, arguments));
                }
            }
        }
    }

    private static string ExtractErrorDetail(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "无响应详情";
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (document.RootElement.TryGetProperty("error", out var error))
                {
                    if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message))
                        return Truncate(message.GetString() ?? body);
                    if (error.ValueKind == JsonValueKind.String) return Truncate(error.GetString()!);
                }
                if (document.RootElement.TryGetProperty("message", out var topMessage) && topMessage.ValueKind == JsonValueKind.String)
                    return Truncate(topMessage.GetString()!);
            }
        }
        catch (JsonException) { }
        return Truncate(body);
    }

    private static string Truncate(string text) => text.Length <= 300 ? text : text[..300] + "...";

    private static JsonObject BuildRequest(Application.ChatModelRequest request, ClaudeEndpointOptions options)
    {
        var body = new JsonObject
        {
            ["model"] = options.Model,
            ["max_tokens"] = 16000,
            ["stream"] = true,
            ["system"] = request.SystemPrompt,
            ["tools"] = new JsonArray(request.Tools.Select(tool => (JsonNode)new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["input_schema"] = tool.InputSchema.DeepClone(),
            }).ToArray()),
            ["messages"] = new JsonArray(request.Messages.Select(BuildMessage).ToArray()),
        };
        if (options.IsOfficialEndpoint)
        {
            body["thinking"] = new JsonObject { ["type"] = "adaptive" };
            body["output_config"] = new JsonObject { ["effort"] = "medium" };
            body["fallbacks"] = "default";
        }
        return body;
    }

    private static JsonObject BuildMessage(Application.ModelMessage message)
    {
        if (message.ToolCallId is not null)
        {
            return new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "tool_result",
                    ["tool_use_id"] = message.ToolCallId,
                    ["content"] = message.Text,
                }),
            };
        }
        if (message.ToolCalls is { Count: > 0 })
        {
            var blocks = new JsonArray();
            if (!string.IsNullOrWhiteSpace(message.Text)) blocks.Add(new JsonObject { ["type"] = "text", ["text"] = message.Text });
            foreach (var call in message.ToolCalls)
            {
                blocks.Add(new JsonObject
                {
                    ["type"] = "tool_use",
                    ["id"] = call.Id,
                    ["name"] = call.Name,
                    ["input"] = call.Arguments.DeepClone(),
                });
            }
            return new JsonObject { ["role"] = "assistant", ["content"] = blocks };
        }
        return new JsonObject { ["role"] = message.Role, ["content"] = message.Text };
    }

    private sealed class ToolBuilder(string id, string name)
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public StringBuilder Json { get; } = new();
    }
}
