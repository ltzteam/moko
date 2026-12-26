using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Moko.Publishing;

public static class BrowserPrimitiveNames
{
    public const string ExtensionInfo = "extension_info";
    public const string ListTabs = "list_tabs";
    public const string Snapshot = "snapshot";
    public const string Navigate = "navigate";
    public const string Click = "click";
    public const string Fill = "fill";
    public const string Upload = "upload";
    public const string KeyPress = "key_press";
    public const string Scroll = "scroll";
    public const string Screenshot = "screenshot";
    public const string Network = "network";
    public const string WaitFor = "wait_for";
    public const string Evaluate = "evaluate";
}

public static class BrowserPrimitiveModes
{
    public const string Standard = "standard";
    public const string DiagnosticCdp = "diagnostic_cdp";
}

public sealed record BrowserPrimitiveCommand
{
    public string Primitive { get; init; } = "";
    public string Mode { get; init; } = BrowserPrimitiveModes.Standard;
    public ulong? TabId { get; init; }
    public JsonObject Params { get; init; } = [];
    public uint TimeoutMs { get; init; } = 10000;

    [JsonIgnore]
    public string? ConfirmationToken { get; set; }
}

public sealed record BrowserPrimitiveError
{
    public string Code { get; init; } = "";
    public string Message { get; init; } = "";
    public bool Retryable { get; init; }
    public JsonObject? Details { get; init; }
}

public sealed record BrowserPrimitiveResult
{
    public bool Ok { get; init; }
    public string Primitive { get; init; } = "";
    public ulong? TabId { get; init; }
    public JsonNode? Result { get; init; }
    public BrowserPrimitiveError? Error { get; init; }

    public static BrowserPrimitiveResult Failure(string primitive, string code, string message, ulong? tabId = null, bool retryable = false, JsonObject? details = null) =>
        new() { Ok = false, Primitive = primitive, TabId = tabId, Error = new BrowserPrimitiveError { Code = code, Message = message, Retryable = retryable, Details = details } };
}

public sealed record ExtensionInfo
{
    public string ExtensionVersion { get; init; } = "";
    public uint ProtocolVersion { get; init; }
    public IReadOnlyList<string> SupportedPrimitives { get; init; } = [];
    public bool CdpAvailable { get; init; }
    public string? BuildId { get; init; }

    public static ExtensionInfo FromResultNode(JsonNode? node)
    {
        if (node is not JsonObject obj) throw new InvalidDataException("extension_info 结果不是对象");
        return obj.Deserialize<ExtensionInfo>(MokoJson.Options) ?? new ExtensionInfo();
    }
}

public sealed record BrowserTabInfo
{
    public ulong TabId { get; init; }
    public ulong WindowId { get; init; }
    public string Title { get; init; } = "";
    public string Origin { get; init; } = "";
    public string Url { get; init; } = "";
    public bool Active { get; init; }
    public string Status { get; init; } = "";
    public bool ObservableByContentScript { get; init; }
    public bool Restricted { get; init; }

    public static IReadOnlyList<BrowserTabInfo> ParseList(JsonNode? resultNode)
    {
        var array = resultNode is JsonObject obj ? obj["tabs"] as JsonArray : resultNode as JsonArray;
        if (array is null) return [];
        return array
            .OfType<JsonObject>()
            .Select(item => item.Deserialize<BrowserTabInfo>(MokoJson.Options) ?? new BrowserTabInfo())
            .ToArray();
    }
}

public sealed class BrowserPrimitiveException(BrowserPrimitiveError error)
    : Exception($"{error.Code}: {error.Message}")
{
    public BrowserPrimitiveError Error { get; } = error;
    public string Code => Error.Code;
}

public interface IBrowserPrimitiveTransport : IObservationTransport
{
    ExtensionInfo? CachedExtensionInfo => null;

    Task<BrowserPrimitiveResult> InvokePrimitiveAsync(BrowserPrimitiveCommand command, CancellationToken cancellationToken = default);

    Task<ExtensionInfo?> GetExtensionInfoAsync(CancellationToken cancellationToken);
}

public static class BrowserPrimitiveTransportExtensions
{
    public static async Task<ExtensionInfo?> QueryExtensionInfoAsync(this IBrowserPrimitiveTransport transport, CancellationToken cancellationToken)
    {
        var result = await transport.InvokePrimitiveAsync(new BrowserPrimitiveCommand
        {
            Primitive = BrowserPrimitiveNames.ExtensionInfo,
            Mode = BrowserPrimitiveModes.Standard,
            TimeoutMs = 5000,
        }, cancellationToken).ConfigureAwait(false);
        if (!result.Ok || result.Error is not null)
            throw new BrowserPrimitiveException(result.Error ?? new BrowserPrimitiveError { Code = "extension_error", Message = "扩展信息查询失败" });
        return ExtensionInfo.FromResultNode(result.Result);
    }
}

public interface IDiagnosticSessionTransport
{
    Task<bool> CloseDiagnosticSessionAsync(CancellationToken cancellationToken);
}
