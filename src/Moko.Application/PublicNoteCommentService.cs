using System.Text.RegularExpressions;
using Moko.Domain;
using Moko.Publishing;

namespace Moko.Application;

public sealed record PublicNoteCommentRequest
{
    public string Mode { get; init; } = "top"; // top | reply
    public string NoteId { get; init; } = "";
    public string? CommentId { get; init; }
    public string? CommentAuthor { get; init; }
    public string Text { get; init; } = "";
    public string AccountId { get; init; } = "";
    public ulong? TabId { get; init; }
    public string TicketId { get; init; } = "";
}

/// <summary>
/// 公域一级评论与楼中楼回评执行状态机（仅在用户确认票据被消费后由工程调用）。
/// 已实机校准：点击评论 .reply 后复用底部同一个 #noteContainer #content-textarea 输入框，并出现 .btn.cancel（回复态标识）；
/// .reply 按钮文本可能是回复数数字而非「回复」二字，因此严格按目标评论行矩形包含关系定位 .reply。
/// </summary>
public sealed partial class PublicNoteCommentService(
    PlatformRegistry registry,
    IEffectExecutor executor,
    IMokoStore store,
    SemaphoreSlim? browserGate = null,
    Func<DateTimeOffset>? clock = null,
    PublicInteractionRateLimiter? rateLimiter = null,
    Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
{
    private readonly SemaphoreSlim _browserGate = browserGate ?? new SemaphoreSlim(1, 1);
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly PublicInteractionRateLimiter _rateLimiter = rateLimiter ?? new PublicInteractionRateLimiter(store);
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delayAsync ?? ((ts, ct) => Task.Delay(ts, ct));

    public async Task<CommentActionResult> ExecuteAsync(PublicNoteCommentRequest req, CancellationToken ct)
    {
        var text = (req.Text ?? "").Trim();
        if (text.Length < 1 || text.Length > 500)
            return new CommentActionResult(false, "invalid_text", "评论文本长度需在 1–500 字之间。");
        var noteId = (req.NoteId ?? "").Trim().ToLowerInvariant();
        if (noteId.Length != 24 || !noteId.All(Uri.IsHexDigit))
            return new CommentActionResult(false, "invalid_argument", "note_id 必须是 24 位十六进制笔记 ID。");
        if (string.IsNullOrWhiteSpace(req.AccountId))
            return new CommentActionResult(false, "invalid_argument", "缺少预期账号 account_id，已拒绝执行。");
        if (req.Mode is not ("top" or "reply") || (req.Mode == "reply" && string.IsNullOrWhiteSpace(req.CommentId)))
            return new CommentActionResult(false, "invalid_argument", "评论模式或目标 comment_id 参数不合法。");

        var navigator = new PublicNoteModalNavigator(registry, executor, _browserGate, _delay);
        ulong tabId = req.TabId ?? 0;
        string? currentAccount = null;

        try
        {
            // 1. 前置只读检查（不点任何按钮）
            var initial = await navigator.ObserveListAsync(req.TabId, ct).ConfigureAwait(false);
            tabId = initial.TabId ?? req.TabId ?? 0;
            var hard0 = HardBlock(initial);
            if (hard0 is not null) return FailAndAudit(req, noteId, tabId, currentAccount, hard0.Value.Code, hard0.Value.Message);

            currentAccount = PublicAccountIdentity.ExtractUserId(initial);
            if (!string.Equals(currentAccount, req.AccountId.Trim(), StringComparison.Ordinal))
                return FailAndAudit(req, noteId, tabId, currentAccount, "account_mismatch", $"当前公域登录账号 ({currentAccount ?? "未识别"}) 与预期账号 ({req.AccountId}) 不一致，已拒绝发表评论。");

            // 2. 打开目标详情弹层（当前弹层已匹配则直接复用；否则点卡片，绝不裸 URL 导航）
            var open = await navigator.OpenDetailByNoteIdAsync(tabId, noteId, ct).ConfigureAwait(false);
            if (!open.Ok)
                return FailAndAudit(req, noteId, tabId, currentAccount, open.Code, string.IsNullOrWhiteSpace(open.Message) ? "未能打开目标笔记详情。" : open.Message);

            var checkBlock = HardBlock(open.Observation!);
            if (checkBlock is not null) return FailAndAudit(req, noteId, tabId, currentAccount, checkBlock.Value.Code, checkBlock.Value.Message);
            currentAccount = PublicAccountIdentity.ExtractUserId(open.Observation!) ?? currentAccount;
            if (!string.Equals(currentAccount, req.AccountId.Trim(), StringComparison.Ordinal))
                return FailAndAudit(req, noteId, tabId, currentAccount, "account_mismatch", "打开详情后检测到登录账号与预期不一致，已中止未输入评论。");

            // 3. 频率护栏
            var rate = _rateLimiter.Check("comment", noteId, null, _clock());
            if (!rate.Allowed) return FailAndAudit(req, noteId, tabId, currentAccount, rate.Code, rate.RetryAfterSeconds is { } sec ? $"{rate.Message}（建议约 {sec} 秒后重试，retry_after_seconds={sec}）" : rate.Message);

            // 4. 楼中楼：精确找到目标评论行并点它自己的 .reply，确认进入回复态（出现 .btn.cancel）
            if (req.Mode == "reply")
            {
                var located = await TryClickTargetReplyAsync(tabId, req, ct).ConfigureAwait(false);
                if (!located.Ok) return FailAndAudit(req, noteId, tabId, currentAccount, located.Code, located.Message);

                var inReplyMode = false;
                for (var i = 0; i < 4; i++)
                {
                    if (i > 0) await _delay(TimeSpan.FromSeconds(0.8), ct).ConfigureAwait(false);
                    var modeObs = await ObserveDirectGuardedAsync(tabId, ct).ConfigureAwait(false);
                    if (modeObs.Elements.Any(e => e.Key == "xhs.pub_reply_cancel" && e.Safe && e.Visible))
                    {
                        inReplyMode = true;
                        break;
                    }
                }
                if (!inReplyMode)
                    return FailAndAudit(req, noteId, tabId, currentAccount, "reply_mode_not_ready", "点击回复后未确认进入目标评论的回复态，已中止未输入文字。");
            }

            // 5. 持锁临界区：填写 -> 回读值与按钮可用态 -> 单次提交 -> 回读新评论出现
            return await FillAndSubmitLockedAsync(tabId, req, text, currentAccount, ct).ConfigureAwait(false);
        }
        catch (CommentStepException ex)
        {
            return FailAndAudit(req, noteId, tabId, currentAccount, ex.Code, ex.Message);
        }
        catch (ExecutorException ex) when (!ct.IsCancellationRequested)
        {
            return FailAndAudit(req, noteId, tabId, currentAccount, "observe_failed", TruncateMsg(ex.Message));
        }
    }

    private async Task<(bool Ok, string Code, string Message)> TryClickTargetReplyAsync(ulong tabId, PublicNoteCommentRequest req, CancellationToken ct)
    {
        var obs = await ObserveDirectGuardedAsync(tabId, ct).ConfigureAwait(false);
        var block = HardBlock(obs);
        if (block is not null) throw new CommentStepException(block.Value.Code, block.Value.Message);

        var targetDomId = "comment-" + req.CommentId!.Trim();
        ElementSnapshot? row = null;
        for (var i = 0; i < obs.Elements.Count; i++)
        {
            var e = obs.Elements[i];
            if (e.Key == "xhs.pub_comment_item" && e.Safe &&
                (e.Attributes.GetValueOrDefault("id") == targetDomId || e.Attributes.GetValueOrDefault("id") == req.CommentId.Trim()))
            {
                row = e;
                break;
            }
        }
        if (row is null)
            return (false, "comment_not_visible", "当前详情评论区 DOM 中未找到目标评论（可能回复未展开或评论已不可见）；为安全起见未点击展开或盲评，请手动展开后重试。");

        if (!string.IsNullOrWhiteSpace(req.CommentAuthor))
        {
            var rowAuthors = obs.Elements
                .Where(e => e.Key == "xhs.pub_comment_author" && e.Safe &&
                    e.Bounds.X >= row.Bounds.X - 20 && e.Bounds.X <= row.Bounds.X + row.Bounds.Width &&
                    e.Bounds.Y >= row.Bounds.Y && e.Bounds.Y <= row.Bounds.Y + row.Bounds.Height)
                .ToList();
            if (rowAuthors.Count > 0)
            {
                var authorText = FirstLine(Text(rowAuthors[0]));
                if (!authorText.Contains(req.CommentAuthor.Trim(), StringComparison.Ordinal) && !req.CommentAuthor.Trim().Contains(authorText, StringComparison.Ordinal))
                    return (false, "comment_author_mismatch", $"目标评论作者 ({authorText}) 与预期 ({req.CommentAuthor}) 不一致，已中止未回复。");
            }
        }

        var rb = row.Bounds;
        for (var i = 0; i < obs.Elements.Count; i++)
        {
            var e = obs.Elements[i];
            if (e.Key != "xhs.pub_comment_reply_btn" || !e.Safe || !e.Visible || !e.Enabled) continue;
            var cx = e.Bounds.X + e.Bounds.Width / 2;
            var cy = e.Bounds.Y + e.Bounds.Height / 2;
            if (cx >= rb.X && cx <= rb.X + rb.Width && cy >= rb.Y && cy <= rb.Y + rb.Height)
            {
                await RunClickDirectGuardedAsync(new BrowserAction { Kind = ActionType.Click, Target = $"{e.Key}#{i}" }, obs, ct).ConfigureAwait(false);
                return (true, "", "");
            }
        }
        return (false, "comment_not_visible", "目标评论当前未在可视区域内挂载可见的回复按钮（需先滚动评论区使其可见）；已安全停止未点击。");
    }

    private async Task<CommentActionResult> FillAndSubmitLockedAsync(ulong tabId, PublicNoteCommentRequest req, string text, string? accountAtStart, CancellationToken ct)
    {
        if (!await _browserGate.WaitAsync(0, ct).ConfigureAwait(false))
            return FailAndAudit(req, req.NoteId, tabId, accountAtStart, "browser_busy", "浏览器正被其他任务占用，请稍后重试。");

        try
        {
            var query = new ObservationQuery
            {
                TabId = tabId,
                Selectors = registry.GetSelectors("xiaohongshu").Where(s => s.Key is
                    "xhs.pub_note_container" or "xhs.pub_profile_self_link" or "xhs.pub_login_modal" or "xhs.guard_captcha"
                    or "xhs.pub_comment_input" or "xhs.pub_comment_input_surface" or "xhs.pub_comment_submit" or "xhs.pub_comment_body" or "xhs.pub_toast").ToArray(),
                StorageKeys = [],
            };

            var fresh = await executor.ObserveAsync(query, ct).ConfigureAwait(false);
            var block = HardBlock(fresh);
            if (block is not null) throw new CommentStepException(block.Value.Code, block.Value.Message);
            if (PublicNoteParser.ExtractNoteId(fresh.Url) != req.NoteId)
                throw new CommentStepException("note_id_mismatch", "填写前详情弹层笔记 ID 发生变化，已中止未输入。");
            var freshAccount = PublicAccountIdentity.ExtractUserId(fresh);
            if (!string.Equals(freshAccount, req.AccountId.Trim(), StringComparison.Ordinal))
                throw new CommentStepException("account_mismatch", "填写前检测到当前公域登录账号变化，已中止未输入。");

            var inputIdx = FindIndex(fresh, "xhs.pub_comment_input");
            if (inputIdx < 0) throw new CommentStepException("input_not_ready", "未找到可见的评论输入框，已中止。");

            // 小红书未激活时由 .not-active 占位提示层覆盖 #content-textarea（elementFromPoint 拿不到输入框）；
            // 先点击二者共同的承载容器 .content-edit 让平台自行激活并移除占位层，再重观察输入框进行粘贴。
            if (!fresh.Elements[inputIdx].Focused)
            {
                var surfaceIdx = FindIndex(fresh, "xhs.pub_comment_input_surface");
                if (surfaceIdx >= 0)
                {
                    await executor.PrepareInteractiveTabAsync(tabId, ct).ConfigureAwait(false);
                    await executor.ExecuteAsync(new BrowserAction { Kind = ActionType.Click, Target = $"xhs.pub_comment_input_surface#{surfaceIdx}" }, fresh with { TabId = fresh.TabId ?? tabId }, ct).ConfigureAwait(false);
                    await executor.AfterActionAsync(ct).ConfigureAwait(false);
                    await _delay(TimeSpan.FromSeconds(0.4), ct).ConfigureAwait(false);

                    fresh = await executor.ObserveAsync(query, ct).ConfigureAwait(false);
                    var blockAfterActivate = HardBlock(fresh);
                    if (blockAfterActivate is not null) throw new CommentStepException(blockAfterActivate.Value.Code, blockAfterActivate.Value.Message);
                    if (PublicNoteParser.ExtractNoteId(fresh.Url) != req.NoteId)
                        throw new CommentStepException("note_id_mismatch", "激活评论输入框后详情弹层笔记 ID 发生变化，已中止未输入。");
                    var accountAfterActivate = PublicAccountIdentity.ExtractUserId(fresh);
                    if (!string.Equals(accountAfterActivate, req.AccountId.Trim(), StringComparison.Ordinal))
                        throw new CommentStepException("account_mismatch", "激活评论输入框后检测到登录账号变化，已中止未输入。");
                    inputIdx = FindIndex(fresh, "xhs.pub_comment_input");
                    if (inputIdx < 0) throw new CommentStepException("input_not_ready", "激活后未找到可见的评论输入框，已中止。");
                }
            }

            await executor.PrepareInteractiveTabAsync(tabId, ct).ConfigureAwait(false);
            await executor.ExecuteAsync(new BrowserAction { Kind = ActionType.PasteText, Target = $"xhs.pub_comment_input#{inputIdx}", Text = text }, fresh with { TabId = fresh.TabId ?? tabId }, ct).ConfigureAwait(false);
            await executor.AfterActionAsync(ct).ConfigureAwait(false);

            await _delay(TimeSpan.FromSeconds(0.8), ct).ConfigureAwait(false);
            var verify = await executor.ObserveAsync(query, ct).ConfigureAwait(false);
            if (PublicNoteParser.ExtractNoteId(verify.Url) != req.NoteId)
                throw new CommentStepException("note_id_mismatch", "发送前详情弹层笔记 ID 发生变化，已中止未提交。");

            var inputNode = verify.Elements.FirstOrDefault(e => e.Key == "xhs.pub_comment_input" && e.Safe);
            var inputText = Normalize(inputNode is null ? "" : Text(inputNode));
            if (!string.Equals(inputText, Normalize(text), StringComparison.Ordinal))
            {
                store.SavePublicInteractionAudit(new PublicInteractionAudit("comment", req.NoteId, req.CommentId, accountAtStart, tabId, "manual_ticket", "input_mismatch", null, null, _clock(), req.TicketId));
                return new CommentActionResult(false, "input_mismatch", "输入框回读内容与实际要发送的评论不一致，已中止未点击发送，请检查页面输入框。");
            }

            var submitIdx = FindIndex(verify, "xhs.pub_comment_submit");
            if (submitIdx < 0) throw new CommentStepException("submit_not_ready", "未找到可见的发送按钮，已中止。");
            var submitNode = verify.Elements[submitIdx];
            var submitClasses = submitNode.Attributes.GetValueOrDefault("class") ?? "";
            if (submitClasses.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("gray", StringComparer.Ordinal) || !submitNode.Enabled)
            {
                store.SavePublicInteractionAudit(new PublicInteractionAudit("comment", req.NoteId, req.CommentId, accountAtStart, tabId, "manual_ticket", "submit_not_ready", null, null, _clock(), req.TicketId));
                return new CommentActionResult(false, "submit_not_ready", "发送按钮仍为灰置不可用状态，已中止未点击。");
            }

            var verifyAccount = PublicAccountIdentity.ExtractUserId(verify);
            if (!string.Equals(verifyAccount, req.AccountId.Trim(), StringComparison.Ordinal))
            {
                store.SavePublicInteractionAudit(new PublicInteractionAudit("comment", req.NoteId, req.CommentId, verifyAccount, tabId, "manual_ticket", "account_mismatch", null, null, _clock(), req.TicketId));
                return new CommentActionResult(false, "account_mismatch", "发送前最后一次核对发现登录账号已变化，已中止未提交评论。");
            }

            var normalizedTarget = Normalize(text);
            var beforeMatch = verify.Elements.Count(e => e.Key == "xhs.pub_comment_body" && e.Safe && ContainsNormalized(Text(e), normalizedTarget));

            await executor.PrepareInteractiveTabAsync(tabId, ct).ConfigureAwait(false);
            await executor.ExecuteAsync(new BrowserAction { Kind = ActionType.Click, Target = $"xhs.pub_comment_submit#{submitIdx}" }, verify with { TabId = verify.TabId ?? tabId }, ct).ConfigureAwait(false);
            await executor.AfterActionAsync(ct).ConfigureAwait(false);
            _rateLimiter.RecordAttempt(_clock()); // 发送点击已发生即启动 3s 冷却（即使回读 unverified 或失败 toast）

            for (var round = 0; round < 4; round++)
            {
                await _delay(TimeSpan.FromSeconds(1.5), ct).ConfigureAwait(false);
                var read = await executor.ObserveAsync(query, ct).ConfigureAwait(false);

                var toast = read.Elements.FirstOrDefault(e => e.Key == "xhs.pub_toast" && e.Safe && e.Visible && !string.IsNullOrWhiteSpace(Text(e)));
                var toastText = toast is null ? null : Text(toast);
                if (toastText is not null && FailureToastRegex().IsMatch(toastText))
                {
                    var code = toastText.Contains("频繁", StringComparison.Ordinal) || toastText.Contains("稍后重试", StringComparison.Ordinal) ? "rate_limited" : "content_rejected";
                    store.SavePublicInteractionAudit(new PublicInteractionAudit("comment", req.NoteId, req.CommentId, accountAtStart, tabId, "manual_ticket", code, null, toastText, _clock(), req.TicketId));
                    return new CommentActionResult(false, code, $"平台返回明确提示：{TruncateMsg(toastText)}（已停止，不会自动重发）。");
                }

                var afterMatch = read.Elements.Count(e => e.Key == "xhs.pub_comment_body" && e.Safe && ContainsNormalized(Text(e), normalizedTarget));
                if (afterMatch > beforeMatch)
                {
                    var now = _clock();
                    _rateLimiter.RecordSuccess("comment", req.NoteId, null, now);
                    store.SavePublicInteractionAudit(new PublicInteractionAudit("comment", req.NoteId, req.CommentId, accountAtStart, tabId, "manual_ticket", "changed", null, req.Mode == "reply" ? "reply_sent" : "comment_sent", now, req.TicketId));
                    return new CommentActionResult(true, "verified_sent", "评论已发表并回读确认出现在列表中。");
                }
            }

            store.SavePublicInteractionAudit(new PublicInteractionAudit("comment", req.NoteId, req.CommentId, accountAtStart, tabId, "manual_ticket", "unverified", null, null, _clock(), req.TicketId));
            return new CommentActionResult(false, "unverified", "已点击发送但未在页面回读到新评论，请人工查看页面确认；系统不会自动重发。");
        }
        catch (CommentStepException ex)
        {
            return FailAndAudit(req, req.NoteId, tabId, accountAtStart, ex.Code, ex.Message);
        }
        finally
        {
            _browserGate.Release();
        }
    }

    private async Task<Observation> ObserveDirectGuardedAsync(ulong tabId, CancellationToken ct)
    {
        if (!await _browserGate.WaitAsync(0, ct).ConfigureAwait(false)) throw new CommentStepException("browser_busy", "浏览器正忙（发布或其他任务进行中），请稍后重试。");
        try
        {
            var selectors = registry.GetSelectors("xiaohongshu").Where(s => s.Key is
                "xhs.pub_note_container" or "xhs.pub_profile_self_link" or "xhs.pub_login_modal" or "xhs.guard_captcha"
                or "xhs.pub_comment_input" or "xhs.pub_comment_submit" or "xhs.pub_reply_cancel"
                or "xhs.pub_comment_item" or "xhs.pub_comment_author" or "xhs.pub_comment_body" or "xhs.pub_comment_reply_btn").ToArray();
            var obs = await executor.ObserveAsync(new ObservationQuery { TabId = tabId, Selectors = selectors, StorageKeys = [] }, ct).ConfigureAwait(false);
            return obs.TabId is null ? obs with { TabId = tabId } : obs;
        }
        finally { _browserGate.Release(); }
    }

    private async Task RunClickDirectGuardedAsync(BrowserAction action, Observation obs, CancellationToken ct)
    {
        if (!await _browserGate.WaitAsync(0, ct).ConfigureAwait(false)) throw new CommentStepException("browser_busy", "浏览器正忙，请稍后重试。");
        try
        {
            await executor.PrepareInteractiveTabAsync(obs.TabId, ct).ConfigureAwait(false);
            await executor.ExecuteAsync(action, obs, ct).ConfigureAwait(false);
            await executor.AfterActionAsync(ct).ConfigureAwait(false);
        }
        finally { _browserGate.Release(); }
    }

    private CommentActionResult FailAndAudit(PublicNoteCommentRequest req, string noteId, ulong tabId, string? accountId, string code, string message)
    {
        store.SavePublicInteractionAudit(new PublicInteractionAudit("comment", noteId, req.CommentId, accountId, tabId, "manual_ticket", code, null, null, _clock(), req.TicketId));
        return new CommentActionResult(false, code, message);
    }

    private (string Code, string Message)? HardBlock(Observation obs)
    {
        var profile = registry.TryGetSensingProfile("xiaohongshu");
        if (profile is null) return null;
        var b = PageStateEvaluator.Evaluate(profile, obs.Url, obs, null).Blockers.FirstOrDefault(x => x.Code is "login_required" or "captcha_or_challenge" or "risk_redirect");
        return b is null ? null : (b.Code, b.Message);
    }

    private static int FindIndex(Observation obs, string key)
    {
        for (var i = 0; i < obs.Elements.Count; i++)
        {
            var e = obs.Elements[i];
            if (e.Key == key && e.Safe && e.Visible && e.Enabled) return i;
        }
        return -1;
    }

    private static string Text(ElementSnapshot e) => !string.IsNullOrEmpty(e.Value) ? e.Value : e.Text ?? "";
    private static string FirstLine(string s) => s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
    private static string Normalize(string s) => s.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
    private static bool ContainsNormalized(string haystack, string needle) => Normalize(haystack).Contains(needle, StringComparison.Ordinal);
    private static string TruncateMsg(string? m) => string.IsNullOrWhiteSpace(m) ? "操作失败" : m.Length <= 160 ? m : m[..160];

    [GeneratedRegex("频繁|稍后重试|违规|敏感词|失败|操作异常|风险", RegexOptions.CultureInvariant, 100)]
    private static partial Regex FailureToastRegex();

    private sealed class CommentStepException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }
}
