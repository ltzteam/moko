using Moko.Publishing;

namespace Moko.Application;

public sealed partial class PlatformSensingService
{
    public async Task<ManagedNotesResult> ReadManagedNotesAsync(ManagedNotesRequest request, CancellationToken cancellationToken = default)
    {
        return await RunWithBrowserReadGateAsync(async () =>
        {
            var profile = _registry.TryGetSensingProfile(request.Platform);
            var selectors = _registry.GetSelectors(request.Platform).Where(s => s.Key == "xhs.note_row").ToArray();
            if (profile is null || selectors.Length == 0)
            {
                return new ManagedNotesResult
                {
                    Ok = false,
                    PlatformId = request.Platform,
                    Error = new SensingErrorInfo { Code = "unsupported_platform", Message = "该平台未声明笔记管理列表选择器。" },
                };
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                var obs = await _transport.ObserveAsync(new ObservationQuery { TabId = request.TabId, Selectors = selectors, StorageKeys = [] }, timeoutCts.Token).ConfigureAwait(false);
                var state = PageStateEvaluator.Evaluate(profile, obs.Url, obs, null);
                var filter = string.IsNullOrWhiteSpace(request.StatusFilter) ? "all" : request.StatusFilter.Trim();
                var rows = NoteManagementParser.ParseRows(obs)
                    .Where(r => filter == "all" || r.StatusCode == filter)
                    .Take(100)
                    .Select(r => new ManagedNoteItem
                    {
                        NoteId = r.NoteId,
                        Url = r.Url,
                        Title = Truncate(r.Title, 120) ?? "",
                        StatusCode = r.StatusCode,
                        StatusLabel = r.StatusLabel,
                        RejectReason = Truncate(r.RejectReason, 200),
                        ScheduleTime = r.ScheduleTime,
                    }).ToArray();
                return new ManagedNotesResult { Ok = true, PlatformId = request.Platform, TabId = obs.TabId ?? request.TabId, PageStateId = state.Id, Items = rows };
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new ManagedNotesResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "observation_timeout", Message = "只读读取笔记管理列表超时。", Retryable = true } };
            }
            catch (Exception error) when (error is TimeoutException or ExecutorException or InvalidOperationException)
            {
                return new ManagedNotesResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "observe_failed", Message = Truncate(error.Message, 200) ?? "只读观察失败", Retryable = true } };
            }
        }, () => new ManagedNotesResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "browser_busy", Message = "浏览器正忙（发布或其他浏览器操作进行中），请稍后重试。", Retryable = true } }).ConfigureAwait(false);
    }
}
