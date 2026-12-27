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
        PublicModalOpenResult first;
        try
        {
            if (request.TabId is { } givenTab)
            {
                first = await navigator.OpenDetailByNoteIdAsync(givenTab, noteId, ct).ConfigureAwait(false);
            }
            else
            {
                var initial = await navigator.ObserveListAsync(null, ct).ConfigureAwait(false);
                if (initial.TabId is not { } resolvedTab)
                    return Fail(noteId, null, "observe_failed", "无法确定当前可观察标签页的 tab_id，请显式传入 tab_id。", true);
                first = await navigator.OpenDetailByNoteIdAsync(resolvedTab, noteId, ct).ConfigureAwait(false);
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

        if (first.Ok && first.Detail is not null)
            return new PublicNoteOpenResult { Ok = true, NoteId = noteId, TabId = first.TabId, Detail = first.Detail };

        if (first.Code != "note_card_not_found" || FatalCodes.Contains(first.Code))
            return FromModalFail(noteId, first);

        // 当前列表找不到卡片：若近期搜索见过该 noteId，用受控搜索重新定位列表后再尝试一次卡片点击。
        if (_searchMemory.TryGetContext(noteId, out var keyword, out var rememberedTabId))
        {
            var searchTab = request.TabId ?? rememberedTabId ?? (first.TabId != 0 ? first.TabId : null);
            var search = await new PublicNoteSearchService(registry, executor, browserGate, delayAsync, _searchMemory)
                .SearchAsync(new PublicSearchRequest
                {
                    Keyword = keyword,
                    Type = "all",
                    Sort = "general",
                    TabId = searchTab,
                    Limit = 50,
                    MaxScrolls = 3,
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
            $"当前列表页未找到笔记 {noteId} 的可见卡片，且近期没有包含该笔记的搜索记录。请先调用 search_public_notes 用相关关键词检索到该笔记，或先在 Chrome 中打开包含该卡片的列表页。", false);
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
