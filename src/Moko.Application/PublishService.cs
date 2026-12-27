using Moko.Domain;
using Moko.Publishing;

namespace Moko.Application;

public interface IPublishTaskRunner
{
    Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken);
    Task<PublishTaskResult> SaveDraftToPlatformAsync(Guid draftId, long expectedRevision, CancellationToken cancellationToken) =>
        throw new NotSupportedException("当前发布执行器不支持保存到平台草稿箱");
    Task<PublishTaskResult> RestoreDraftFromPlatformAsync(Guid draftId, long expectedRevision, bool publishAfterRestore, CancellationToken cancellationToken) =>
        throw new NotSupportedException("当前发布执行器不支持从平台草稿箱恢复");
    Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken, IProgress<PublishTaskProgress>? progress)
        => ExecuteAsync(task, cancellationToken);
}

public sealed record PublishTaskProgress(
    string Step,
    string? AdapterStateJson,
    string? Message,
    bool CommitAttempted,
    IReadOnlyList<AuditEventRecord> Events);

internal sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}

public sealed class PublishService(IMokoStore store, IPublishTaskRunner runner, PlatformRegistry? platforms = null)
{
    private readonly object _runLock = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _active = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _batchCancellations = new();
    private readonly SemaphoreSlim _batchLoopGate = new(1, 1);
    private readonly SemaphoreSlim _browserOperationGate = new(1, 1);

    public event Action<PublishTask>? PublishCompleted;
    public event Action<PublishBatch>? BatchProgressChanged;
    public event Action<PublishTask>? TaskProgressed;

    public PublishBatchResult PrepareBatch(Guid creationId, IReadOnlyList<Guid> draftIds) => store.PrepareBatch(creationId, draftIds);

    public PublishConfirmation Prepare(Guid draftId, long expectedRevision)
    {
        var draft = store.GetDraft(draftId) ?? throw new InvalidOperationException("创作不存在");
        if (draft.Status != DraftStatus.Draft) throw new DraftLockedException();
        if (draft.Revision != expectedRevision) throw new RevisionConflictException(draft.Revision);
        return PrepareBatch(draft.CreationId, [draftId]).Confirmations.Single();
    }

    public PublishConfirmation Cancel(Guid confirmationId) => store.CancelPublish(confirmationId);

    public async Task<PublishTaskResult> SaveDraftToPlatformAsync(Guid draftId, long expectedRevision, CancellationToken cancellationToken)
    {
        var draft = store.GetDraft(draftId) ?? throw new InvalidOperationException("创作不存在");
        if (draft.Status != DraftStatus.Draft) throw new DraftLockedException();
        if (draft.Revision != expectedRevision) throw new RevisionConflictException(draft.Revision);
        if (draft.PlatformId != PlatformIds.Xiaohongshu) throw new InvalidOperationException("仅小红书支持保存到平台草稿箱");
        await _browserOperationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await runner.SaveDraftToPlatformAsync(draftId, expectedRevision, cancellationToken).ConfigureAwait(false);
        }
        finally { _browserOperationGate.Release(); }
    }

    public async Task<PublishTaskResult> RestoreDraftFromPlatformAsync(Guid draftId, long expectedRevision, bool publishAfterRestore, CancellationToken cancellationToken)
    {
        var draft = store.GetDraft(draftId) ?? throw new InvalidOperationException("创作不存在");
        if (draft.Status != DraftStatus.Draft) throw new DraftLockedException();
        if (draft.Revision != expectedRevision) throw new RevisionConflictException(draft.Revision);
        if (draft.PlatformId != PlatformIds.Xiaohongshu) throw new InvalidOperationException("仅小红书支持从平台草稿箱恢复");
        await _browserOperationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await runner.RestoreDraftFromPlatformAsync(draftId, expectedRevision, publishAfterRestore, cancellationToken).ConfigureAwait(false);
        }
        finally { _browserOperationGate.Release(); }
    }

    public async Task<CommentActionResult> ExecuteCommentReplyAsync(string token, IEffectExecutor executor, CancellationToken cancellationToken)
    {
        var manager = new NoteCommentManager(platforms?.GetSelectors("xiaohongshu") ?? [], store);
        await _browserOperationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await manager.ReplyToCommentAsync(token, executor, cancellationToken).ConfigureAwait(false); }
        finally { _browserOperationGate.Release(); }
    }

    public async Task<CancelScheduleResult> ExecuteCancelScheduledNoteAsync(CancelScheduleSnapshot snapshot, IEffectExecutor executor, CancellationToken cancellationToken)
    {
        var manager = new ScheduledNoteManager(platforms?.GetSelectors("xiaohongshu") ?? [], store);
        var ticket = manager.CreateCancelTicket(snapshot);
        await _browserOperationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await manager.CancelScheduledNoteAsync(ticket.Token, executor, cancellationToken).ConfigureAwait(false); }
        finally { _browserOperationGate.Release(); }
    }

    public Task<PublishTask> ConfirmAsync(Guid confirmationId)
    {
        var confirmation = store.GetPublishConfirmation(confirmationId) ?? throw new PublishConfirmationException("发布确认不存在");
        if (confirmation.BatchId is { } batchId)
        {
            return ConfirmSingleFromBatchAsync(batchId, confirmationId);
        }

        var task = store.ConfirmPublish(confirmationId, confirmation.DraftRevision, confirmation.Target.Fingerprint);
        var cancellation = new CancellationTokenSource();
        lock (_runLock) _active[task.Id] = cancellation;
        _ = ExecuteAndComplete(task, cancellation);
        return Task.FromResult(task);
    }

    private async Task<PublishTask> ConfirmSingleFromBatchAsync(Guid batchId, Guid confirmationId)
    {
        var tasks = await ConfirmBatchAsync(batchId, [confirmationId]).ConfigureAwait(false);
        return tasks.Single();
    }

    public Task<IReadOnlyList<PublishTask>> ConfirmBatchAsync(Guid batchId, IReadOnlyList<Guid> confirmationIds, IReadOnlyCollection<Guid>? humanVerifiedConfirmationIds = null)
    {
        foreach (var confirmationId in confirmationIds.Distinct())
        {
            var confirmation = store.GetPublishConfirmation(confirmationId) ?? throw new PublishConfirmationException("发布确认不存在");
            var latestTask = store.GetLatestPublishTaskForDraft(confirmation.DraftId);
            if (latestTask is { CommitAttempted: true } && (humanVerifiedConfirmationIds is null || !humanVerifiedConfirmationIds.Contains(confirmationId)))
            {
                var platformName = PlatformIds.ShortName(store.GetDraft(confirmation.DraftId)?.PlatformId ?? "");
                throw new PublishConfirmationException($"{platformName}上次发布任务已尝试最终提交，请先在平台核对发布结果并勾选人工确认后再重试。");
            }
        }

        var tasks = store.ConfirmBatchPublish(batchId, confirmationIds);
        var batchCts = new CancellationTokenSource();
        lock (_runLock) _batchCancellations[batchId] = batchCts;
        _ = RunBatchLoopAsync(batchId, tasks, batchCts);
        return Task.FromResult(tasks);
    }

    public void CancelActiveRuns()
    {
        List<CancellationTokenSource> activeSnapshot;
        List<Guid> batchIds;
        lock (_runLock)
        {
            activeSnapshot = _active.Values.ToList();
            batchIds = _batchCancellations.Keys.ToList();
        }
        foreach (var cancellation in activeSnapshot)
        {
            try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
        }
        foreach (var batchId in batchIds) CancelBatchAsync(batchId);
    }

    public Task CancelBatchAsync(Guid batchId)
    {
        CancellationTokenSource? batchCts;
        lock (_runLock) _batchCancellations.TryGetValue(batchId, out batchCts);
        try { batchCts?.Cancel(); } catch (ObjectDisposedException) { }
        foreach (var cancelledTask in CancelUnstartedRemaining(batchId)) PublishCompleted?.Invoke(cancelledTask);
        return Task.CompletedTask;
    }

    private List<PublishTask> CancelUnstartedRemaining(Guid batchId)
    {
        HashSet<Guid> activeIds;
        lock (_runLock) activeIds = _active.Keys.ToHashSet();
        var unstartedIds = store.ListPublishTasksByBatch(batchId)
            .Where(t => t.Status == PublishRunStatus.Queued && !activeIds.Contains(t.Id))
            .Select(t => t.Id).ToArray();
        return store.CancelUnstartedBatchTasks(batchId, unstartedIds).ToList();
    }

    private async Task RunBatchLoopAsync(Guid batchId, IReadOnlyList<PublishTask> tasks, CancellationTokenSource batchCts)
    {
        await _batchLoopGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var batch = store.GetPublishBatch(batchId) ?? throw new InvalidOperationException("发布批次不存在");
            if (batchCts.IsCancellationRequested)
            {
                foreach (var cancelled in CancelUnstartedRemaining(batchId)) PublishCompleted?.Invoke(cancelled);
                batch = batch with { Status = PublishBatchStatus.Cancelled, StartedAt = DateTimeOffset.UtcNow, FinishedAt = DateTimeOffset.UtcNow };
                store.SavePublishBatch(batch);
                BatchProgressChanged?.Invoke(batch);
                return;
            }
            batch = batch with { Status = PublishBatchStatus.Running, StartedAt = DateTimeOffset.UtcNow };
            store.SavePublishBatch(batch);
            BatchProgressChanged?.Invoke(batch);

            var succeeded = 0;
            var persistenceFailure = false;
            foreach (var task in tasks)
            {
                CancellationTokenSource? taskCts = null;
                lock (_runLock)
                {
                    if (batchCts.IsCancellationRequested) continue;
                    taskCts = CancellationTokenSource.CreateLinkedTokenSource(batchCts.Token);
                    _active[task.Id] = taskCts;
                }

                PublishTask completed;
                var keepGoing = true;
                try
                {
                    completed = await ExecuteAndComplete(task, taskCts).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    // ExecuteAndComplete 内部连归档异常处理也失败（如持续写库失败）：标记需人工并中止后续平台，绝不盲跑下一平台。
                    keepGoing = false;
                    persistenceFailure = true;
                    try
                    {
                        store.CompletePublish(new PublishCompletion(task.Id, PublishRunStatus.NeedsHuman,
                            store.GetPublishTask(task.Id)?.AdapterStateJson ?? "{}", $"发布结果归档异常，请人工核对平台是否已提交：{error.Message}", true, []));
                    }
                    catch { }
                    if (store.GetPublishTask(task.Id) is { } persisted) PublishCompleted?.Invoke(persisted);
                    completed = task with { Status = PublishRunStatus.NeedsHuman };
                }
                if (completed.Status == PublishRunStatus.Submitted) succeeded++;
                batch = batch with { SucceededCount = succeeded, TotalCount = tasks.Count };
                store.SavePublishBatch(batch);
                BatchProgressChanged?.Invoke(batch);
                if (!keepGoing) break;
            }

            // 任何非正常跑完的循环（取消或归档异常中断）都必须清理剩余 Queued 任务，绝不残留 publishing 锁
            foreach (var cancelled in CancelUnstartedRemaining(batchId)) PublishCompleted?.Invoke(cancelled);

            var finalStatus = persistenceFailure
                ? PublishBatchStatus.PartiallyCompleted
                : batchCts.IsCancellationRequested
                    ? (succeeded > 0 ? PublishBatchStatus.PartiallyCompleted : PublishBatchStatus.Cancelled)
                    : succeeded == tasks.Count ? PublishBatchStatus.Completed : PublishBatchStatus.PartiallyCompleted;
            batch = batch with { Status = finalStatus, FinishedAt = DateTimeOffset.UtcNow };
            store.SavePublishBatch(batch);
            BatchProgressChanged?.Invoke(batch);
        }
        finally
        {
            lock (_runLock)
            {
                _batchCancellations.Remove(batchId);
                batchCts.Dispose();
            }
            _batchLoopGate.Release();
        }
    }

    private void ReportTaskProgress(Guid taskId, PublishTaskProgress progress)
    {
        try
        {
            store.UpdateRunningPublishTask(taskId, progress.AdapterStateJson, progress.Message, progress.CommitAttempted, progress.Events);
            if (store.GetPublishTask(taskId) is { } updated) TaskProgressed?.Invoke(updated);
        }
        catch
        {
            // 进度上报是辅助观测，绝不影响真实发布执行。
        }
    }

    private async Task<PublishTask> ExecuteAndComplete(PublishTask task, CancellationTokenSource cancellation)
    {
        PublishTaskResult? result = null;
        var committed = false;
        var gateHeld = false;
        try
        {
            await _browserOperationGate.WaitAsync(cancellation.Token).ConfigureAwait(false);
            gateHeld = true;
            var progress = new InlineProgress<PublishTaskProgress>(p => ReportTaskProgress(task.Id, p));
            result = await runner.ExecuteAsync(task, cancellation.Token, progress).ConfigureAwait(false);
            committed = committed || IsCommitPersisted(task.Id) || result.Events.Any(item => item.Kind == "action_started" && item.Detail["committing"]?.GetValue<bool>() == true);
            var status = result.Status switch
            {
                PublishTaskStatus.Succeeded => PublishRunStatus.Submitted,
                PublishTaskStatus.NeedsHuman => PublishRunStatus.NeedsHuman,
                PublishTaskStatus.Cancelled => committed ? PublishRunStatus.NeedsHuman : PublishRunStatus.Cancelled,
                _ => committed ? PublishRunStatus.NeedsHuman : PublishRunStatus.Failed,
            };
            store.CompletePublish(new PublishCompletion(
                task.Id, status, MokoJson.Serialize(result.State), result.Message, committed,
                result.Events.Select(item => new AuditEventRecord(item.Sequence, item.Timestamp, item.Kind, item.Detail.ToJsonString())).ToArray(),
                result.PublishedUrl, result.ExternalContentId, result.PlatformStatus));
        }
        catch (Exception error)
        {
            committed = committed || IsCommitPersisted(task.Id);
            var platformSucceeded = result?.Status == PublishTaskStatus.Succeeded;
            var status = platformSucceeded ? PublishRunStatus.RecordFailed
                : committed ? PublishRunStatus.NeedsHuman
                : error is OperationCanceledException ? PublishRunStatus.Cancelled
                : PublishRunStatus.Failed;
            var message = platformSucceeded
                ? $"平台已确认提交，但本地归档失败，请勿重复发布：{error.Message}"
                : committed && error.Message.IndexOf("人工核对", StringComparison.Ordinal) < 0
                    ? $"{error.Message}；最终提交可能已发生，请人工核对"
                    : error.Message;
            var state = result is null ? (store.GetPublishTask(task.Id)?.AdapterStateJson ?? "{}") : MokoJson.Serialize(result.State);
            var events = result?.Events.Select(item => new AuditEventRecord(item.Sequence, item.Timestamp, item.Kind, item.Detail.ToJsonString())).ToArray() ?? [];
            store.CompletePublish(new PublishCompletion(task.Id, status, state, message, committed || platformSucceeded, events, result?.PublishedUrl, result?.ExternalContentId, result?.PlatformStatus));
        }
        finally
        {
            if (gateHeld) _browserOperationGate.Release();
            lock (_runLock)
            {
                _active.Remove(task.Id);
                cancellation.Dispose();
            }
        }
        var completedTask = store.GetPublishTask(task.Id) ?? task;
        PublishCompleted?.Invoke(completedTask);
        return completedTask;
    }

    private bool IsCommitPersisted(Guid taskId)
    {
        try { return store.GetPublishTask(taskId)?.CommitAttempted == true; }
        catch { return false; }
    }
}
