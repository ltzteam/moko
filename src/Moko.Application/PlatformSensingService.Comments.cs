using System.Text.Json.Nodes;
using Moko.Domain;
using Moko.Publishing;

namespace Moko.Application;

public sealed partial class PlatformSensingService
{
    public async Task<NoteCommentsResult> ReadNoteCommentsAsync(NoteCommentsRequest request, CancellationToken cancellationToken = default)
    {
        return await RunWithBrowserReadGateAsync(async () =>
        {
            var profile = _registry.TryGetSensingProfile(request.Platform);
            var selectors = _registry.GetSelectors(request.Platform).Where(s => s.Key is "xhs.comment_row" or "xhs.guard" or "xhs.pub_note_container").ToArray();
            if (profile is null || selectors.Length == 0)
            {
                return new NoteCommentsResult
                {
                    Ok = false,
                    PlatformId = request.Platform,
                    Error = new SensingErrorInfo { Code = "unsupported_platform", Message = "该平台未声明评论列表选择器。" },
                };
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                var query = new ObservationQuery { TabId = request.TabId, Selectors = selectors, StorageKeys = ["USER_INFO_FOR_BIZ"] };
                var obs = await _transport.ObserveAsync(query, timeoutCts.Token).ConfigureAwait(false);
                if (obs.Url.Contains("login", StringComparison.OrdinalIgnoreCase))
                {
                    return new NoteCommentsResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "login_required", Message = "当前页面需要登录后才能读取评论。" } };
                }
                var state = PageStateEvaluator.Evaluate(profile, obs.Url, obs, null);
                // 公域详情评论区 DOM 也含 .comment-item，严禁把公域页面当创作中心评论管理页读取或写入后台快照
                if (state.Id is "explore_note_detail" or "explore_home" or "explore_search" ||
                    obs.Elements.Any(e => e.Key == "xhs.pub_note_container" && e.Safe))
                {
                    return new NoteCommentsResult
                    {
                        Ok = false,
                        PlatformId = request.Platform,
                        TabId = obs.TabId ?? request.TabId,
                        Error = new SensingErrorInfo { Code = "wrong_page_context", Message = "当前是公域笔记页面，不是创作者中心评论管理页；公域评论请使用 read_public_note_comments。" },
                    };
                }
                var hardBlock = state.Blockers.FirstOrDefault(b => b.Code is "login_required" or "captcha_or_challenge");
                if (hardBlock is not null)
                {
                    return new NoteCommentsResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = hardBlock.Code, Message = hardBlock.Message } };
                }

                string? accountId = null;
                if (obs.Storage.TryGetValue("USER_INFO_FOR_BIZ", out var raw) && !string.IsNullOrWhiteSpace(raw))
                {
                    try { accountId = JsonNode.Parse(raw)?["userId"]?.GetValue<string>(); } catch { }
                }
                return new NoteCommentsResult
                {
                    Ok = true,
                    PlatformId = request.Platform,
                    TabId = obs.TabId ?? request.TabId,
                    AccountId = accountId,
                    Items = NoteCommentParser.Parse(obs).Take(200).ToArray(),
                };
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new NoteCommentsResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "observation_timeout", Message = "只读读取评论超时。", Retryable = true } };
            }
            catch (Exception error) when (error is TimeoutException or ExecutorException or InvalidOperationException)
            {
                return new NoteCommentsResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "observe_failed", Message = Truncate(error.Message, 200) ?? "只读观察失败", Retryable = true } };
            }
        }, () => new NoteCommentsResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "browser_busy", Message = "浏览器正忙（发布或其他浏览器操作进行中），请稍后重试。", Retryable = true } }).ConfigureAwait(false);
    }
}
