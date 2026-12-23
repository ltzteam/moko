using Moko.Domain;
using Moko.Publishing;

namespace Moko.Application;

public interface IPublishTargetPreflight
{
    Task<PublishTarget> CheckAsync(CreationDraft draft, CancellationToken cancellationToken);
}

public interface IPublishTaskRunner
{
    Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken);
}

public sealed class PublishService(IMokoStore store, IPublishTaskRunner runner)
{
    private readonly object _runLock = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _active = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _batchCancellations = new();
    private readonly SemaphoreSlim _batchLoopGate = new(1, 1);

    public event Action<PublishTask>? PublishCompleted;
    public event Action<PublishBatch>? BatchProgressChanged;

    public PublishBatchResult PrepareBatch(Guid creationId, IReadOnlyList<Guid> draftIds) => store.PrepareBatch(creationId, draftIds);

    public PublishConfirmation Prepare(Guid draftId, long expectedRevision)
    {
        var draft = store.GetDraft(draftId) ?? throw new InvalidOperationException("创作不存在");
        if (draft.Status != DraftStatus.Draft) throw new DraftLockedException();
        if (draft.Revision != expectedRevision) throw new RevisionConflictException(draft.Revision);
        return PrepareBatch(draft.CreationId, [draftId]).Confirmations.Single();
    }

    public async Task<PublishConfirmation> CheckTargetAsync(Guid confirmationId, CancellationToken cancellationToken)
    {
        var confirmation = store.GetPublishConfirmation(confirmationId) ?? throw new PublishConfirmationException("发布确认不存在");
        var draft = store.GetDraft(confirmation.DraftId) ?? throw new InvalidOperationException("创作不存在");
        if (draft.Revision != confirmation.DraftRevision) throw new PublishConfirmationException("草稿已变化，请重新发起发布");
        var target = await runnerPreflight(draft, cancellationToken).ConfigureAwait(false);
        return store.BindPublishTarget(confirmationId, target);
    }

    private Func<CreationDraft, CancellationToken, Task<PublishTarget>>? _preflight;
    public void SetPreflight(IPublishTargetPreflight preflight) => _preflight = preflight.CheckAsync;

    private Task<PublishTarget> runnerPreflight(CreationDraft draft, CancellationToken cancellationToken) =>
        _preflight?.Invoke(draft, cancellationToken) ?? throw new PublishConfirmationException("当前环境无法检查发布浏览器");

    public PublishConfirmation Cancel(Guid confirmationId) => store.CancelPublish(confirmationId);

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

    public Task<IReadOnlyList<PublishTask>> ConfirmBatchAsync(Guid batchId, IReadOnlyList<Guid> confirmationIds)
    {
        var tasks = store.ConfirmBatchPublish(batchId, confirmationIds);
        var batchCts = new CancellationTokenSource();
        lock (_runLock) _batchCancellations[batchId] = batchCts;
        _ = RunBatchLoopAsync(batchId, tasks, batchCts);
        return Task.FromResult(tasks);
    }

    public void CancelActiveRuns()
    {
        lock (_runLock)
        {
            foreach (var cancellation in _active.Values) cancellation.Cancel();
            foreach (var batch in _batchCancellations.Values) batch.Cancel();
        }
    }

    private async Task RunBatchLoopAsync(Guid batchId, IReadOnlyList<PublishTask> tasks, CancellationTokenSource batchCts)
    {
        await _batchLoopGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var batch = store.GetPublishBatch(batchId) ?? throw new InvalidOperationException("发布批次不存在");
            batch = batch with { Status = PublishBatchStatus.Running, StartedAt = DateTimeOffset.UtcNow };
            store.SavePublishBatch(batch);
            BatchProgressChanged?.Invoke(batch);

            var succeeded = 0;
            var completedCount = 0;
            foreach (var task in tasks)
            {
                if (batchCts.IsCancellationRequested)
                {
                    break;
                }
                var taskCts = new CancellationTokenSource();
                lock (_runLock) _active[task.Id] = taskCts;

                PublishTask completed;
                try
                {
                    completed = await ExecuteAndComplete(task, taskCts).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    completed = task with { Status = PublishRunStatus.Failed, Message = error.Message };
                }
                completedCount++;
                if (completed.Status == PublishRunStatus.Submitted) succeeded++;
                batch = batch with { SucceededCount = succeeded, TotalCount = tasks.Count };
                store.SavePublishBatch(batch);
                BatchProgressChanged?.Invoke(batch);
            }

            var finalStatus = batchCts.IsCancellationRequested
                ? (succeeded > 0 ? PublishBatchStatus.PartiallyCompleted : PublishBatchStatus.Cancelled)
                : succeeded == tasks.Count
                    ? PublishBatchStatus.Completed
                    : succeeded > 0 ? PublishBatchStatus.PartiallyCompleted : PublishBatchStatus.Failed;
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

    private async Task<PublishTask> ExecuteAndComplete(PublishTask task, CancellationTokenSource cancellation)
    {
        PublishTaskResult? result = null;
        var committed = false;
        try
        {
            result = await runner.ExecuteAsync(task, cancellation.Token).ConfigureAwait(false);
            var status = result.Status switch
            {
                PublishTaskStatus.Succeeded => PublishRunStatus.Submitted,
                PublishTaskStatus.NeedsHuman => PublishRunStatus.NeedsHuman,
                PublishTaskStatus.Cancelled => PublishRunStatus.Cancelled,
                _ => PublishRunStatus.Failed,
            };
            committed = result.Events.Any(item => item.Kind == "action_started" && item.Detail["committing"]?.GetValue<bool>() == true);
            store.CompletePublish(new PublishCompletion(
                task.Id, status, MokoJson.Serialize(result.State), result.Message, committed,
                result.Events.Select(item => new AuditEventRecord(item.Sequence, item.Timestamp, item.Kind, item.Detail.ToJsonString())).ToArray()));
        }
        catch (Exception error)
        {
            var platformSucceeded = result?.Status == PublishTaskStatus.Succeeded;
            var status = platformSucceeded ? PublishRunStatus.RecordFailed : committed ? PublishRunStatus.NeedsHuman : PublishRunStatus.Failed;
            var message = platformSucceeded ? $"平台已确认提交，但本地归档失败，请勿重复发布：{error.Message}" : error.Message;
            var state = result is null ? "{}" : MokoJson.Serialize(result.State);
            var events = result?.Events.Select(item => new AuditEventRecord(item.Sequence, item.Timestamp, item.Kind, item.Detail.ToJsonString())).ToArray() ?? [];
            store.CompletePublish(new PublishCompletion(task.Id, status, state, message, committed || platformSucceeded, events));
        }
        finally
        {
            lock (_runLock)
            {
                _active.Remove(task.Id);
                cancellation.Dispose();
            }
        }
        var completed = store.ListPublishTasks(500).FirstOrDefault(item => item.Id == task.Id) ?? task;
        PublishCompleted?.Invoke(completed);
        return completed;
    }
}
