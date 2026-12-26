using System.Text.Json.Nodes;
using Moko.Publishing;

namespace Moko.Application.DevProbe;

/// <summary>开发期探针桥协议常量。与 Chrome Native Messaging 的 native.sock 完全隔离，仅 Debug 构建开启。</summary>
public static class DevProbeProtocol
{
    public const string RequestType = "dev_probe_request";
    public const string ResponseType = "dev_probe_response";
    public const string PingType = "dev_probe_ping";

    public static string DefaultSocketPath() =>
        Environment.GetEnvironmentVariable("MOKO_DEV_PROBE_SOCKET") is { Length: > 0 } custom
            ? custom
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Application Support", "com.moko.app", "avalonia", "dev-probe.sock");

    public static JsonObject CreateRequest(string command, JsonObject? parameters = null) => new()
    {
        ["type"] = RequestType,
        ["protocol_version"] = NativeFrames.ProtocolVersion,
        ["request_id"] = Guid.NewGuid().ToString("N"),
        ["command"] = command,
        ["params"] = parameters?.DeepClone() ?? new JsonObject(),
    };

    public static JsonObject BuildResponse(string? requestId, bool ok, JsonNode? result = null, JsonObject? error = null) => new()
    {
        ["type"] = ResponseType,
        ["protocol_version"] = NativeFrames.ProtocolVersion,
        ["request_id"] = requestId,
        ["ok"] = ok,
        ["result"] = result?.DeepClone(),
        ["error"] = error?.DeepClone(),
    };

    public static JsonObject Error(string code, string message, bool retryable = false, string? hint = null) => new()
    {
        ["code"] = code,
        ["message"] = message,
        ["retryable"] = retryable,
        ["hint"] = hint,
    };
}

public sealed class DevProbeException(string code, string message, string? hint = null) : Exception(message)
{
    public string Code { get; } = code;
    public string? Hint { get; } = hint;
}
