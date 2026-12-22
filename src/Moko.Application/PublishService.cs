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

    public event Action<PublishTask>? PublishCompleted;

    public PublishConfirmation Prepare(Guid draftId, long expectedRevision) => store.PreparePublish(draftId, expectedRevision);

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
        var task = store.ConfirmPublish(confirmationId, confirmation.DraftRevision, confirmation.Target.Fingerprint);
        var cancellation = new CancellationTokenSource();
        lock (_runLock) _active[task.Id] = cancellation;
        _ = ExecuteAndComplete(task, cancellation);
        return Task.FromResult(task);
    }

    public void CancelActiveRuns()
    {
        lock (_runLock)
        {
            foreach (var cancellation in _active.Values) cancellation.Cancel();
        }
    }

    private async Task ExecuteAndComplete(PublishTask task, CancellationTokenSource cancellation)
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
            var completed = store.ListPublishTasks(500).FirstOrDefault(item => item.Id == task.Id);
            if (completed is not null) PublishCompleted?.Invoke(completed);
        }
    }
}
