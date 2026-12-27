using Moko.Publishing;

namespace Moko.Application;

public sealed partial class PlatformSensingService
{
    private static readonly HashSet<string> PublicHardBlockCodes = new(StringComparer.Ordinal)
    {
        "login_required", "captcha_or_challenge", "risk_redirect",
    };

    public async Task<PublicNoteResult> ReadPublicNoteAsync(PublicNoteRequest request, CancellationToken cancellationToken = default)
    {
        return await RunWithBrowserReadGateAsync(async () =>
        {
            var selectors = _registry.GetSelectors(request.Platform)
                .Where(s => s.Key is "xhs.pub_note_container" or "xhs.pub_note_title" or "xhs.pub_note_desc" or "xhs.pub_note_tag"
                    or "xhs.pub_note_author" or "xhs.pub_note_date" or "xhs.pub_note_like_use" or "xhs.pub_note_like_count"
                    or "xhs.pub_note_collect_use" or "xhs.pub_note_collect_count" or "xhs.pub_note_chat" or "xhs.pub_video_player"
                    or "xhs.pub_profile_self_link" or "xhs.pub_login_modal" or "xhs.guard_captcha")
                .ToArray();
            if (selectors.Length == 0 || request.Platform != "xiaohongshu")
            {
                return new PublicNoteResult
                {
                    Ok = false,
                    PlatformId = request.Platform,
                    Error = new SensingErrorInfo { Code = "unsupported_platform", Message = "公域笔记详情只读当前仅支持小红书。" },
                };
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                var query = new ObservationQuery { TabId = request.TabId, Selectors = selectors, StorageKeys = [] };
                var obs = await _transport.ObserveAsync(query, timeoutCts.Token).ConfigureAwait(false);
                var profile = _registry.TryGetSensingProfile(request.Platform);
                var state = PageStateEvaluator.Evaluate(profile, obs.Url, obs, null);
                var hardBlock = state.Blockers.FirstOrDefault(b => PublicHardBlockCodes.Contains(b.Code));
                if (hardBlock is not null)
                {
                    return new PublicNoteResult
                    {
                        Ok = false,
                        PlatformId = request.Platform,
                        TabId = obs.TabId ?? request.TabId,
                        PageStateId = state.Id,
                        Error = new SensingErrorInfo { Code = hardBlock.Code, Message = hardBlock.Message },
                    };
                }

                var detail = PublicNoteParser.Parse(obs);
                if (detail is null)
                {
                    return new PublicNoteResult
                    {
                        Ok = false,
                        PlatformId = request.Platform,
                        TabId = obs.TabId ?? request.TabId,
                        PageStateId = state.Id,
                        Error = new SensingErrorInfo
                        {
                            Code = "note_detail_not_open",
                            Message = "当前标签页未检测到打开的公域笔记详情弹层。请先手动点开帖子，或在列表页使用受控采集工具打开后再读取。",
                        },
                    };
                }

                return new PublicNoteResult
                {
                    Ok = true,
                    PlatformId = request.Platform,
                    TabId = obs.TabId ?? request.TabId,
                    PageStateId = state.Id,
                    Detail = detail,
                };
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new PublicNoteResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "observation_timeout", Message = "只读读取公域笔记详情超时。", Retryable = true } };
            }
            catch (Exception error) when (error is TimeoutException or ExecutorException or InvalidOperationException)
            {
                return new PublicNoteResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "observe_failed", Message = Truncate(error.Message, 200) ?? "只读观察失败", Retryable = true } };
            }
        }, () => new PublicNoteResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "browser_busy", Message = "浏览器正忙（发布或其他浏览器操作进行中），请稍后重试。", Retryable = true } }).ConfigureAwait(false);
    }

    public async Task<PublicNoteCommentsResult> ReadPublicNoteCommentsAsync(PublicNoteCommentsRequest request, CancellationToken cancellationToken = default)
    {
        return await RunWithBrowserReadGateAsync(async () =>
        {
            var selectors = _registry.GetSelectors(request.Platform)
                .Where(s => s.Key is "xhs.pub_note_container" or "xhs.pub_comment_item" or "xhs.pub_comment_body" or "xhs.pub_comment_author"
                    or "xhs.pub_comment_date" or "xhs.pub_comment_like" or "xhs.pub_comment_expand" or "xhs.pub_profile_self_link"
                    or "xhs.pub_login_modal" or "xhs.guard_captcha")
                .ToArray();
            if (selectors.Length == 0 || request.Platform != "xiaohongshu")
            {
                return new PublicNoteCommentsResult
                {
                    Ok = false,
                    PlatformId = request.Platform,
                    Error = new SensingErrorInfo { Code = "unsupported_platform", Message = "公域评论只读当前仅支持小红书。" },
                };
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                var query = new ObservationQuery { TabId = request.TabId, Selectors = selectors, StorageKeys = [] };
                var obs = await _transport.ObserveAsync(query, timeoutCts.Token).ConfigureAwait(false);
                var profile = _registry.TryGetSensingProfile(request.Platform);
                var state = PageStateEvaluator.Evaluate(profile, obs.Url, obs, null);
                var hardBlock = state.Blockers.FirstOrDefault(b => PublicHardBlockCodes.Contains(b.Code));
                if (hardBlock is not null)
                {
                    return new PublicNoteCommentsResult
                    {
                        Ok = false,
                        PlatformId = request.Platform,
                        TabId = obs.TabId ?? request.TabId,
                        PageStateId = state.Id,
                        Error = new SensingErrorInfo { Code = hardBlock.Code, Message = hardBlock.Message },
                    };
                }

                if (!obs.Elements.Any(e => e.Key == "xhs.pub_note_container" && e.Safe))
                {
                    return new PublicNoteCommentsResult
                    {
                        Ok = false,
                        PlatformId = request.Platform,
                        TabId = obs.TabId ?? request.TabId,
                        PageStateId = state.Id,
                        Error = new SensingErrorInfo { Code = "note_detail_not_open", Message = "当前标签页未打开公域笔记详情弹层，请先点开帖子后再读取评论。" },
                    };
                }

                var parsed = PublicNoteCommentParser.Parse(obs, request.Limit);
                var total = parsed.Threads.Sum(t => 1 + t.Replies.Count);
                return new PublicNoteCommentsResult
                {
                    Ok = true,
                    PlatformId = request.Platform,
                    TabId = obs.TabId ?? request.TabId,
                    PageStateId = state.Id,
                    AccountId = PublicAccountIdentity.ExtractUserId(obs),
                    NoteId = PublicNoteParser.ExtractNoteId(obs.Url),
                    Comments = parsed.Threads,
                    LoadedCommentCount = parsed.LoadedCount,
                    TotalReturnedComments = total,
                    HasMoreExpandableReplies = parsed.HasMoreExpandable,
                    PartialParse = parsed.PartialParse,
                    UnattachedRepliesCount = parsed.UnattachedRepliesCount,
                };
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new PublicNoteCommentsResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "observation_timeout", Message = "只读读取公域评论超时。", Retryable = true } };
            }
            catch (Exception error) when (error is TimeoutException or ExecutorException or InvalidOperationException)
            {
                return new PublicNoteCommentsResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "observe_failed", Message = Truncate(error.Message, 200) ?? "只读观察失败", Retryable = true } };
            }
        }, () => new PublicNoteCommentsResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "browser_busy", Message = "浏览器正忙（发布或其他浏览器操作进行中），请稍后重试。", Retryable = true } }).ConfigureAwait(false);
    }
}
