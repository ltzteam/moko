using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Domain;
using Moko.Publishing;

namespace Moko.Application;

public sealed class PublishTaskRunner(
    IMokoStore store,
    SerialRunner runner,
    IEffectExecutor executor,
    IReadOnlyDictionary<string, IPlatformAdapter> adapters) : IPublishTaskRunner
{
    public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) =>
        ExecuteAsync(task, cancellationToken, null);

    public async Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken, IProgress<PublishTaskProgress>? progress = null)
    {
        var draft = store.GetDraft(task.DraftId) ?? throw new InvalidOperationException("创作不存在");
        var confirmation = store.GetPublishConfirmation(task.ConfirmationId) ?? throw new PublishConfirmationException("发布确认不存在");
        var assets = store.GetAssets(confirmation.Snapshot.AssetIds);
        var config = new JsonObject { ["resume_required"] = true };
        var previous = store.ListPublishTasks(500).FirstOrDefault(item =>
            item.Id != task.Id && item.DraftId == task.DraftId && item.AdapterStateJson != "{}");
        if (previous is not null)
        {
            var previousState = JsonSerializer.Deserialize<AdapterState>(previous.AdapterStateJson, MokoJson.Options)
                ?? throw new InvalidDataException("上次发布状态无法读取");
            config["resume_step"] = previousState.Step;
            config["resume_state"] = previousState.Data.DeepClone();
        }
        if (confirmation.Target.AccountId is not null)
        {
            config["account_id"] = confirmation.Target.AccountId;
            config["red_id"] = confirmation.Target.DisplayName;
        }
        if (confirmation.Snapshot.Options is { } snapshotOptions)
        {
            config["platform_options"] = JsonSerializer.SerializeToNode(snapshotOptions, MokoJson.Options);
        }
        var publishDraft = new PublishDraft(
            draft.Id.ToString(), draft.PlatformId, draft.CreationRevision, confirmation.DraftRevision,
            confirmation.Snapshot.Title, confirmation.Snapshot.Body,
            assets.Select(asset => asset.Path).ToArray(), confirmation.Snapshot.Topics, config);
        if (!adapters.TryGetValue(draft.PlatformId, out var adapter)) throw new InvalidOperationException($"不支持的平台：{draft.PlatformId}");
        IProgress<SerialRunnerProgress>? serialProgress = progress is null ? null : new InlineProgress<SerialRunnerProgress>(sp =>
            progress.Report(new PublishTaskProgress(
                sp.Step,
                MokoJson.Serialize(sp.State),
                sp.Message,
                sp.CommitAttempted,
                sp.NewEvents.Select(e => new AuditEventRecord(e.Sequence, e.Timestamp, e.Kind, e.Detail.ToJsonString())).ToArray())));
        return await runner.RunAsync(adapter, executor, publishDraft, cancellationToken, serialProgress).ConfigureAwait(false);
    }
}
