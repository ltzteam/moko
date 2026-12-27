using Moko.Domain;
using Moko.Publishing;

namespace Moko.Application;

public sealed record PublicLikeCollectRequest
{
    public string Kind { get; init; } = "like"; // like | collect
    public string NoteId { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public ulong? TabId { get; init; }
    public string? AccountId { get; init; }
    public string ConfirmationMode { get; init; } = "auto_confirmed_setting";
    public string? TicketId { get; init; }
}

public sealed record PublicLikeCollectResult
{
    public bool Ok { get; init; }
    public string Status { get; init; } = "";
    public string Message { get; init; } = "";
    public bool Changed { get; init; }
    public int? RetryAfterSeconds { get; init; }
    public ulong? TabId { get; init; }
    public string? NoteId { get; init; }
    public string? AccountId { get; init; }
    public bool? BeforeActive { get; init; }
    public bool? AfterActive { get; init; }
}

/// <summary>
/// 公域点赞/取消点赞、收藏/取消收藏执行状态机（窄语义，不给模型开放 selector 或坐标）。
/// 先回读 use href 幂等检查 -> 频率护栏 -> 共享门内可信点击一次 -> 回读验证 use href 切换（绝不连点第二次）。
/// </summary>
public sealed class PublicLikeCollectService(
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

    public async Task<PublicLikeCollectResult> ExecuteAsync(PublicLikeCollectRequest request, CancellationToken ct = default)
    {
        var kind = request.Kind == "collect" ? "collect" : "like";
        var noteId = (request.NoteId ?? "").Trim().ToLowerInvariant();
        if (noteId.Length != 24 || !noteId.All(Uri.IsHexDigit))
            return Result(false, "invalid_argument", "note_id 必须是 24 位十六进制笔记 ID。", request, kind, noteId);

        var activeWord = kind == "like" ? "点赞" : "收藏";
        var onWord = kind == "like" ? "已赞" : "已藏";
        var offWord = kind == "like" ? "未赞" : "未藏";
        var navigator = new PublicNoteModalNavigator(registry, executor, _browserGate, _delay);

        string? userAccount = null;
        ulong resolvedTab = request.TabId ?? 0;
        try
        {
            var initial = await navigator.ObserveListAsync(request.TabId, ct).ConfigureAwait(false);
            resolvedTab = initial.TabId ?? request.TabId ?? 0;
            var initialBlock = HardBlock(initial);
            if (initialBlock is not null)
                return FailAndAudit(kind, noteId, null, userAccount, resolvedTab, request, initialBlock.Value.Code, initialBlock.Value.Message);

            userAccount = PublicAccountIdentity.ExtractUserId(initial);
            if (!string.IsNullOrWhiteSpace(request.AccountId) && !string.Equals(userAccount, request.AccountId, StringComparison.Ordinal))
                return FailAndAudit(kind, noteId, null, userAccount, resolvedTab, request, "account_mismatch", $"当前公域页面登录账号 ({userAccount ?? "未识别"}) 与预期账号 ({request.AccountId}) 不一致，已拒绝执行。");

            var open = await navigator.OpenDetailByNoteIdAsync(resolvedTab, noteId, ct).ConfigureAwait(false);
            if (!open.Ok || open.Observation is null || open.Detail is null)
            {
                var msg = string.IsNullOrWhiteSpace(open.Message) ? $"未能打开笔记 {noteId} 的详情弹层。" : open.Message;
                return FailAndAudit(kind, noteId, null, userAccount, resolvedTab, request, open.Code.Length > 0 ? open.Code : "note_open_failed", msg);
            }

            var before = kind == "like" ? open.Detail.IsLiked : open.Detail.IsCollected;
            var stateOnCode = kind == "like" ? "liked" : "collected";
            var stateOffCode = kind == "like" ? "unliked" : "uncollected";
            var beforeText = before is null ? "unknown" : before.Value ? stateOnCode : stateOffCode;
            var afterWord = request.Enabled ? onWord : offWord;
            var afterCode = request.Enabled ? stateOnCode : stateOffCode;

            if (before is null)
                return FailAndAudit(kind, noteId, null, userAccount, resolvedTab, request, $"{kind}_state_unknown", $"无法确认笔记当前{activeWord}状态（缺少图标标记），已安全停止未点击。", beforeText);

            if (before.Value == request.Enabled)
            {
                store.SavePublicInteractionAudit(new PublicInteractionAudit(kind, noteId, null, userAccount, resolvedTab, request.ConfirmationMode, "already_satisfied", beforeText, beforeText, _clock(), request.TicketId));
                return Result(true, "already_satisfied", $"当前已处于{afterWord}状态，无需重复点击。", request, kind, noteId) with
                {
                    Changed = false,
                    TabId = resolvedTab,
                    NoteId = noteId,
                    AccountId = userAccount,
                    BeforeActive = before,
                    AfterActive = before,
                };
            }

            var rate = _rateLimiter.Check(kind, noteId, request.Enabled, _clock());
            if (!rate.Allowed)
                return FailAndAudit(kind, noteId, null, userAccount, resolvedTab, request, rate.Code, rate.Message, beforeText) with { RetryAfterSeconds = rate.RetryAfterSeconds };

            // 临界区：直接持门完成最后一次观察核对 + 单次点击 + 回读，避免释放间隙被其他任务改页
            if (!await _browserGate.WaitAsync(0, ct).ConfigureAwait(false))
                return FailAndAudit(kind, noteId, null, userAccount, resolvedTab, request, "browser_busy", "浏览器正忙（发布或其他浏览器操作进行中），请稍后重试。", beforeText, retryable: true);

            try
            {
                var verifySelectors = registry.GetSelectors("xiaohongshu")
                    .Where(s => s.Key is "xhs.pub_note_container" or "xhs.pub_note_like" or "xhs.pub_note_collect" or "xhs.pub_note_like_use"
                        or "xhs.pub_note_collect_use" or "xhs.pub_note_like_count" or "xhs.pub_note_collect_count" or "xhs.pub_login_modal" or "xhs.guard_captcha" or "xhs.pub_profile_self_link")
                    .ToArray();
                var query = new ObservationQuery { TabId = resolvedTab, Selectors = verifySelectors, StorageKeys = [] };

                var fresh = await executor.ObserveAsync(query, ct).ConfigureAwait(false);
                var freshBlock = HardBlock(fresh);
                if (freshBlock is not null)
                    return FailAndAudit(kind, noteId, null, userAccount, resolvedTab, request, freshBlock.Value.Code, freshBlock.Value.Message, beforeText);
                if (PublicNoteParser.ExtractNoteId(fresh.Url) != noteId)
                    return FailAndAudit(kind, noteId, null, userAccount, resolvedTab, request, "note_id_mismatch", "执行前详情弹层笔记 ID 发生变化，已中止未点击。", beforeText);
                var freshAccount = PublicAccountIdentity.ExtractUserId(fresh);
                if (!string.Equals(freshAccount, userAccount, StringComparison.Ordinal) ||
                    (!string.IsNullOrWhiteSpace(request.AccountId) && !string.Equals(freshAccount, request.AccountId, StringComparison.Ordinal)))
                    return FailAndAudit(kind, noteId, null, freshAccount, resolvedTab, request, "account_mismatch", "点击前检测到当前公域登录账号发生变化，已中止未点击。", beforeText);

                var btnKey = kind == "like" ? "xhs.pub_note_like" : "xhs.pub_note_collect";
                var btnIdx = FindIndex(fresh, btnKey);
                if (btnIdx < 0)
                    return FailAndAudit(kind, noteId, null, userAccount, resolvedTab, request, $"{activeWord}_button_not_found", $"未找到可见的{activeWord}按钮，已中止未点击。", beforeText);

                await executor.PrepareInteractiveTabAsync(fresh.TabId ?? resolvedTab, ct).ConfigureAwait(false);
                await executor.ExecuteAsync(new BrowserAction { Kind = ActionType.Click, Target = $"{btnKey}#{btnIdx}" }, fresh with { TabId = fresh.TabId ?? resolvedTab }, ct).ConfigureAwait(false);
                await executor.AfterActionAsync(ct).ConfigureAwait(false);
                _rateLimiter.RecordAttempt(_clock()); // 物理点击已发生即启动 3s 冷却（即使后续回读 unverified）

                bool? after = null;
                for (var read = 0; read < 2; read++)
                {
                    await _delay(TimeSpan.FromSeconds(1.5), ct).ConfigureAwait(false);
                    var readObs = await executor.ObserveAsync(query, ct).ConfigureAwait(false);
                    var parsed = PublicNoteParser.Parse(readObs);
                    after = kind == "like" ? parsed?.IsLiked : parsed?.IsCollected;
                    if (after == request.Enabled)
                    {
                        var now = _clock();
                        _rateLimiter.RecordSuccess(kind, noteId, request.Enabled, now);
                        store.SavePublicInteractionAudit(new PublicInteractionAudit(kind, noteId, null, userAccount, resolvedTab, request.ConfirmationMode, "changed", beforeText, afterCode, now, request.TicketId));
                        return new PublicLikeCollectResult
                        {
                            Ok = true,
                            Status = "changed",
                            Message = $"已完成{afterWord}并回读确认。",
                            Changed = true,
                            TabId = resolvedTab,
                            NoteId = noteId,
                            AccountId = userAccount,
                            BeforeActive = before,
                            AfterActive = after,
                        };
                    }
                }

                store.SavePublicInteractionAudit(new PublicInteractionAudit(kind, noteId, null, userAccount, resolvedTab, request.ConfirmationMode, "unverified", beforeText, after is null ? "unknown" : after.Value ? stateOnCode : stateOffCode, _clock(), request.TicketId));
                return new PublicLikeCollectResult
                {
                    Ok = false,
                    Status = "unverified",
                    Message = $"点击后回读未确认{activeWord}状态已变更，系统不会自动重试点击，请人工查看页面确认。",
                    Changed = false,
                    TabId = resolvedTab,
                    NoteId = noteId,
                    AccountId = userAccount,
                    BeforeActive = before,
                    AfterActive = after,
                };
            }
            finally
            {
                _browserGate.Release();
            }
        }
        catch (ExecutorException ex) when (!ct.IsCancellationRequested)
        {
            return FailAndAudit(kind, noteId, null, userAccount, resolvedTab, request, "observe_failed", FriendlyMessage(ex.Message), null, true);
        }
    }

    private PublicLikeCollectResult FailAndAudit(string kind, string noteId, string? commentId, string? accountId, ulong? tabId, PublicLikeCollectRequest req, string code, string message, string? beforeText = null, bool retryable = false)
    {
        store.SavePublicInteractionAudit(new PublicInteractionAudit(kind, noteId, commentId, accountId, tabId, req.ConfirmationMode, code, beforeText, null, _clock(), req.TicketId));
        return new PublicLikeCollectResult
        {
            Ok = false,
            Status = code,
            Message = message,
            Changed = false,
            TabId = tabId,
            NoteId = noteId,
            AccountId = accountId,
            BeforeActive = ParseStateText(beforeText),
        };
    }


    private PublicLikeCollectResult Result(bool ok, string status, string message, PublicLikeCollectRequest req, string kind, string noteId) =>
        new() { Ok = ok, Status = status, Message = message, NoteId = noteId, TabId = req.TabId };

    private static bool? ParseStateText(string? text) => text switch
    {
        "liked" or "collected" => true,
        "unliked" or "uncollected" => false,
        _ => null,
    };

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

    private static string FriendlyMessage(string? m) => string.IsNullOrWhiteSpace(m) ? "浏览器观察或点击失败" : m.Length <= 200 ? m : m[..200];
}
