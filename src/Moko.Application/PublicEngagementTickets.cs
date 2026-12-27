using System.Text.Json;
using Moko.Domain;
using Moko.Publishing;

namespace Moko.Application;

public sealed record PublicEngagementTicketPayload(
    string Kind,
    string NoteId,
    bool Enabled,
    ulong? TabId,
    string? ExpectedAccountId,
    DateTimeOffset CreatedAt);

public sealed record PublicEngagementTicket(string Token, DateTimeOffset ExpiresAt, PublicEngagementTicketPayload Payload);

/// <summary>
/// 公域赞/藏待确认票据（持久化在 action_tickets 表，单次原子消费，10 分钟过期，非消费 Peek 供 UI 展示核对）。
/// </summary>
public sealed class PublicEngagementTickets(IMokoStore store, Func<DateTimeOffset>? clock = null)
{
    public const string TicketKind = "public_engagement";
    public const string TokenPrefix = "pe_";
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    public PublicEngagementTicket Create(PublicEngagementTicketPayload payload)
    {
        if (payload.Kind is not ("like" or "collect")) throw new InvalidOperationException("赞藏票据 kind 仅支持 like 或 collect。");
        if (string.IsNullOrWhiteSpace(payload.NoteId) || payload.NoteId.Length != 24 || !payload.NoteId.All(Uri.IsHexDigit))
            throw new InvalidOperationException("note_id 必须是 24 位十六进制笔记 ID。");
        var token = TokenPrefix + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var expiresAt = _clock().AddMinutes(10);
        store.SaveActionTicket(token, TicketKind, JsonSerializer.Serialize(payload, MokoJson.Options), expiresAt);
        return new PublicEngagementTicket(token, expiresAt, payload);
    }

    public PublicEngagementTicketPayload? Consume(string? token) =>
        Deserialize(token is null ? null : store.TryConsumeActionTicket(token, TicketKind, _clock()));

    public PublicEngagementTicketPayload? Peek(string? token) =>
        string.IsNullOrEmpty(token) ? null : Deserialize(store.PeekActionTicket(token, TicketKind, _clock()));

    public bool Cancel(string? token) =>
        !string.IsNullOrEmpty(token) && store.TryConsumeActionTicket(token, TicketKind, _clock()) is not null;

    private static PublicEngagementTicketPayload? Deserialize(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<PublicEngagementTicketPayload>(json, MokoJson.Options); }
        catch (JsonException) { return null; }
    }
}
