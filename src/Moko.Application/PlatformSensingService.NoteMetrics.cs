using System.Text.Json.Nodes;
using Moko.Publishing;

namespace Moko.Application;

public sealed partial class PlatformSensingService
{
    public async Task<NoteMetricsReadResult> ReadNoteMetricsAsync(NoteMetricsRequest request, CancellationToken cancellationToken = default)
    {
        return await RunWithBrowserReadGateAsync(async () =>
        {
            var profile = _registry.TryGetSensingProfile(request.Platform);
            var selectors = _registry.GetSelectors(request.Platform).Where(s => s.Key is "xhs.analytics_row" or "xhs.guard").ToArray();
            if (profile is null || selectors.Length == 0)
            {
                return new NoteMetricsReadResult
                {
                    Ok = false,
                    PlatformId = request.Platform,
                    Error = new SensingErrorInfo { Code = "unsupported_platform", Message = "该平台未声明数据中心笔记指标选择器。" },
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
                    return new NoteMetricsReadResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "login_required", Message = "数据中心需要登录后才能读取。" } };
                }
                var state = PageStateEvaluator.Evaluate(profile, obs.Url, obs, null);
                var hardBlock = state.Blockers.FirstOrDefault(b => b.Code is "login_required" or "captcha_or_challenge");
                if (hardBlock is not null)
                {
                    return new NoteMetricsReadResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = hardBlock.Code, Message = hardBlock.Message } };
                }

                string? accountId = null;
                if (obs.Storage.TryGetValue("USER_INFO_FOR_BIZ", out var raw) && !string.IsNullOrWhiteSpace(raw))
                {
                    try { accountId = JsonNode.Parse(raw)?["userId"]?.GetValue<string>(); } catch { }
                }
                var items = NoteMetricsParser.ParseElements(obs).Select(m => new NoteMetricItem
                {
                    NoteId = m.NoteId,
                    Impressions = m.Impressions,
                    Views = m.Views,
                    Likes = m.Likes,
                    Collects = m.Collects,
                    Comments = m.Comments,
                    Shares = m.Shares,
                    Follows = m.Follows,
                    CompletionRate = m.CompletionRate,
                    Title = m.Title,
                }).ToArray();
                return new NoteMetricsReadResult { Ok = true, PlatformId = request.Platform, TabId = obs.TabId ?? request.TabId, AccountId = accountId, Items = items };
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new NoteMetricsReadResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "observation_timeout", Message = "只读读取数据中心超时。", Retryable = true } };
            }
            catch (Exception error) when (error is TimeoutException or ExecutorException or InvalidOperationException)
            {
                return new NoteMetricsReadResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "observe_failed", Message = Truncate(error.Message, 200) ?? "只读观察失败", Retryable = true } };
            }
        }, () => new NoteMetricsReadResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "browser_busy", Message = "浏览器正忙（发布或其他浏览器操作进行中），请稍后重试。", Retryable = true } }).ConfigureAwait(false);
    }
}
