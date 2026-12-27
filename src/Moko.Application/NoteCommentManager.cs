using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Domain;
using Moko.Publishing;

namespace Moko.Application;

public sealed record ReplyCommentSnapshot(string NoteId, string CommentId, string CommentAuthor, string ReplyText, string AccountId);

public sealed record ReplyCommentTicket(string Token, DateTimeOffset ExpiresAt, ReplyCommentSnapshot Snapshot);

public sealed record CommentActionResult(bool Ok, string Code, string Message);

/// <summary>评论回复的强确认执行门：单次 token 快照绑定，输入回读一致才提交，且单次执行提交按钮至多点击一次。</summary>
public sealed class NoteCommentManager
{
    private const string EntryUrlBase = "https://creator.xiaohongshu.com/new/comment-manager";
    private readonly IReadOnlyList<SelectorQuery> _selectors;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _sync = new();
    private readonly Dictionary<string, TicketEntry> _tickets = new(StringComparer.Ordinal);
    private readonly IMokoStore? _store;
    private const string TicketKind = "comment_reply";

    private sealed class TicketEntry(ReplyCommentTicket Ticket)
    {
        public ReplyCommentTicket Ticket { get; } = Ticket;
        public bool Consumed { get; set; }
    }

    public NoteCommentManager(IReadOnlyList<SelectorQuery> selectors, Func<DateTimeOffset>? clock = null, IMokoStore? store = null)
    {
        _selectors = selectors;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _store = store;
    }

    public NoteCommentManager(IReadOnlyList<SelectorQuery> selectors, IMokoStore store) : this(selectors, null, store) { }

    public ReplyCommentTicket CreateReplyTicket(ReplyCommentSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.NoteId) || string.IsNullOrWhiteSpace(snapshot.CommentId) || string.IsNullOrWhiteSpace(snapshot.AccountId))
            throw new ArgumentException("回复快照必须包含笔记 ID、评论 ID 与目标账号", nameof(snapshot));
        var text = (snapshot.ReplyText ?? "").Trim();
        if (text.Length == 0 || text.Length > 300) throw new ArgumentException("回复内容需在 1-300 字以内", nameof(snapshot));
        var ticket = new ReplyCommentTicket(Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"), _clock().AddMinutes(5), snapshot with { ReplyText = text });
        if (_store is not null)
            _store.SaveActionTicket(ticket.Token, TicketKind, JsonSerializer.Serialize(ticket.Snapshot), ticket.ExpiresAt);
        else
            lock (_sync) _tickets[ticket.Token] = new TicketEntry(ticket);
        return ticket;
    }

    public Task<CommentActionResult> ModerateCommentAsync(string action, string commentId, IEffectExecutor executor, CancellationToken cancellationToken) =>
        Task.FromResult(new CommentActionResult(false, "needs_human", "置顶或删除评论属于高敏操作，默认需人工在浏览器中核对并执行"));

    public async Task<CommentActionResult> ReplyToCommentAsync(string token, IEffectExecutor executor, CancellationToken cancellationToken)
    {
        ReplyCommentSnapshot? snapshot;
        if (_store is not null)
        {
            var payload = _store.TryConsumeActionTicket(token ?? "", TicketKind, _clock());
            if (payload is null) return new CommentActionResult(false, "token_invalid", "回复确认凭证不存在、已使用或已过期");
            snapshot = JsonSerializer.Deserialize<ReplyCommentSnapshot>(payload);
        }
        else
        {
            TicketEntry? entry;
            lock (_sync)
            {
                if (!_tickets.TryGetValue(token ?? "", out entry) || entry.Consumed)
                    return new CommentActionResult(false, "token_invalid", "回复确认凭证不存在或已使用");
                if (_clock() > entry.Ticket.ExpiresAt)
                {
                    entry.Consumed = true;
                    return new CommentActionResult(false, "token_expired", "回复确认凭证已过期，请重新确认回复内容");
                }
                entry.Consumed = true;
            }
            snapshot = entry.Ticket.Snapshot;
        }
        if (snapshot is null) return new CommentActionResult(false, "token_invalid", "回复确认快照损坏");
        var query = new ObservationQuery
        {
            Selectors = _selectors.Where(s => s.Key is "xhs.comment_row" or "xhs.comment_reply_input" or "xhs.comment_reply_submit" or "xhs.comment_reply_trigger" or "xhs.guard").ToArray(),
            StorageKeys = ["USER_INFO_FOR_BIZ"],
        };

        try
        {
            var replyEntryUrl = $"{EntryUrlBase}?noteId={Uri.EscapeDataString(snapshot.NoteId)}&commentType=ordinary";
            await executor.ExecuteAsync(new BrowserAction { Kind = ActionType.Navigate, Url = replyEntryUrl }, new Observation(), cancellationToken).ConfigureAwait(false);
            ulong? pinnedTabId = null;
            var submitClicked = false;
            var triggerClicked = false;
            var pasteAttempts = 0;
            var openWaits = 0;
            var confirmWaits = 0;

            for (var step = 0; step < 45; step++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var obs = await executor.ObserveAsync(query with { TabId = pinnedTabId }, cancellationToken).ConfigureAwait(false);
                if (obs.TabId is { } tid) pinnedTabId = tid;

                if (obs.Url.Contains("login", StringComparison.OrdinalIgnoreCase) || obs.Elements.Any(e => e.Key == "xhs.guard" && e.Safe && e.Visible))
                    return new CommentActionResult(false, "needs_human", "页面需要登录或验证，已停止评论回复");

                if (!AccountMatches(obs, snapshot.AccountId))
                    return new CommentActionResult(false, "target_mismatch", "当前页面账号与回复确认账号不一致，已停止");

                var rows = obs.Elements.Where(e => e.Key == "xhs.comment_row" && e.Safe &&
                    (e.Attributes.GetValueOrDefault("data-comment-id") == snapshot.CommentId || e.Attributes.GetValueOrDefault("id") == snapshot.CommentId)).ToList();
                if (rows.Count != 1) return new CommentActionResult(false, "target_mismatch", "未找到唯一目标评论（可能已被删除），未执行回复");
                var row = rows[0];
                if (snapshot.CommentAuthor.Length > 0 && (row.Text ?? "").Contains(snapshot.CommentAuthor, StringComparison.Ordinal) is false)
                {
                    var authorAttr = row.Attributes.GetValueOrDefault("data-author") ?? "";
                    if (authorAttr != snapshot.CommentAuthor)
                        return new CommentActionResult(false, "target_mismatch", "目标评论作者与确认快照不符，未执行回复");
                }

                if (submitClicked)
                {
                    var confirmed = (row.Text ?? "").Contains(snapshot.ReplyText, StringComparison.Ordinal) ||
                        obs.Elements.Any(e => e.Key == "xhs.comment_reply_success" && e.Safe && e.Visible && (e.Text ?? "").Contains("成功", StringComparison.Ordinal));
                    if (confirmed) return new CommentActionResult(true, "succeeded", "已回复目标评论");
                    if (confirmWaits++ >= 10) return new CommentActionResult(false, "needs_human", "回复已点击提交但未回读到确认；为避免重复回复不再重试提交，请人工核对");
                    await WaitBriefly(executor, pinnedTabId, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var inputs = obs.Elements.Where(e => e.Key == "xhs.comment_reply_input" && e.Safe && e.Enabled && e.Visible && BelongsTo(e, row, snapshot.CommentId)).ToList();
                if (inputs.Count > 1) return new CommentActionResult(false, "needs_human", "目标评论的回复输入框不唯一，已停止");
                if (inputs.Count == 0)
                {
                    if (!triggerClicked)
                    {
                        var triggers = obs.Elements.Where(e => e.Key == "xhs.comment_reply_trigger" && e.Safe && e.Enabled && e.Visible && BelongsTo(e, row, snapshot.CommentId)).ToList();
                        if (triggers.Count != 1) return new CommentActionResult(false, "needs_human", "目标评论的回复入口不唯一或不存在");
                        await ClickElement(executor, obs, "xhs.comment_reply_trigger", triggers[0], cancellationToken).ConfigureAwait(false);
                        triggerClicked = true;
                        continue;
                    }
                    if (openWaits++ >= 10) return new CommentActionResult(false, "needs_human", "回复输入框未正常打开，已停止");
                    await WaitBriefly(executor, pinnedTabId, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var input = inputs[0];
                var currentInput = (input.Value ?? "").Trim();
                if (currentInput.Length > 0 && currentInput != snapshot.ReplyText)
                    return new CommentActionResult(false, "needs_human", "回复输入框存在其它未提交文本，为避免覆盖已停止操作");
                if (currentInput != snapshot.ReplyText)
                {
                    if (pasteAttempts++ >= 5) return new CommentActionResult(false, "needs_human", "回复内容写入后回读与确认快照不符，未点击提交");
                    await executor.ExecuteAsync(new BrowserAction
                    {
                        Kind = ActionType.PasteText,
                        Target = ElementTarget(obs, "xhs.comment_reply_input", input),
                        Text = snapshot.ReplyText,
                    }, obs, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var submits = obs.Elements.Where(e => e.Key == "xhs.comment_reply_submit" && e.Safe && e.Enabled && e.Visible && BelongsTo(e, row, snapshot.CommentId)).ToList();
                if (submits.Count != 1) return new CommentActionResult(false, "needs_human", "回复提交按钮不唯一或不可见，未点击提交");
                await executor.ExecuteAsync(new BrowserAction
                {
                    Kind = ActionType.Click,
                    Target = ElementTarget(obs, "xhs.comment_reply_submit", submits[0]),
                    Committing = false,
                }, obs, cancellationToken).ConfigureAwait(false);
                submitClicked = true;
            }
            return new CommentActionResult(false, "needs_human", "评论回复步骤预算耗尽，请人工核对");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new CommentActionResult(false, "needs_human", "评论回复已取消，请人工核对");
        }
        catch (Exception error)
        {
            return new CommentActionResult(false, "needs_human", "执行评论回复时发生异常：" + (error.Message.Length > 120 ? error.Message[..120] : error.Message));
        }
    }

    private static bool AccountMatches(Observation obs, string expectedAccountId)
    {
        if (!obs.Storage.TryGetValue("USER_INFO_FOR_BIZ", out var raw) || string.IsNullOrWhiteSpace(raw)) return false;
        try { return JsonNode.Parse(raw)?["userId"]?.GetValue<string>() == expectedAccountId; }
        catch { return false; }
    }

    private static bool BelongsTo(ElementSnapshot child, ElementSnapshot row, string commentId)
    {
        if (child.Attributes.GetValueOrDefault("data-comment-id") is { Length: > 0 } id) return id == commentId;
        return child.Bounds.Y >= row.Bounds.Y - 2 && child.Bounds.Y <= row.Bounds.Y + row.Bounds.Height + 80;
    }

    private static string ElementTarget(Observation obs, string key, ElementSnapshot element)
    {
        for (var i = 0; i < obs.Elements.Count; i++)
            if (ReferenceEquals(obs.Elements[i], element)) return $"{key}#{i}";
        return key;
    }

    private static Task ClickElement(IEffectExecutor executor, Observation obs, string key, ElementSnapshot element, CancellationToken ct) =>
        executor.ExecuteAsync(new BrowserAction { Kind = ActionType.Click, Target = ElementTarget(obs, key, element), Committing = false }, obs, ct);

    private static Task WaitBriefly(IEffectExecutor executor, ulong? tabId, CancellationToken ct) =>
        executor.ExecuteAsync(new BrowserAction { Kind = ActionType.Wait, DurationMs = 300 }, new Observation { TabId = tabId }, ct);
}
