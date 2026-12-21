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
    public async Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken)
    {
        var draft = store.GetDraft(task.DraftId) ?? throw new InvalidOperationException("创作不存在");
        var confirmation = store.GetPublishConfirmation(task.ConfirmationId) ?? throw new PublishConfirmationException("发布确认不存在");
        var assets = store.GetAssets(confirmation.Snapshot.AssetIds);
        var config = new JsonObject();
        if (confirmation.Target.AccountId is not null)
        {
            config["account_id"] = confirmation.Target.AccountId;
            config["red_id"] = confirmation.Target.DisplayName;
        }
        var publishDraft = new PublishDraft(
            draft.Id.ToString(), draft.PlatformId, draft.CreationRevision, confirmation.DraftRevision,
            confirmation.Snapshot.Title, confirmation.Snapshot.Body,
            assets.Select(asset => asset.Path).ToArray(), confirmation.Snapshot.Topics, config);
        if (!adapters.TryGetValue(draft.PlatformId, out var adapter)) throw new InvalidOperationException($"不支持的平台：{draft.PlatformId}");
        return await runner.RunAsync(adapter, executor, publishDraft, cancellationToken).ConfigureAwait(false);
    }
}
