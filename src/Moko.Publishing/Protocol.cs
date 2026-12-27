using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Moko.Publishing;

public static class MokoJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
}

public sealed record PlatformDescriptor(
    string Id,
    string DisplayName,
    string AdapterVersion,
    uint ProtocolVersion,
    IReadOnlyList<string> Capabilities);

public sealed record PublishDraft(
    string Id,
    string PlatformId,
    long SourceRevision,
    long Revision,
    string? Title,
    string Body,
    IReadOnlyList<string> AssetIds,
    IReadOnlyList<string> Tags,
    JsonObject Config)
{
    public static JsonObject DefaultConfig() => [];
}

public sealed record ValidationIssue(string Code, string Message, string? Field);

public sealed record Rect(double X, double Y, double Width, double Height);

public enum ReadRule
{
    Auto,
    Value,
    Text,
    Paragraphs,
}

public sealed record SelectorQuery
{
    public string Key { get; init; } = "";
    public string Selector { get; init; } = "";
    public IReadOnlyList<string> Attributes { get; init; } = [];
    public string? Exclude { get; init; }
    public ReadRule Read { get; init; }
}

public sealed record ObservationQuery
{
    public ulong? TabId { get; init; }
    public IReadOnlyList<SelectorQuery> Selectors { get; init; } = [];
    public IReadOnlyList<string> StorageKeys { get; init; } = [];
    public int? MaxAttempts { get; init; }
    public bool? IncludeHit { get; init; }
}

public sealed record ElementSnapshot
{
    public string Key { get; set; } = "";
    public string? Role { get; set; }
    public string? Text { get; set; }
    public Rect Bounds { get; set; } = new(0, 0, 0, 0);
    public bool Visible { get; set; }
    public bool Enabled { get; set; }
    public string? Value { get; set; }
    public Dictionary<string, string> Attributes { get; set; } = [];
    public bool Focused { get; set; }
    public bool CaretAtEnd { get; set; }
    public Rect? CaretBounds { get; set; }
    public bool? Multiple { get; set; }
    public bool Safe { get; set; } = true;
    public bool? Hit { get; set; }

    public ElementSnapshot DeepCopy() => this with
    {
        Bounds = Bounds with { },
        CaretBounds = CaretBounds is null ? null : CaretBounds with { },
        Attributes = new Dictionary<string, string>(Attributes),
    };
}

public sealed record Viewport(double Width, double Height);

public sealed record BrowserWindowMetrics(
    double ScreenX,
    double ScreenY,
    double OuterWidth,
    double OuterHeight,
    double InnerWidth,
    double InnerHeight,
    double DevicePixelRatio);

public sealed record Observation
{
    public string Url { get; init; } = "";
    public string Title { get; init; } = "";
    public DateTimeOffset CapturedAt { get; init; }
    public IList<ElementSnapshot> Elements { get; init; } = [];
    public Dictionary<string, JsonNode?> PageState { get; init; } = [];
    public Viewport? Viewport { get; init; }
    public BrowserWindowMetrics? Window { get; init; }
    public ObservationQuery Query { get; init; } = new();
    public ulong? TabId { get; init; }
    public Dictionary<string, string> Storage { get; init; } = [];

    public Observation DeepCopy() => this with
    {
        Elements = Elements.Select(element => element.DeepCopy()).ToList(),
        PageState = PageState.ToDictionary(pair => pair.Key, pair => pair.Value?.DeepClone()),
        Query = Query with { Selectors = Query.Selectors.ToArray(), StorageKeys = Query.StorageKeys.ToArray() },
        Storage = new Dictionary<string, string>(Storage),
    };
}

public sealed record AdapterState(string Step, JsonObject Data)
{
    public static AdapterState Create(string step) => new(step, []);

    public AdapterState DeepCopy() => new(Step, Data.DeepClone().AsObject());
}

public enum ActionType
{
    Navigate,
    Click,
    TypeText,
    PasteText,
    InsertText,
    KeyPress,
    Hover,
    Scroll,
    UploadFiles,
    Wait,
}

public sealed record BrowserAction
{
    public ActionType Kind { get; init; }
    public string? Url { get; init; }
    public string? Target { get; init; }
    public string? Text { get; init; }
    public string? Key { get; init; }
    public int? Repeat { get; init; }
    public IReadOnlyList<string>? Paths { get; init; }
    public ulong? DurationMs { get; init; }
    public double? DeltaY { get; init; }
    public bool Committing { get; init; }
    public long? TimeoutMs { get; init; }
    public bool InPlace { get; init; }

    public static BrowserAction New(ActionType kind) => new() { Kind = kind };
    public static BrowserAction Commit(ActionType kind) => new() { Kind = kind, Committing = true };
    public BrowserAction WithTimeout(long timeoutMs) => this with { TimeoutMs = timeoutMs };
}

public enum DecisionType
{
    Act,
    NeedsHuman,
    Succeeded,
    Failed,
}

public sealed record AdapterDecision
{
    public DecisionType Type { get; init; }
    public AdapterState State { get; init; } = AdapterState.Create("start");
    public BrowserAction? Action { get; init; }
    public string? Message { get; init; }

    public static AdapterDecision Act(AdapterState state, BrowserAction action) => new() { Type = DecisionType.Act, State = state, Action = action };
    public static AdapterDecision NeedsHuman(AdapterState state, string reason) => new() { Type = DecisionType.NeedsHuman, State = state, Message = reason };
    public static AdapterDecision Succeeded(AdapterState state, string summary) => new() { Type = DecisionType.Succeeded, State = state, Message = summary };
    public static AdapterDecision Failed(AdapterState state, string error) => new() { Type = DecisionType.Failed, State = state, Message = error };
}

public enum PublishTaskStatus
{
    Running,
    NeedsHuman,
    Succeeded,
    Failed,
    Cancelled,
}

public sealed record AuditEvent(long Sequence, DateTimeOffset Timestamp, string Kind, JsonNode Detail);

public sealed record PublishTaskResult(
    Guid TaskId,
    string PlatformId,
    PublishTaskStatus Status,
    AdapterState State,
    string? Message,
    IReadOnlyList<ValidationIssue> ValidationIssues,
    IReadOnlyList<AuditEvent> Events,
    string? PublishedUrl = null,
    string? ExternalContentId = null,
    string? PlatformStatus = null);
