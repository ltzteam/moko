using Moko.Publishing;

namespace Moko.Application;

public sealed record PublicNoteOpenRequest
{
    public string NoteId { get; init; } = "";
    public ulong? TabId { get; init; }
}

public sealed record PublicNoteOpenResult
{
    public bool Ok { get; init; }
    public string NoteId { get; init; } = "";
    public ulong? TabId { get; init; }
    public PublicNoteDetail? Detail { get; init; }
    public SensingErrorInfo? Error { get; init; }
}

/// <summary>
/// 按 noteId 安全打开公域笔记详情：只走列表卡片可信点击与受控关键词搜索定位，绝不裸导航无 xsec_token 的详情 URL。
/// 打开后弹层保持打开，供用户查看以及后续 read_public_note / read_public_note_comments 只读读取。
/// </summary>
public sealed class PublicNoteOpenService(
    PlatformRegistry registry,
    IEffectExecutor executor,
    SemaphoreSlim? browserGate = null,
    Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
    PublicNoteSearchMemory? searchMemory = null)
{
    private readonly PublicNoteSearchMemory _searchMemory = searchMemory ?? PublicNoteSearchMemory.Shared;
    private static readonly HashSet<string> FatalCodes = new(StringComparer.Ordinal)
    {
        "login_required", "captcha_or_challenge", "risk_redirect", "browser_busy",
    };

    public async Task<PublicNoteOpenResult> OpenAsync(PublicNoteOpenRequest request, CancellationToken ct = default)
    {
        var noteId = (request.NoteId ?? "").Trim().ToLowerInvariant();
        if (noteId.Length != 24 || !noteId.All(Uri.IsHexDigit))
        {
            return Fail(noteId, request.TabId, "invalid_argument", "note_id 必须是 24 位十六进制笔记 ID。", false);
        }

        var navigator = new PublicNoteModalNavigator(registry, executor, browserGate, delayAsync);
        var attempts = new List<PublicModalOpenResult>();
        try
        {
            if (request.TabId is { } explicitTab)
            {
                var r = await navigator.OpenDetailByNoteIdAsync(explicitTab, noteId, ct).ConfigureAwait(false);
                if (r.Ok || FatalCodes.Contains(r.Code)) return r.Ok ? new PublicNoteOpenResult { Ok = true, NoteId = noteId, TabId = r.TabId, Detail = r.Detail } : FromModalFail(noteId, r);
                attempts.Add(r);
            }
            else
            {
                // 未显式指定 tab_id 时：优先尝试该笔记近期搜索所在的标签页，再尝试当前活动标签页，避免错读无关标签
                var rememberedTab = _searchMemory.TryGetContext(noteId, out _, out var rt) ? rt : null;
                if (rememberedTab is { } rTab)
                {
                    var r1 = await navigator.OpenDetailByNoteIdAsync(rTab, noteId, ct).ConfigureAwait(false);
                    if (r1.Ok || FatalCodes.Contains(r1.Code)) return r1.Ok ? new PublicNoteOpenResult { Ok = true, NoteId = noteId, TabId = r1.TabId, Detail = r1.Detail } : FromModalFail(noteId, r1);
                    attempts.Add(r1);
                }
                var initial = await navigator.ObserveListAsync(null, ct).ConfigureAwait(false);
                if (initial.TabId is { } activeTab && attempts.All(a => a.TabId != activeTab))
                {
                    var r2 = await navigator.OpenDetailByNoteIdAsync(activeTab, noteId, ct).ConfigureAwait(false);
                    if (r2.Ok || FatalCodes.Contains(r2.Code)) return r2.Ok ? new PublicNoteOpenResult { Ok = true, NoteId = noteId, TabId = r2.TabId, Detail = r2.Detail } : FromModalFail(noteId, r2);
                    attempts.Add(r2);
                }
            }
        }
        catch (PublicNoteModalNavigator.ModalStepException ex)
        {
            return Fail(noteId, request.TabId, ex.Code, ex.Message, ex.Retryable);
        }
        catch (ExecutorException ex)
        {
            return Fail(noteId, request.TabId, "observe_failed", Truncate(ex.Message), true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Fail(noteId, request.TabId, "observation_timeout", "打开公域详情超时。", true);
        }

        if (attempts.Count == 0) return Fail(noteId, request.TabId, "observe_failed", "未找到可操作的公域列表标签页，请显式传入 tab_id。", true);
        var first = attempts[^1];
        if (first.Code != "note_card_not_found" || FatalCodes.Contains(first.Code))
            return FromModalFail(noteId, first);

        if (first.Ok && first.Detail is not null)
            return new PublicNoteOpenResult { Ok = true, NoteId = noteId, TabId = first.TabId, Detail = first.Detail };

        if (first.Code != "note_card_not_found" || FatalCodes.Contains(first.Code))
            return FromModalFail(noteId, first);

        // 当前列表找不到卡片：若近期搜索见过该 noteId，用受控搜索重新定位列表后再尝试一次卡片点击。
        if (_searchMemory.TryGetContext(noteId, out var keyword, out var memTabId))
        {
            var searchTab = request.TabId ?? memTabId ?? (attempts.Count > 0 && attempts[0].TabId != 0 ? attempts[0].TabId : (first.TabId != 0 ? first.TabId : (ulong?)null));
            var search = await new PublicNoteSearchService(registry, executor, browserGate, delayAsync, _searchMemory)
                .SearchAsync(new PublicSearchRequest
                {
                    Keyword = keyword,
                    Type = "all",
                    Sort = "general",
                    TabId = searchTab,
                    Limit = 30,
                    MaxScrolls = 1,
                }, ct).ConfigureAwait(false);

            if (search.Ok && search.TabId is { } resolvedSearchTab)
            {
                PublicModalOpenResult retry;
                try
                {
                    retry = await navigator.OpenDetailByNoteIdAsync(resolvedSearchTab, noteId, ct).ConfigureAwait(false);
                }
                catch (PublicNoteModalNavigator.ModalStepException ex)
                {
                    return Fail(noteId, searchTab, ex.Code, ex.Message, ex.Retryable);
                }
                catch (ExecutorException ex)
                {
                    return Fail(noteId, searchTab, "observe_failed", Truncate(ex.Message), true);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return Fail(noteId, searchTab, "observation_timeout", "打开公域详情超时。", true);
                }

                if (retry.Ok && retry.Detail is not null)
                    return new PublicNoteOpenResult { Ok = true, NoteId = noteId, TabId = retry.TabId, Detail = retry.Detail };
                if (FatalCodes.Contains(retry.Code))
                    return FromModalFail(noteId, retry);
            }
            else if (!search.Ok && search.Error is not null && FatalCodes.Contains(search.Error.Code))
            {
                return Fail(noteId, searchTab, search.Error.Code, search.Error.Message, search.Error.Retryable);
            }

            return Fail(noteId, searchTab, "note_card_not_found",
                $"重新搜索关键词「{keyword}」后仍未在结果列表中找到笔记 {noteId}；可更换关键词调用 search_public_notes，或在 Chrome 中手动打开包含该笔记的列表后再试。", false);
        }

        return Fail(noteId, first.TabId != 0 ? first.TabId : request.TabId, "note_card_not_found",
            $"当前列表 DOM 中未找到笔记 {noteId} 的卡片，且近期没有包含该笔记的搜索记录。请先调用 search_public_notes 用相关关键词检索到该笔记，或先在 Chrome 中打开包含该卡片的列表页。", false);
    }

    private static string Truncate(string? m) => string.IsNullOrEmpty(m) ? "浏览器观察或点击执行失败" : m.Length <= 200 ? m : m[..200];

    private static PublicNoteOpenResult FromModalFail(string noteId, PublicModalOpenResult m) =>
        Fail(noteId, m.TabId != 0 ? m.TabId : null, string.IsNullOrWhiteSpace(m.Code) ? "open_failed" : m.Code, m.Message, m.Code == "browser_busy" || m.Code == "note_open_timeout" || m.Code == "modal_close_failed");

    private static PublicNoteOpenResult Fail(string noteId, ulong? tabId, string code, string message, bool retryable) => new()
    {
        Ok = false,
        NoteId = noteId,
        TabId = tabId,
        Error = new SensingErrorInfo { Code = code, Message = message, Retryable = retryable },
    };
}
