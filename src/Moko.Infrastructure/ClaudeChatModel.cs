using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Moko.Infrastructure;

public sealed class ClaudeChatModel : Application.IChatModel
{
    private readonly HttpClient _http;
    private readonly string _apiKey;

    public ClaudeChatModel(HttpClient http, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("请先配置 Claude API Key");
        _http = http;
        _apiKey = apiKey;
        if (!_http.DefaultRequestHeaders.Contains("anthropic-version")) _http.DefaultRequestHeaders.Add("anthropic-version", "2026-10-21");
        if (!_http.DefaultRequestHeaders.Contains("anthropic-beta")) _http.DefaultRequestHeaders.Add("anthropic-beta", "server-side-fallback-2026-07-01");
    }

    public async IAsyncEnumerable<Application.ChatModelEvent> StreamAsync(
        Application.ChatModelRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages");
        httpRequest.Headers.Add("x-api-key", _apiKey);
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        httpRequest.Content = new StringContent(BuildRequest(request).ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Claude API 返回 HTTP {(int)response.StatusCode}，请检查配置或稍后重试");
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

    private static JsonObject BuildRequest(Application.ChatModelRequest request) => new()
    {
        ["model"] = request.Model,
        ["max_tokens"] = 16000,
        ["thinking"] = new JsonObject { ["type"] = "adaptive" },
        ["output_config"] = new JsonObject { ["effort"] = "medium" },
        ["fallbacks"] = "default",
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
