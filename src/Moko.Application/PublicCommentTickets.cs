using System.Text.Json;
using Moko.Domain;
using Moko.Publishing;

namespace Moko.Application;

public sealed record PublicCommentTicketPayload(
    string Mode,
    string NoteId,
    string? CommentId,
    string? CommentAuthor,
    string Text,
    string AccountId,
    ulong? TabId,
    DateTimeOffset CreatedAt);

public sealed record PublicCommentTicket(string Token, DateTimeOffset ExpiresAt, PublicCommentTicketPayload Payload);

/// <summary>
/// 公域评论待确认票据（强制人工确认，不提供免确认配置）。
/// 持久化在 action_tickets 表，10 分钟过期，单次原子消费。
/// </summary>
public sealed class PublicCommentTickets(IMokoStore store, Func<DateTimeOffset>? clock = null)
{
    public const string TicketKind = "public_comment";
    public const string TokenPrefix = "pc_";
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    public PublicCommentTicket Create(PublicCommentTicketPayload payload)
    {
        if (payload.Mode is not ("top" or "reply")) throw new InvalidOperationException("评论类型仅支持 top（一级评论）或 reply（楼中楼回评）。");
        if (string.IsNullOrWhiteSpace(payload.NoteId) || payload.NoteId.Length != 24 || !payload.NoteId.All(Uri.IsHexDigit))
            throw new InvalidOperationException("note_id 必须是 24 位十六进制笔记 ID。");
        var text = (payload.Text ?? "").Trim();
        if (text.Length < 1 || text.Length > 500) throw new InvalidOperationException("评论文本长度需在 1–500 字之间（已去除首尾空白）。");
        if (string.IsNullOrWhiteSpace(payload.AccountId)) throw new InvalidOperationException("account_id（预期执行账号 userId）不能为空，执行时会与当前登录账号核对。");
        if (payload.Mode == "reply" && string.IsNullOrWhiteSpace(payload.CommentId))
            throw new InvalidOperationException("楼中楼回评必须提供 comment_id。");

        var normalized = payload with { Text = text, AccountId = payload.AccountId.Trim(), NoteId = payload.NoteId.Trim().ToLowerInvariant() };
        var token = TokenPrefix + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var expiresAt = _clock().AddMinutes(10);
        store.SaveActionTicket(token, TicketKind, JsonSerializer.Serialize(normalized, MokoJson.Options), expiresAt);
        return new PublicCommentTicket(token, expiresAt, normalized);
    }

    public PublicCommentTicketPayload? Consume(string? token) =>
        Deserialize(token is null ? null : store.TryConsumeActionTicket(token, TicketKind, _clock()));

    public PublicCommentTicketPayload? Peek(string? token) =>
        string.IsNullOrEmpty(token) ? null : Deserialize(store.PeekActionTicket(token, TicketKind, _clock()));

    public bool Cancel(string? token) =>
        !string.IsNullOrEmpty(token) && store.TryConsumeActionTicket(token, TicketKind, _clock()) is not null;

    private static PublicCommentTicketPayload? Deserialize(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<PublicCommentTicketPayload>(json, MokoJson.Options); }
        catch (JsonException) { return null; }
    }
}
