using Moko.Domain;
using Moko.Publishing;

namespace Moko.Application;

/// <summary>
/// 公域待确认互动票据的统一执行/取消入口（桌面确认卡回调调用）。
/// 每次执行先原子消费票据（单次有效、过期拒绝），随后进入对应工程状态机，绝不绕过确认直接执行。
/// </summary>
public sealed class PublicActionTicketExecutor(
    IMokoStore store,
    PlatformRegistry registry,
    IEffectExecutor executor,
    SemaphoreSlim? browserGate = null,
    PublicInteractionRateLimiter? rateLimiter = null,
    Func<DateTimeOffset>? clock = null,
    Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
{
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    public async Task<CommentActionResult> ExecuteTicketAsync(string token, string? editedText = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
            return new CommentActionResult(false, "token_invalid", "确认票据不能为空。");

        // 点赞/收藏票据（支持编辑文本参数忽略）
        if (token.StartsWith(PublicEngagementTickets.TokenPrefix, StringComparison.Ordinal))
        {
            var payload = new PublicEngagementTickets(store, _clock).Consume(token);
            if (payload is null) return new CommentActionResult(false, "token_invalid", "确认票据无效、已被使用或已过期，请重新让 AI 准备。");
            var service = new PublicLikeCollectService(registry, executor, store, browserGate, _clock, rateLimiter, delayAsync);
            var result = await service.ExecuteAsync(new PublicLikeCollectRequest
            {
                Kind = payload.Kind,
                NoteId = payload.NoteId,
                Enabled = payload.Enabled,
                TabId = payload.TabId,
                AccountId = payload.ExpectedAccountId,
                ConfirmationMode = "manual_ticket",
                TicketId = token,
            }, ct).ConfigureAwait(false);
            return new CommentActionResult(result.Ok, result.Status, result.Message);
        }

        // 公域评论票据（强制人工确认；确认卡允许修改文案，超长或空文本拒绝且不消费票据）
        if (token.StartsWith(PublicCommentTickets.TokenPrefix, StringComparison.Ordinal))
        {
            var tickets = new PublicCommentTickets(store, _clock);
            var peeked = tickets.Peek(token);
            if (peeked is null) return new CommentActionResult(false, "token_invalid", "确认票据无效、已被使用或已过期，请重新让 AI 准备。");

            var finalText = editedText is not null ? editedText.Trim() : peeked.Text;
            if (finalText.Length < 1 || finalText.Length > 500)
                return new CommentActionResult(false, "invalid_text", "评论文本长度需在 1–500 字之间（本次未消费票据，请修改后重试）。");

            var payload = tickets.Consume(token);
            if (payload is null) return new CommentActionResult(false, "token_invalid", "确认票据无效、已被使用或已过期。");
            var service = new PublicNoteCommentService(registry, executor, store, browserGate, _clock, rateLimiter, delayAsync);
            return await service.ExecuteAsync(new PublicNoteCommentRequest
            {
                Mode = payload.Mode,
                NoteId = payload.NoteId,
                CommentId = payload.CommentId,
                CommentAuthor = payload.CommentAuthor,
                Text = finalText,
                AccountId = payload.AccountId,
                TabId = payload.TabId,
                TicketId = token,
            }, ct).ConfigureAwait(false);
        }

        return new CommentActionResult(false, "token_invalid", "未知的确认票据类型。");
    }

    public void CancelTicket(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        if (token.StartsWith(PublicEngagementTickets.TokenPrefix, StringComparison.Ordinal))
            new PublicEngagementTickets(store, _clock).Cancel(token);
        else if (token.StartsWith(PublicCommentTickets.TokenPrefix, StringComparison.Ordinal))
            new PublicCommentTickets(store, _clock).Cancel(token);
    }
}
