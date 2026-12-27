using Moko.Publishing;

namespace Moko.Application;

public sealed record PublicModalOpenResult
{
    public bool Ok { get; init; }
    public string Code { get; init; } = "";
    public string Message { get; init; } = "";
    public ulong TabId { get; init; }
    public Observation? Observation { get; init; }
    public PublicNoteDetail? Detail { get; init; }
}

/// <summary>
/// 共享的公域详情弹层「按卡片可信点击打开 / 安全关闭」协调器。
/// 绝不裸导航无 xsec_token 的 /explore/{id} URL；打开后核对 URL noteId 一致，关闭失败提供 Escape 兜底并明确报告。
/// 供 M2 深度采集与 M3 赞藏/评论互动复用。所有浏览器动作走 IEffectExecutor（生产为 BrowserExecutor macOS 可信输入）。
/// </summary>
public sealed class PublicNoteModalNavigator(
    PlatformRegistry registry,
    IEffectExecutor executor,
    SemaphoreSlim? browserGate = null,
    Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
{
    private readonly SemaphoreSlim _browserGate = browserGate ?? new SemaphoreSlim(1, 1);
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delayAsync ?? ((ts, ct) => Task.Delay(ts, ct));

    private IReadOnlyList<SelectorQuery> ListDetailSelectors =>
        registry.GetSelectors("xiaohongshu").Where(s => s.Key is
            "xhs.pub_feed_card" or "xhs.pub_card_cover" or "xhs.pub_card_title" or "xhs.pub_note_container" or "xhs.pub_modal_close"
            or "xhs.pub_login_modal" or "xhs.guard_captcha" or "xhs.pub_profile_self_link"
            or "xhs.pub_note_title" or "xhs.pub_note_desc" or "xhs.pub_note_tag" or "xhs.pub_note_author" or "xhs.pub_note_date"
            or "xhs.pub_note_like_use" or "xhs.pub_note_like_count" or "xhs.pub_note_collect_use" or "xhs.pub_note_collect_count"
            or "xhs.pub_note_chat" or "xhs.pub_video_player"
            or "xhs.pub_comment_item" or "xhs.pub_comment_body" or "xhs.pub_comment_author" or "xhs.pub_comment_date"
            or "xhs.pub_comment_like" or "xhs.pub_comment_expand").ToArray();

    public async Task<Observation> ObserveListAsync(ulong? tabId, CancellationToken ct)
    {
        return await WithGateAsync(async () =>
        {
            var obs = await executor.ObserveAsync(new ObservationQuery { TabId = tabId, Selectors = ListDetailSelectors, StorageKeys = [] }, ct).ConfigureAwait(false);
            return obs.TabId is null && tabId.HasValue ? obs with { TabId = tabId } : obs;
        }, ct).ConfigureAwait(false);
    }

    public async Task<PublicModalOpenResult> OpenDetailByNoteIdAsync(ulong tabId, string noteId, CancellationToken ct)
    {
        var profile = registry.TryGetSensingProfile("xiaohongshu");
        try
        {
            var obs = await ObserveListAsync(tabId, ct).ConfigureAwait(false);
            EnsureNoHardBlock(obs, profile);
            var currentTab = obs.TabId ?? tabId;

            if (HasDetailContainer(obs) && PublicNoteParser.ExtractNoteId(obs.Url) == noteId)
                return Success(currentTab, obs);

            if (HasDetailContainer(obs))
            {
                if (!await CloseModalAsync(currentTab, ct).ConfigureAwait(false))
                    return Fail(currentTab, "modal_close_failed", "已有其他详情弹层打开且无法关闭，停止本次操作。", true);
                obs = await ObserveListAsync(currentTab, ct).ConfigureAwait(false);
                EnsureNoHardBlock(obs, profile);
            }

            // 在当前列表 DOM 中查找目标卡片链接：优先在 DOM 里定位再向目标滚动（支持向上滚回视口上方卡片），
            // 仅对 DOM 尚未挂载的卡片做有限次发现滚动，避免只向下盲滚永远错过上方目标。
            var clicked = false;
            var discoveryScrolls = 0;
            for (var step = 0; step < 12; step++)
            {
                obs = await ObserveListAsync(currentTab, ct).ConfigureAwait(false);
                EnsureNoHardBlock(obs, profile);
                currentTab = obs.TabId ?? currentTab;
                if (HasDetailContainer(obs))
                {
                    if (PublicNoteParser.ExtractNoteId(obs.Url) == noteId)
                        return Success(currentTab, obs);
                    return Fail(currentTab, "unexpected_modal_state", "列表页意外打开未预期的详情弹层，已安全停止。", true);
                }

                var found = FindCardLinkInDom(obs, noteId);
                if (found is not null)
                {
                    var (element, idx) = found.Value;
                    if (!element.Visible)
                    {
                        var viewportHeight = obs.Window?.InnerHeight ?? 800;
                        var centerY = element.Bounds.Y + element.Bounds.Height / 2;
                        var desired = (int)Math.Round(centerY - viewportHeight * 0.35);
                        var delta = Math.Clamp(desired, -900, 900);
                        if (Math.Abs(delta) < 60) delta = delta < 0 ? -90 : 90;
                        await RunActionGuardedAsync(new BrowserAction { Kind = ActionType.Scroll, DeltaY = delta, Target = FindScrollAnchor(obs) }, obs with { TabId = currentTab }, ct).ConfigureAwait(false);
                        await _delay(TimeSpan.FromSeconds(0.7), ct).ConfigureAwait(false);
                        continue;
                    }

                    try
                    {
                        await ClickGuardedAsync(new BrowserAction { Kind = ActionType.Click, Target = $"{element.Key}#{idx}" }, obs with { TabId = currentTab }, ct).ConfigureAwait(false);
                        clicked = true;
                        break;
                    }
                    catch (ExecutorException ex) when (!ct.IsCancellationRequested)
                    {
                        var focusOrTab = ex.Message.Contains("焦点", StringComparison.Ordinal) || ex.Message.Contains("标签", StringComparison.Ordinal) || ex.Message.Contains("接管", StringComparison.Ordinal);
                        return Fail(currentTab, "open_click_failed", $"点击笔记卡片失败：{ex.Message}", !focusOrTab);
                    }
                }

                if (discoveryScrolls >= 3) break;
                discoveryScrolls++;
                var anchor = FindScrollAnchor(obs);
                await RunActionGuardedAsync(new BrowserAction { Kind = ActionType.Scroll, DeltaY = 700, Target = anchor }, obs with { TabId = currentTab }, ct).ConfigureAwait(false);
                await _delay(TimeSpan.FromSeconds(1.0), ct).ConfigureAwait(false);
            }

            if (!clicked)
                return Fail(currentTab, "note_card_not_found", $"当前列表页 DOM 中未找到笔记 {noteId} 的卡片链接（已有限滚动查找）；请先用 search_public_notes 检索或传入包含该卡片的 tab_id。", retryable: false);

            // 等待弹层打开并核对 noteId（兼容 SPA pushState 或整页加载后的 native host 短暂重连）
            for (var attempt = 0; attempt < 8; attempt++)
            {
                await _delay(TimeSpan.FromSeconds(1.0), ct).ConfigureAwait(false);
                Observation poll;
                try
                {
                    poll = await ObserveListAsync(currentTab, ct).ConfigureAwait(false);
                }
                catch (ExecutorException) when (!ct.IsCancellationRequested)
                {
                    continue;
                }
                EnsureNoHardBlock(poll, profile);
                currentTab = poll.TabId ?? currentTab;
                if (!HasDetailContainer(poll)) continue;

                var openedId = PublicNoteParser.ExtractNoteId(poll.Url);
                if (openedId == noteId)
                    return Success(currentTab, poll);

                if (openedId is not null && openedId != noteId)
                {
                    await CloseModalAsync(currentTab, ct).ConfigureAwait(false);
                    return Fail(currentTab, "note_id_mismatch", $"点击后打开的详情 ({openedId}) 与目标 ({noteId}) 不一致，已放弃本次操作。", false);
                }
            }

            await CloseModalAsync(currentTab, ct).ConfigureAwait(false);
            return Fail(currentTab, "note_open_timeout", $"点击卡片后未在预期时间内打开笔记 {noteId} 的详情弹层。", true);
        }
        catch (ModalStepException ex)
        {
            return Fail(tabId, ex.Code, ex.Message, ex.Retryable);
        }
        catch (ExecutorException ex) when (!ct.IsCancellationRequested)
        {
            var focusOrTab = ex.Message.Contains("焦点", StringComparison.Ordinal) || ex.Message.Contains("接管", StringComparison.Ordinal);
            return Fail(tabId, "open_action_failed", $"打开详情时浏览器操作未完成：{ex.Message}", !focusOrTab);
        }
    }

    public async Task<bool> CloseModalAsync(ulong tabId, CancellationToken ct)
    {
        var closeTries = 0;
        var escaped = false;
        for (var step = 0; step < 10; step++)
        {
            Observation obs;
            try
            {
                obs = await ObserveListAsync(tabId, ct).ConfigureAwait(false);
            }
            catch (ExecutorException) when (!ct.IsCancellationRequested)
            {
                await _delay(TimeSpan.FromSeconds(0.8), ct).ConfigureAwait(false);
                continue;
            }
            if (!HasDetailContainer(obs)) return true;

            if (closeTries < 3)
            {
                var closeIdx = FindCloseIndex(obs);
                if (closeIdx >= 0)
                {
                    var el = obs.Elements[closeIdx];
                    closeTries++;
                    try
                    {
                        await ClickGuardedAsync(new BrowserAction { Kind = ActionType.Click, Target = $"{el.Key}#{closeIdx}" }, obs with { TabId = obs.TabId ?? tabId }, ct).ConfigureAwait(false);
                    }
                    catch (ExecutorException) when (!ct.IsCancellationRequested)
                    {
                        // 点击失败走下一轮重试或 Escape 兜底
                    }
                }
            }
            else if (!escaped)
            {
                escaped = true;
                try
                {
                    await RunActionGuardedAsync(new BrowserAction { Kind = ActionType.KeyPress, Key = "Escape" }, new Observation { TabId = obs.TabId ?? tabId }, ct).ConfigureAwait(false);
                }
                catch (ExecutorException) when (!ct.IsCancellationRequested) { }
            }

            await _delay(TimeSpan.FromSeconds(0.8), ct).ConfigureAwait(false);
        }

        try
        {
            var finalObs = await ObserveListAsync(tabId, ct).ConfigureAwait(false);
            return !HasDetailContainer(finalObs);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    public static bool HasDetailContainer(Observation obs) =>
        obs.Elements.Any(e => e.Key == "xhs.pub_note_container" && e.Safe);

    private static (ElementSnapshot Element, int Index)? FindCardLinkInDom(Observation obs, string noteId)
    {
        (ElementSnapshot Element, int Index)? fallback = null;
        for (var i = 0; i < obs.Elements.Count; i++)
        {
            var e = obs.Elements[i];
            if (e.Key is not ("xhs.pub_card_cover" or "xhs.pub_card_title") || !e.Safe || !e.Enabled) continue;
            if (PublicNoteParser.ExtractNoteId(e.Attributes.GetValueOrDefault("href")) != noteId) continue;
            // 优先用封面大链接定位与点击；若封面不在当前视口但标题链接已在视口内，也可直接用标题
            if (e.Key == "xhs.pub_card_cover") return (e, i);
            if (e.Visible) return (e, i);
            fallback ??= (e, i);
        }
        return fallback;
    }

    private static int FindCloseIndex(Observation obs)
    {
        for (var i = 0; i < obs.Elements.Count; i++)
        {
            var e = obs.Elements[i];
            if (e.Key == "xhs.pub_modal_close" && e.Safe && e.Visible && e.Enabled) return i;
        }
        return -1;
    }

    private static string? FindScrollAnchor(Observation obs)
    {
        for (var i = 0; i < obs.Elements.Count; i++)
        {
            var e = obs.Elements[i];
            if (e.Key == "xhs.pub_feed_card" && e.Safe && e.Visible) return $"{e.Key}#{i}";
        }
        return null;
    }

    private async Task ClickGuardedAsync(BrowserAction action, Observation obs, CancellationToken ct) =>
        await RunActionGuardedAsync(action with { Kind = ActionType.Click }, obs, ct).ConfigureAwait(false);

    private async Task RunActionGuardedAsync(BrowserAction action, Observation obs, CancellationToken ct)
    {
        await WithGateAsync(async () =>
        {
            await executor.PrepareInteractiveTabAsync(obs.TabId, ct).ConfigureAwait(false);
            await executor.ExecuteAsync(action, obs, ct).ConfigureAwait(false);
            await executor.AfterActionAsync(ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    private async Task<T> WithGateAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        if (!await _browserGate.WaitAsync(0, ct).ConfigureAwait(false))
            throw new ModalStepException("browser_busy", "浏览器正被发布或其他任务占用，请稍后重试。", true);
        try { return await work().ConfigureAwait(false); }
        finally { _browserGate.Release(); }
    }

    private static void EnsureNoHardBlock(Observation obs, PlatformSensingProfile? profile)
    {
        if (profile is null) return;
        var hard = PageStateEvaluator.Evaluate(profile, obs.Url, obs, null).Blockers.FirstOrDefault(b => b.Code is "login_required" or "captcha_or_challenge" or "risk_redirect");
        if (hard is not null) throw new ModalStepException(hard.Code, hard.Message, hard.Code == "risk_redirect");
    }

    private static PublicModalOpenResult Success(ulong tabId, Observation obs) => new()
    {
        Ok = true,
        TabId = tabId,
        Observation = obs,
        Detail = PublicNoteParser.Parse(obs),
    };

    private static PublicModalOpenResult Fail(ulong tabId, string code, string message, bool retryable) => new()
    {
        Ok = false,
        TabId = tabId,
        Code = code,
        Message = message,
    };

    internal sealed class ModalStepException(string code, string message, bool retryable) : Exception(message)
    {
        public string Code { get; } = code;
        public bool Retryable { get; } = retryable;
    }
}
