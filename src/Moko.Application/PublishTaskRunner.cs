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
    public async Task<PublishTaskResult> RestoreDraftFromPlatformAsync(Guid draftId, long expectedRevision, bool publishAfterRestore, CancellationToken cancellationToken)
    {
        var draft = store.GetDraft(draftId) ?? throw new InvalidOperationException("创作不存在");
        if (draft.Revision != expectedRevision) throw new RevisionConflictException(draft.Revision);
        if (!adapters.TryGetValue(draft.PlatformId, out var adapter)) throw new InvalidOperationException($"不支持的平台：{draft.PlatformId}");
        var config = new JsonObject
        {
            ["platform_draft_mode"] = "restore_draft",
            ["restore_draft_title"] = draft.Content.Title,
            ["restore_draft_body"] = draft.Content.Body,
            ["restore_draft_image_count"] = draft.Content.AssetIds.Count,
            ["stop_at_review"] = !publishAfterRestore,
        };
        ApplyBoundAccountConfig(config, draft.PlatformId, draft.Content.Options);
        if (draft.Content.Options is { } options) config["platform_options"] = JsonSerializer.SerializeToNode(options, MokoJson.Options);
        // 恢复模式的目标指纹来自本地草稿记录，而非本地 AssetIds 上传路径。
        config["restore_draft_image_count"] = draft.Content.AssetIds.Count;
        var publishDraft = new PublishDraft(
            draft.Id.ToString(), draft.PlatformId, draft.CreationRevision, draft.Revision,
            draft.Content.Title, draft.Content.Body, [], draft.Content.Topics, config);
        return await runner.RunAsync(adapter, executor, publishDraft, cancellationToken).ConfigureAwait(false);
    }

    private void ApplyBoundAccountConfig(JsonObject config, string platformId, Moko.Domain.PlatformDraftOptions? options)
    {
        if (options?.TargetAccountId is not { Length: > 0 } boundId) return;
        var profile = store.GetAccountProfile(platformId, boundId);
        config["account_id"] = profile?.AccountId ?? boundId;
        config["red_id"] = profile?.RedId ?? boundId;
    }

    private static void ApplyCoverConfig(JsonObject config, Moko.Domain.PlatformDraftOptions options, IReadOnlyList<Guid> assetIds, string? resolvedPath)
    {
        if (options.CoverAssetId is not { } coverId) return;
        var assetArray = assetIds.ToArray();
        var idx = Array.IndexOf(assetArray, coverId);
        config["cover_asset_id"] = coverId.ToString();
        if (idx >= 0) config["cover_asset_index"] = idx;
        if (resolvedPath is not null) config["cover_asset_path"] = resolvedPath;
    }

    public async Task<PublishTaskResult> SaveDraftToPlatformAsync(Guid draftId, long expectedRevision, CancellationToken cancellationToken)
    {
        var draft = store.GetDraft(draftId) ?? throw new InvalidOperationException("创作不存在");
        if (draft.Revision != expectedRevision) throw new RevisionConflictException(draft.Revision);
        if (!adapters.TryGetValue(draft.PlatformId, out var adapter)) throw new InvalidOperationException($"不支持的平台：{draft.PlatformId}");
        var assets = store.GetAssets(draft.Content.AssetIds);
        var config = new JsonObject { ["platform_draft_mode"] = "save_only" };
        if (draft.Content.Options is { } options)
        {
            config["platform_options"] = JsonSerializer.SerializeToNode(options, MokoJson.Options);
            ApplyCoverConfig(config, options, draft.Content.AssetIds, store.GetAssets(options.CoverAssetId is { } cid ? [cid] : []).FirstOrDefault()?.Path);
            ApplyBoundAccountConfig(config, draft.PlatformId, options);
        }
        var publishDraft = new PublishDraft(
            draft.Id.ToString(), draft.PlatformId, draft.CreationRevision, draft.Revision,
            draft.Content.Title, draft.Content.Body, assets.Select(a => a.Path).ToArray(), draft.Content.Topics, config);
        // 不调用 store.CompletePublish：平台草稿保存绝不改变本地 DraftStatus 或写入 PublishedUrl。
        return await runner.RunAsync(adapter, executor, publishDraft, cancellationToken).ConfigureAwait(false);
    }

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
            ApplyCoverConfig(config, snapshotOptions, confirmation.Snapshot.AssetIds, store.GetAssets(snapshotOptions.CoverAssetId is { } cid ? [cid] : []).FirstOrDefault()?.Path);
            ApplyBoundAccountConfig(config, draft.PlatformId, snapshotOptions);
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
        var result = await runner.RunAsync(adapter, executor, publishDraft, cancellationToken, serialProgress).ConfigureAwait(false);
        if (result.Status == PublishTaskStatus.Succeeded && string.IsNullOrWhiteSpace(result.PublishedUrl) && adapter is IPlatformPostPublishReader postReader)
        {
            result = await TryBackfillNoteAsync(result, confirmation, postReader, executor, cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    // 发布状态机已结束且串行浏览器门仍由 PublishService 持有：只读打开列表页并按固定 TabId 回查，绝不点击或重发。
    private static async Task<PublishTaskResult> TryBackfillNoteAsync(
        PublishTaskResult result, PublishConfirmation confirmation,
        IPlatformPostPublishReader postReader, IEffectExecutor executor, CancellationToken cancellationToken)
    {
        try
        {
            ulong? tabId = ulong.TryParse(result.State.Data["tab_id"]?.ToJsonString(), out var parsed) ? parsed : null;
            var noteTitle = confirmation.Snapshot.Title ?? "";
            var noteBody = confirmation.Snapshot.Body ?? "";
            var expectedAccount = confirmation.Target.AccountId;

            await executor.ExecuteAsync(new BrowserAction { Kind = ActionType.Navigate, Url = postReader.LookupEntryUrl }, new Observation { TabId = tabId }, cancellationToken).ConfigureAwait(false);

            ulong? lookupTabId = null;
            for (var round = 0; round < 4; round++)
            {
                try
                {
                    var obs = await executor.ObserveAsync(postReader.BuildLookupQuery(lookupTabId), cancellationToken).ConfigureAwait(false);
                    if (obs.TabId is { } observedTab) lookupTabId = observedTab;
                    if (postReader.IsLookupBlocked(obs)) break;
                    var match = postReader.FindUniqueNoteMatch(obs, expectedAccount, noteTitle, noteBody);
                    if (match is not null)
                    {
                        var stateData = result.State.Data.DeepClone().AsObject();
                        stateData["published_url"] = match.Url;
                        stateData["published_id"] = match.NoteId;
                        if (match.StatusCode != "unknown") stateData["platform_status"] = match.StatusCode;
                        return result with
                        {
                            State = result.State with { Data = stateData },
                            PublishedUrl = match.Url,
                            ExternalContentId = match.NoteId,
                            PlatformStatus = match.StatusCode == "unknown" ? null : match.StatusCode,
                            Message = (result.Message ?? "已确认提交") + $"（平台笔记状态：{match.StatusLabel}" + (string.IsNullOrWhiteSpace(match.RejectReason) ? "）" : $"，原因：{PlatformSensingService.Truncate(match.RejectReason, 160)}）"),
                        };
                    }
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // 单轮只读观察失败继续有限重试，绝不影响已确认成功的发布结果。
                }
                if (round < 3)
                {
                    try
                    {
                        await executor.ExecuteAsync(new BrowserAction { Kind = ActionType.Wait, DurationMs = 400 }, new Observation { TabId = lookupTabId }, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception) { break; }
                }
            }
            return result with { Message = (result.Message ?? "已确认提交") + "（笔记状态自动回查未唯一确定，可在平台笔记管理中核对）" };
        }
        catch (Exception)
        {
            return result;
        }
    }
}
