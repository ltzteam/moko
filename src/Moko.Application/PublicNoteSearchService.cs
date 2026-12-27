using Moko.Publishing;

namespace Moko.Application;

/// <summary>
/// 小红书公域关键词搜索编排（驱动型读取：导航搜索 URL、可信点击类型 Tab、有界滚动）。
/// 复用发布互斥门做短步骤非阻塞互斥；遇到登录/验证码/安全 404 立即熔断，绝不自动重试写动作。
/// </summary>
public sealed class PublicNoteSearchService(
    PlatformRegistry registry,
    IEffectExecutor executor,
    SemaphoreSlim? browserGate = null,
    Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
    PublicNoteSearchMemory? searchMemory = null)
{
    private readonly PublicNoteSearchMemory _searchMemory = searchMemory ?? PublicNoteSearchMemory.Shared;
    private readonly SemaphoreSlim _browserGate = browserGate ?? new SemaphoreSlim(1, 1);
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delayAsync ?? ((ts, ct) => Task.Delay(ts, ct));

    private static IReadOnlyList<SelectorQuery>? _cachedSelectors;
    private IReadOnlyList<SelectorQuery> SearchSelectors => _cachedSelectors ??= BuildSearchSelectors();

    public async Task<PublicSearchResult> SearchAsync(PublicSearchRequest request, CancellationToken cancellationToken = default)
    {
        var keyword = (request.Keyword ?? "").Trim();
        var type = string.IsNullOrWhiteSpace(request.Type) ? "all" : request.Type.Trim().ToLowerInvariant();
        var sort = string.IsNullOrWhiteSpace(request.Sort) ? "general" : request.Sort.Trim().ToLowerInvariant();

        string? validationError = null;
        if (keyword.Length == 0 || keyword.Length > 80) validationError = "keyword 不能为空且长度不能超过 80 字符。";
        else if (type is not ("all" or "image_text" or "video")) validationError = "type 仅支持 all（全部）、image_text（图文）、video（视频）。";
        else if (sort is not ("general" or "latest" or "hottest")) validationError = "sort 仅支持 general（综合）、latest（最新）、hottest（最热）。";
        if (validationError is not null)
        {
            return new PublicSearchResult
            {
                Ok = false,
                Keyword = keyword,
                Type = type,
                Sort = sort,
                Error = new SensingErrorInfo { Code = "invalid_argument", Message = validationError },
            };
        }

        var limit = Math.Clamp(request.Limit, 1, 50);
        var maxScrolls = Math.Clamp(request.MaxScrolls, 0, 3);
        var label = type switch { "image_text" => "图文", "video" => "视频", _ => "全部" };
        var profile = registry.TryGetSensingProfile("xiaohongshu");

        try
        {
            var searchUrl = "https://www.xiaohongshu.com/search_result?keyword=" + Uri.EscapeDataString(keyword);
            ulong? tabId = request.TabId;
            Observation? current = null;

            // 如果目标标签页已经是同关键词、同类型的搜索页，直接复用不重复导航
            try
            {
                var initial = await ObserveGuardedAsync(request.TabId, cancellationToken).ConfigureAwait(false);
                if (!HasHardBlock(initial, profile) && IsSearchPage(initial) && SameKeyword(initial.Url, keyword) && ActiveTypeLabel(initial) == label && IsSortSatisfied(initial, sort))
                {
                    current = initial;
                    tabId = initial.TabId ?? request.TabId;
                }
            }
            catch (ExecutorException)
            {
                // 初始标签页不可观察时按常规导航流程处理
            }

            if (current is null)
            {
                await RunBrowserActionGuardedAsync(new BrowserAction { Kind = ActionType.Navigate, Url = searchUrl }, new Observation { TabId = request.TabId }, cancellationToken).ConfigureAwait(false);
                // open -a 导航可能新开标签页：首次轮询不指定 tab_id，锁定新出现的活动标签后再固定 TabId
                current = await WaitForSearchLayoutAsync(null, label, onlyLayout: true, cancellationToken).ConfigureAwait(false);
                tabId = current.TabId ?? request.TabId;
            }

            if (ActiveTypeLabel(current) != label)
            {
                var fresh = await ObserveGuardedAsync(tabId, cancellationToken).ConfigureAwait(false);
                var tabs = fresh.Elements.Select((e, idx) => (e, idx)).Where(x => x.e.Key == "xhs.pub_search_type_tab" && x.e.Safe).ToList();
                var match = tabs.FirstOrDefault(x => LabelOf(x.e) == label && x.e.Visible && x.e.Enabled);
                if (match.e is null)
                    throw new SearchAbortException("type_tab_not_found", $"当前搜索页未找到可见的「{label}」筛选标签。", retryable: true);

                await RunBrowserActionGuardedAsync(
                    new BrowserAction { Kind = ActionType.Click, Target = $"{match.e.Key}#{match.idx}" },
                    fresh with { TabId = fresh.TabId ?? tabId }, cancellationToken).ConfigureAwait(false);
                current = await WaitForSearchLayoutAsync(fresh.TabId ?? tabId, label, onlyLayout: false, cancellationToken).ConfigureAwait(false);
                tabId = current.TabId ?? tabId;
            }

            if (!IsSortSatisfied(current, sort))
            {
                current = await ApplySortAsync(tabId, label, sort, cancellationToken).ConfigureAwait(false);
                tabId = current.TabId ?? tabId;
            }

            var merged = new List<PublicNoteCardSummary>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            void Merge(Observation obs)
            {
                foreach (var card in PublicNoteCardParser.ParseCards(obs))
                    if (seenIds.Add(card.NoteId)) merged.Add(card);
            }

            Merge(current);
            var scrolled = 0;
            var noMoreItems = false;
            while (merged.Count < limit && scrolled < maxScrolls)
            {
                var countBeforeScroll = merged.Count;
                var beforeScroll = await ObserveGuardedAsync(tabId, cancellationToken).ConfigureAwait(false);
                EnsureNoHardBlock(beforeScroll, profile);
                var scrollTarget = FindScrollAnchorTarget(beforeScroll);
                await RunBrowserActionGuardedAsync(new BrowserAction { Kind = ActionType.Scroll, DeltaY = 800, Target = scrollTarget }, beforeScroll with { TabId = beforeScroll.TabId ?? tabId }, cancellationToken).ConfigureAwait(false);
                scrolled++;
                await _delay(TimeSpan.FromSeconds(1.8), cancellationToken).ConfigureAwait(false);

                // 滚动后有限重试读取（兼容整页或局部重载后的短暂 native host 重连）
                var mergedThisScroll = false;
                for (var r = 0; r < 4; r++)
                {
                    try
                    {
                        var after = await ObserveGuardedAsync(tabId, cancellationToken).ConfigureAwait(false);
                        EnsureNoHardBlock(after, profile);
                        Merge(after);
                        mergedThisScroll = true;
                        current = after;
                        tabId = after.TabId ?? tabId;
                        break;
                    }
                    catch (ExecutorException) when (!cancellationToken.IsCancellationRequested && r < 3)
                    {
                        await _delay(TimeSpan.FromSeconds(1.2), cancellationToken).ConfigureAwait(false);
                    }
                }
                if (mergedThisScroll && merged.Count == countBeforeScroll)
                {
                    noMoreItems = true;
                    break; // 滚动到底/无新增卡片提前停止
                }
            }

            var finalNotes = merged.Take(limit).ToArray();
            _searchMemory.Remember(keyword, finalNotes.Select(n => n.NoteId));
            var stopReason = merged.Count >= limit ? "limit_reached" : noMoreItems ? "no_more_items" : "max_scrolls_reached";
            return new PublicSearchResult
            {
                Ok = true,
                Keyword = keyword,
                Type = type,
                Sort = sort,
                TabId = current.TabId ?? tabId,
                Url = StripQuery(current.Url),
                Notes = finalNotes,
                ScrolledCount = scrolled,
                StopReason = stopReason,
                ActiveTypeLabel = ActiveTypeLabel(current),
                ActiveSortLabel = ActiveSortLabel(current),
            };
        }
        catch (SearchAbortException ex)
        {
            return new PublicSearchResult
            {
                Ok = false,
                Keyword = keyword,
                Type = type,
                Sort = sort,
                TabId = request.TabId,
                Error = new SensingErrorInfo { Code = ex.Code, Message = ex.Message, Retryable = ex.Retryable },
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Fail("observation_timeout", "公域关键词搜索超时。", true, request);
        }
        catch (ExecutorException ex)
        {
            return Fail("observe_failed", TruncateMessage(ex.Message), true, request);
        }
    }

    private async Task<Observation> WaitForSearchLayoutAsync(ulong? initialTabId, string label, bool onlyLayout, CancellationToken ct)
    {
        var profile = registry.TryGetSensingProfile("xiaohongshu");
        ulong? pinned = initialTabId;
        Observation? last = null;
        for (var attempt = 0; attempt < 12; attempt++)
        {
            if (attempt > 0) await _delay(TimeSpan.FromSeconds(1.3), ct).ConfigureAwait(false);
            try
            {
                var obs = await ObserveGuardedAsync(pinned, ct).ConfigureAwait(false);
                last = obs;
                EnsureNoHardBlock(obs, profile);
                // 只有确认是搜索页才钉定 TabId（且仅在未指定初始 TabId 时发现模式生效），避免用户切前台标签后钉错页面
                if (initialTabId is null && IsSearchPage(obs) && obs.TabId is { } tid) pinned = tid;
                if (IsSearchPage(obs) && obs.Elements.Any(e => e.Key == "xhs.pub_search_layout" && e.Safe))
                {
                    if (onlyLayout || ActiveTypeLabel(obs) == label) return obs;
                }
            }
            catch (ExecutorException) when (!ct.IsCancellationRequested)
            {
                // 整页导航/切换筛选期间 Native Host 短暂重连属正常情况，按预算继续轮询
            }
        }
        throw new SearchAbortException("search_page_not_ready", "小红书搜索页未在预期时间内就绪，请检查页面加载与筛选状态。", retryable: true);
    }

    private async Task<Observation> ObserveGuardedAsync(ulong? tabId, CancellationToken ct)
    {
        return await WithGateAsync(async () =>
        {
            var obs = await executor.ObserveAsync(new ObservationQuery { TabId = tabId, Selectors = SearchSelectors, StorageKeys = [] }, ct).ConfigureAwait(false);
            return obs.TabId is null && tabId.HasValue ? obs with { TabId = tabId } : obs;
        }, ct).ConfigureAwait(false);
    }

    private async Task RunBrowserActionGuardedAsync(BrowserAction action, Observation obs, CancellationToken ct)
    {
        await WithGateAsync(async () =>
        {
            await executor.ExecuteAsync(action, obs, ct).ConfigureAwait(false);
            await executor.AfterActionAsync(ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    private async Task<T> WithGateAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        if (!await _browserGate.WaitAsync(0, ct).ConfigureAwait(false))
            throw new SearchAbortException("browser_busy", "浏览器正被发布或其他任务占用，请稍后再试。", retryable: true);
        try { return await work().ConfigureAwait(false); }
        finally { _browserGate.Release(); }
    }

    private static bool IsSearchPage(Observation obs) =>
        Uri.TryCreate(obs.Url, UriKind.Absolute, out var u) && u.AbsolutePath.Contains("search_result", StringComparison.OrdinalIgnoreCase);

    private static bool HasHardBlock(Observation obs, PlatformSensingProfile? profile) =>
        profile is not null && PageStateEvaluator.Evaluate(profile, obs.Url, obs, null).Blockers.Any(b => b.Code is "login_required" or "captcha_or_challenge" or "risk_redirect");

    private static void EnsureNoHardBlock(Observation obs, PlatformSensingProfile? profile)
    {
        if (profile is null) return;
        var hard = PageStateEvaluator.Evaluate(profile, obs.Url, obs, null).Blockers.FirstOrDefault(b => b.Code is "login_required" or "captcha_or_challenge" or "risk_redirect");
        if (hard is not null) throw new SearchAbortException(hard.Code, hard.Message, retryable: hard.Code == "risk_redirect");
    }

    private static string[] SortOptionLabels(string sort) => sort switch
    {
        "latest" => ["最新", "最新发布"],
        "hottest" => ["最热", "最多点赞"],
        _ => ["综合", "综合排序"],
    };

    private static bool IsSortSatisfied(Observation obs, string sort)
    {
        var active = ActiveSortLabel(obs);
        if (string.IsNullOrEmpty(active)) return sort == "general";
        return SortOptionLabels(sort).Any(l => active == l || active.StartsWith(l, StringComparison.Ordinal));
    }

    private static string ActiveSortLabel(Observation obs)
    {
        var node = obs.Elements.FirstOrDefault(e => e.Key == "xhs.pub_search_sort_active" && e.Safe && e.Visible);
        if (node is not null) return LabelOf(node);
        var firstTab = obs.Elements.FirstOrDefault(e => e.Key == "xhs.pub_search_sort_tab" && e.Safe && e.Visible);
        return firstTab is null ? "" : LabelOf(firstTab);
    }

    private async Task<Observation> ApplySortAsync(ulong? tabId, string typeLabel, string sort, CancellationToken ct)
    {
        var profile = registry.TryGetSensingProfile("xiaohongshu");
        var targetLabel = SortOptionLabels(sort)[0];
        var current = await ObserveGuardedAsync(tabId, ct).ConfigureAwait(false);
        EnsureNoHardBlock(current, profile);
        tabId = current.TabId ?? tabId;
        if (IsSortSatisfied(current, sort)) return current;

        var filterIdx = -1;
        for (var i = 0; i < current.Elements.Count; i++)
        {
            var e = current.Elements[i];
            if (e.Key == "xhs.pub_search_filter" && e.Safe && e.Visible && e.Enabled) { filterIdx = i; break; }
        }
        if (filterIdx < 0)
            throw new SearchAbortException("sort_filter_not_found", "当前搜索页未找到可见的「筛选」入口，无法切换排序。", retryable: true);

        await RunBrowserActionGuardedAsync(
            new BrowserAction { Kind = ActionType.Click, Target = $"xhs.pub_search_filter#{filterIdx}" },
            current with { TabId = tabId }, ct).ConfigureAwait(false);
        await _delay(TimeSpan.FromSeconds(0.7), ct).ConfigureAwait(false);

        var optionLabels = SortOptionLabels(sort);
        var found = false;
        ElementSnapshot? chosen = null;
        var chosenIdx = -1;
        for (var attempt = 0; attempt < 4 && !found; attempt++)
        {
            if (attempt > 0) await _delay(TimeSpan.FromSeconds(0.6), ct).ConfigureAwait(false);
            try
            {
                current = await ObserveGuardedAsync(tabId, ct).ConfigureAwait(false);
                EnsureNoHardBlock(current, profile);
                tabId = current.TabId ?? tabId;
            }
            catch (ExecutorException) when (!ct.IsCancellationRequested)
            {
                continue;
            }

            foreach (var label in optionLabels)
            {
                var candidates = new List<(int Idx, double Area)>();
                for (var i = 0; i < current.Elements.Count; i++)
                {
                    var e = current.Elements[i];
                    if (e.Key != "xhs.pub_search_sort_option" || !e.Safe || !e.Visible || !e.Enabled) continue;
                    var text = LabelOf(e);
                    if (text != label) continue;
                    candidates.Add((i, e.Bounds.Width * e.Bounds.Height));
                }
                if (candidates.Count == 0) continue;
                var best = candidates.OrderBy(c => c.Area).First();
                chosenIdx = best.Idx;
                chosen = current.Elements[chosenIdx];
                found = true;
                break;
            }
        }

        if (!found || chosen is null)
        {
            await TryEscapeAsync(tabId, ct).ConfigureAwait(false);
            throw new SearchAbortException("sort_option_not_found", $"打开筛选后未找到「{targetLabel}」排序选项。", retryable: true);
        }

        await RunBrowserActionGuardedAsync(
            new BrowserAction { Kind = ActionType.Click, Target = $"{chosen.Key}#{chosenIdx}" },
            current with { TabId = tabId }, ct).ConfigureAwait(false);

        for (var attempt = 0; attempt < 8; attempt++)
        {
            await _delay(TimeSpan.FromSeconds(0.9), ct).ConfigureAwait(false);
            try
            {
                current = await ObserveGuardedAsync(tabId, ct).ConfigureAwait(false);
            }
            catch (ExecutorException) when (!ct.IsCancellationRequested)
            {
                continue;
            }
            EnsureNoHardBlock(current, profile);
            tabId = current.TabId ?? tabId;
            var typeOk = ActiveTypeLabel(current) is "" || ActiveTypeLabel(current) == typeLabel;
            if (IsSortSatisfied(current, sort) && typeOk)
            {
                if (current.Elements.Any(e => e.Key == "xhs.pub_search_sort_option" && e.Visible))
                    await TryEscapeAsync(tabId, ct).ConfigureAwait(false);
                return current;
            }
        }

        throw new SearchAbortException("sort_not_applied", $"已点击「{targetLabel}」排序但未确认生效，当前排序标签为「{ActiveSortLabel(current)}」。", retryable: true);
    }

    private async Task TryEscapeAsync(ulong? tabId, CancellationToken ct)
    {
        try
        {
            await RunBrowserActionGuardedAsync(
                new BrowserAction { Kind = ActionType.KeyPress, Key = "Escape" },
                new Observation { TabId = tabId }, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
    }

    private static string ActiveTypeLabel(Observation obs)
    {
        var node = obs.Elements.FirstOrDefault(e => e.Key == "xhs.pub_search_type_active" && e.Safe);
        return node is null ? "" : LabelOf(node);
    }

    private static string LabelOf(ElementSnapshot node) =>
        (!string.IsNullOrEmpty(node.Value) ? node.Value : node.Text ?? "").Trim();

    private static string? FindScrollAnchorTarget(Observation obs)
    {
        for (var i = 0; i < obs.Elements.Count; i++)
        {
            var e = obs.Elements[i];
            if (e.Key == "xhs.pub_feed_card" && e.Visible && e.Safe) return $"{e.Key}#{i}";
        }
        for (var i = 0; i < obs.Elements.Count; i++)
        {
            if (obs.Elements[i].Key == "xhs.pub_search_layout" && obs.Elements[i].Safe) return $"xhs.pub_search_layout#{i}";
        }
        return null;
    }

    private static bool SameKeyword(string url, string keyword)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            if (pair[..eq] != "keyword") continue;
            var val = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            return string.Equals(val, keyword, StringComparison.Ordinal);
        }
        return false;
    }

    private static string StripQuery(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Path) : url;

    private IReadOnlyList<SelectorQuery> BuildSearchSelectors() => SearchSelectorKeys
        .Select(key => registry.GetSelectors("xiaohongshu").FirstOrDefault(s => s.Key == key))
        .Where(s => s is not null).Cast<SelectorQuery>().ToArray();

    private static readonly string[] SearchSelectorKeys =
    [
        "xhs.pub_search_layout", "xhs.pub_search_type_tab", "xhs.pub_search_type_active",
        "xhs.pub_search_filter", "xhs.pub_search_sort_tab", "xhs.pub_search_sort_active", "xhs.pub_search_sort_option",
        "xhs.pub_feed_card", "xhs.pub_card_cover", "xhs.pub_card_title", "xhs.pub_card_author", "xhs.pub_card_like",
        "xhs.pub_note_container", "xhs.pub_profile_self_link", "xhs.pub_login_modal", "xhs.guard_captcha",
    ];

    private PublicSearchResult Fail(string code, string message, bool retryable, PublicSearchRequest req) => new()
    {
        Ok = false,
        Keyword = req.Keyword,
        Type = req.Type,
        Sort = req.Sort,
        TabId = req.TabId,
        Error = new SensingErrorInfo { Code = code, Message = message, Retryable = retryable },
    };

    private static string TruncateMessage(string? m) => string.IsNullOrWhiteSpace(m) ? "浏览器观察失败" : m.Length <= 200 ? m : m[..200];

    private sealed class SearchAbortException(string code, string message, bool retryable) : Exception(message)
    {
        public string Code { get; } = code;
        public bool Retryable { get; } = retryable;
    }
}
