using System.Text.Json.Nodes;
using Moko.Domain;

namespace Moko.Application;

public sealed record ModelToolCall(string Id, string Name, JsonObject Arguments);

public sealed record ModelMessage(
    string Role,
    string Text,
    IReadOnlyList<ModelToolCall>? ToolCalls = null,
    string? ToolCallId = null,
    string? ToolName = null);

public sealed record ModelToolDefinition(string Name, string Description, JsonObject InputSchema);

public sealed record ChatModelRequest(
    string Model,
    string SystemPrompt,
    IReadOnlyList<ModelMessage> Messages,
    IReadOnlyList<ModelToolDefinition> Tools);

public abstract record ChatModelEvent;
public sealed record TextDelta(string Text) : ChatModelEvent;
public sealed record ToolCallDelta(ModelToolCall Call) : ChatModelEvent;

public interface IChatModel
{
    IAsyncEnumerable<ChatModelEvent> StreamAsync(ChatModelRequest request, CancellationToken cancellationToken);
}

public sealed record ReferenceAttachment(string FileName, string Text);
public sealed record AgentRequest(Guid? SessionId, string Text, IReadOnlyList<ReferenceAttachment> References, IReadOnlyList<Guid> AllowedAssetIds);

public enum AgentEventType
{
    SessionCreated,
    UserMessageAppended,
    AssistantUpdated,
    DraftChanged,
    PublishPrepared,
    PublicActionPrepared,
    Completed,
}

public sealed record PublicActionCardInfo(
    string Token,
    string Kind,
    string Title,
    string TargetSummary,
    string InitialText,
    bool EditableText,
    string? AccountId,
    DateTimeOffset ExpiresAt);

public sealed record AgentEvent(
    AgentEventType Type,
    Guid SessionId,
    string? Text = null,
    CreationDraft? Draft = null,
    PublishConfirmation? Confirmation = null,
    PublicActionCardInfo? PublicCard = null,
    Guid? MessageId = null);

public sealed record AgentTurnResult(Guid SessionId, ChatMessage AssistantMessage);
