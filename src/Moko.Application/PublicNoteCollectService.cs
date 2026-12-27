using Moko.Publishing;

namespace Moko.Application;

public sealed record PublicCollectRequest
{
    public ulong? TabId { get; init; }
    public string? Keyword { get; init; }
    public string Type { get; init; } = "all";
    public string Sort { get; init; } = "general";
    public IReadOnlyList<string>? NoteIds { get; init; }
    public int MaxNotes { get; init; } = 5;
    public bool IncludeComments { get; init; }
    public int MaxComments { get; init; } = 20;
}

public sealed record PublicCollectedItem
{
    public string NoteId { get; init; } = "";
    public PublicNoteDetail Detail { get; init; } = new();
    public IReadOnlyList<PublicNoteCommentItem>? Comments { get; init; }
}

public sealed record PublicCollectSkipItem
{
    public string NoteId { get; init; } = "";
    public string ReasonCode { get; init; } = "";
    public string Message { get; init; } = "";
}

public sealed record PublicCollectResult
{
    public bool Ok { get; init; }
    public bool Partial { get; init; }
    public ulong? TabId { get; init; }
    public int RequestedCount { get; init; }
    public IReadOnlyList<PublicCollectedItem> Collected { get; init; } = [];
    public IReadOnlyList<PublicCollectSkipItem> FailedOrSkipped { get; init; } = [];
    public bool ModalStuckOpen { get; init; }
    public SensingErrorInfo? Error { get; init; }
}

public sealed class PublicNoteCollectService(
    PlatformRegistry registry,
    IEffectExecutor executor,
    SemaphoreSlim? browserGate = null,
    Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
    Func<DateTimeOffset>? clock = null,
    PublicNoteSearchMemory? searchMemory = null)
{
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private static readonly HashSet<string> FatalCodes = new(StringComparer.Ordinal)
    {
        "login_required", "captcha_or_challenge", "risk_redirect", "browser_busy",
    };

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delayAsync ?? ((ts, ct) => Task.Delay(ts, ct));

    public async Task<PublicCollectResult> CollectAsync(PublicCollectRequest request, CancellationToken ct = default)
    {
        var maxNotes = Math.Clamp(request.MaxNotes, 1, 10);
        var maxComments = Math.Clamp(request.MaxComments, 1, 50);
        var explicitIds = (request.NoteIds ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (explicitIds.Any(s => s.Length != 24 || !s.All(Uri.IsHexDigit)))
        {
            return new PublicCollectResult { Ok = false, TabId = request.TabId, Error = new SensingErrorInfo { Code = "invalid_argument", Message = "note_ids 中的每个 ID 必须是 24 位十六进制笔记 ID。" } };
        }

        var navigator = new PublicNoteModalNavigator(registry, executor, browserGate, delayAsync);
        ulong tabId;
        List<string> targets;

        if (!string.IsNullOrWhiteSpace(request.Keyword))
        {
            var search = await new PublicNoteSearchService(registry, executor, browserGate, delayAsync, searchMemory).SearchAsync(
                new PublicSearchRequest { Keyword = request.Keyword, Type = request.Type, Sort = request.Sort, Limit = maxNotes, MaxScrolls = 2 }, ct).ConfigureAwait(false);
            if (!search.Ok || search.TabId is null)
                return new PublicCollectResult { Ok = false, Error = search.Error ?? new SensingErrorInfo { Code = "search_failed", Message = "搜索未返回可用标签页。" } };
            tabId = search.TabId.Value;
            targets = (explicitIds.Count > 0 ? explicitIds : search.Notes.Select(n => n.NoteId).ToList()).Take(maxNotes).ToList();
        }
        else
        {
            Observation initial;
            try
            {
                initial = await navigator.ObserveListAsync(request.TabId, ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return new PublicCollectResult { Ok = false, Error = new SensingErrorInfo { Code = "observe_failed", Message = "无法观察列表标签页，请指定可观察的小红书列表 tab_id。", Retryable = true } };
            }
            var block = HardBlock(registry, initial);
            if (block is not null)
                return new PublicCollectResult { Ok = false, TabId = initial.TabId ?? request.TabId, Error = block };
            var path = Uri.TryCreate(initial.Url, UriKind.Absolute, out var u) ? u.AbsolutePath : initial.Url;
            var isListUrl = path.Contains("/explore", StringComparison.OrdinalIgnoreCase) || path.Contains("search_result", StringComparison.OrdinalIgnoreCase);
            if (!isListUrl || !initial.Elements.Any(e => e.Key == "xhs.pub_feed_card"))
                return new PublicCollectResult { Ok = false, TabId = initial.TabId ?? request.TabId, Error = new SensingErrorInfo { Code = "not_on_list_page", Message = "指定标签页当前不是可读取的小红书列表页（需在 /explore 或 /search_result 列表页且能看到卡片）。" } };

            tabId = initial.TabId ?? request.TabId ?? 0;
            targets = (explicitIds.Count > 0 ? explicitIds : PublicNoteCardParser.ParseCards(initial).Select(c => c.NoteId).ToList()).Take(maxNotes).ToList();
        }

        if (tabId == 0 || targets.Count == 0)
            return new PublicCollectResult { Ok = false, TabId = tabId == 0 ? request.TabId : tabId, Error = new SensingErrorInfo { Code = "no_target_notes", Message = "没有可采集的目标笔记卡片。" } };

        var collected = new List<PublicCollectedItem>();
        var skipped = new List<PublicCollectSkipItem>();
        var budget = TimeSpan.FromSeconds(targets.Count * 25);
        var startedAt = _clock();
        var consecutiveExecErrors = 0;
        var consecutiveOpenFailures = 0;

        for (var i = 0; i < targets.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (_clock() - startedAt > budget)
            {
                foreach (var remaining in targets.Skip(i))
                    skipped.Add(new PublicCollectSkipItem { NoteId = remaining, ReasonCode = "budget_exceeded", Message = "已达批量采集总时间预算，停止剩余篇目。" });
                return new PublicCollectResult
                {
                    Ok = collected.Count > 0,
                    Partial = collected.Count > 0 && collected.Count < targets.Count,
                    TabId = tabId,
                    RequestedCount = targets.Count,
                    Collected = collected,
                    FailedOrSkipped = skipped,
                    Error = new SensingErrorInfo { Code = "budget_exceeded", Message = "已达组合采集总时间预算，已返回已完成部分。", Retryable = true },
                };
            }

            try
            {
                var targetId = targets[i];
                var open = await navigator.OpenDetailByNoteIdAsync(tabId, targetId, ct).ConfigureAwait(false);
                if (!open.Ok || open.Detail is null)
                {
                    consecutiveOpenFailures++;
                    skipped.Add(new PublicCollectSkipItem { NoteId = targetId, ReasonCode = open.Code, Message = open.Message });
                    if (consecutiveOpenFailures >= 3)
                    {
                        return new PublicCollectResult
                        {
                            Ok = collected.Count > 0,
                            Partial = collected.Count > 0,
                            TabId = open.TabId != 0 ? open.TabId : tabId,
                            RequestedCount = targets.Count,
                            Collected = collected,
                            FailedOrSkipped = skipped,
                            Error = new SensingErrorInfo { Code = "repeated_open_failed", Message = $"连续 3 篇笔记均未能打开详情（最近原因：{open.Message}），已停止继续向下滚动尝试剩余目标；请先确认列表标签页与目标卡片位置后重试。", Retryable = false },
                        };
                    }
                    if (FatalCodes.Contains(open.Code))
                    {
                        return new PublicCollectResult
                        {
                            Ok = false,
                            Partial = collected.Count > 0,
                            TabId = open.TabId != 0 ? open.TabId : tabId,
                            RequestedCount = targets.Count,
                            Collected = collected,
                            FailedOrSkipped = skipped,
                            Error = new SensingErrorInfo { Code = open.Code, Message = open.Message, Retryable = open.Code == "browser_busy" },
                        };
                    }
                    continue;
                }

                var detail = open.Detail;
                if (detail.Body.Length > 2000)
                    detail = detail with { Body = detail.Body[..2000], BodyTruncated = true };

                IReadOnlyList<PublicNoteCommentItem>? comments = null;
                if (request.IncludeComments && open.Observation is not null)
                {
                    var parsed = PublicNoteCommentParser.Parse(open.Observation, maxComments);
                    comments = parsed.Threads;
                }

                consecutiveOpenFailures = 0;
                collected.Add(new PublicCollectedItem { NoteId = targetId, Detail = detail, Comments = comments });

                var closed = await navigator.CloseModalAsync(tabId, ct).ConfigureAwait(false);
                if (!closed)
                {
                    return new PublicCollectResult
                    {
                        Ok = false,
                        Partial = collected.Count < targets.Count && collected.Count > 0,
                        TabId = tabId,
                        RequestedCount = targets.Count,
                        Collected = collected,
                        FailedOrSkipped = skipped,
                        ModalStuckOpen = true,
                        Error = new SensingErrorInfo { Code = "modal_close_failed", Message = "详情弹层无法关闭，已停止剩余采集以防误点背景卡片。" },
                    };
                }

                if (i < targets.Count - 1) await _delay(TimeSpan.FromSeconds(2.0), ct).ConfigureAwait(false);
            }
            catch (ExecutorException ex) when (!ct.IsCancellationRequested)
            {
                skipped.Add(new PublicCollectSkipItem { NoteId = targets[i], ReasonCode = "observe_failed", Message = ex.Message });
                consecutiveExecErrors++;
                if (consecutiveExecErrors >= 3)
                {
                    return new PublicCollectResult
                    {
                        Ok = collected.Count > 0,
                        Partial = collected.Count > 0 && collected.Count < targets.Count,
                        TabId = tabId,
                        RequestedCount = targets.Count,
                        Collected = collected,
                        FailedOrSkipped = skipped,
                        Error = new SensingErrorInfo { Code = "observe_failed", Message = "连续多次浏览器观察/执行失败，已保留已采集结果并中止。", Retryable = true },
                    };
                }
            }
            consecutiveExecErrors = 0;
        }

        return new PublicCollectResult
        {
            Ok = collected.Count > 0 || skipped.Count == 0,
            Partial = skipped.Count > 0 && collected.Count > 0,
            TabId = tabId,
            RequestedCount = targets.Count,
            Collected = collected,
            FailedOrSkipped = skipped,
        };
    }

    private static SensingErrorInfo? HardBlock(PlatformRegistry registry, Observation obs)
    {
        var profile = registry.TryGetSensingProfile("xiaohongshu");
        if (profile is null) return null;
        var hard = PageStateEvaluator.Evaluate(profile, obs.Url, obs, null).Blockers.FirstOrDefault(b => b.Code is "login_required" or "captcha_or_challenge" or "risk_redirect");
        return hard is null ? null : new SensingErrorInfo { Code = hard.Code, Message = hard.Message, Retryable = hard.Code == "risk_redirect" };
    }
}
