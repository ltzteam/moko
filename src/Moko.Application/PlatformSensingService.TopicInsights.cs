using Moko.Publishing;

namespace Moko.Application;

public sealed partial class PlatformSensingService
{
    public async Task<TopicInsightsResult> ReadTopicInsightsAsync(TopicInsightsRequest request, CancellationToken cancellationToken = default)
    {
        return await RunWithBrowserReadGateAsync(async () =>
        {
            var profile = _registry.TryGetSensingProfile(request.Platform);
            var selectors = _registry.GetSelectors(request.Platform)
                .Where(s => s.Key is "xhs.topic_candidate" or "xhs.inspiration_item")
                .ToArray();
            if (profile is null || selectors.Length == 0)
            {
                return new TopicInsightsResult
                {
                    Ok = false,
                    PlatformId = request.Platform,
                    Error = new SensingErrorInfo { Code = "unsupported_platform", Message = "该平台未声明话题候选或灵感列表只读选择器。" },
                };
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                var query = new ObservationQuery { TabId = request.TabId, Selectors = selectors, StorageKeys = [] };
                var obs = await _transport.ObserveAsync(query, timeoutCts.Token).ConfigureAwait(false);
                var state = PageStateEvaluator.Evaluate(profile, obs.Url, obs, null);
                var entries = new List<TopicInsightItem>();
                foreach (var key in new[] { "xhs.topic_candidate", "xhs.inspiration_item" })
                {
                    foreach (var entry in TopicHeatParser.ParseElements(obs, key))
                        entries.Add(new TopicInsightItem { Name = entry.Name, HeatValue = entry.HeatValue, RawHeatText = entry.RawHeatText, IsNewTopic = entry.IsNewTopic });
                }
                return new TopicInsightsResult
                {
                    Ok = true,
                    PlatformId = request.Platform,
                    TabId = obs.TabId ?? request.TabId,
                    PageStateId = state.Id,
                    Items = entries,
                };
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new TopicInsightsResult
                {
                    Ok = false,
                    PlatformId = request.Platform,
                    Error = new SensingErrorInfo { Code = "observation_timeout", Message = "只读读取话题/灵感页面超时。", Retryable = true },
                };
            }
            catch (Exception error) when (error is TimeoutException or ExecutorException or InvalidOperationException)
            {
                return new TopicInsightsResult
                {
                    Ok = false,
                    PlatformId = request.Platform,
                    Error = new SensingErrorInfo { Code = "observe_failed", Message = PlatformSensingService.Truncate(error.Message, 200) ?? "只读观察失败", Retryable = true },
                };
            }
        }, () => new TopicInsightsResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "browser_busy", Message = "浏览器正忙（发布或其他浏览器操作进行中），请稍后重试。", Retryable = true } }).ConfigureAwait(false);
    }
}
