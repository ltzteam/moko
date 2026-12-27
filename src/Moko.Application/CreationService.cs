using Moko.Domain;

namespace Moko.Application;

public interface IAssetStorage
{
    Task<LocalAsset> ImportAsync(string sourcePath, CancellationToken cancellationToken);
}

public sealed class CreationService(IMokoStore store, IAssetStorage assets)
{
    public CreationDraft CreateBlank(Guid sessionId, string platformId = PlatformIds.Xiaohongshu)
    {
        if (store.GetActiveCreationId(sessionId) is { } creationId)
        {
            var existing = store.ListDraftsByCreation(creationId).FirstOrDefault(d => d.PlatformId == platformId);
            if (existing is not null) return existing;
            return store.CreateVariant(creationId, DraftContent.Empty, platformId);
        }
        return store.CreateDraft(sessionId, DraftContent.Empty, platformId);
    }

    public IReadOnlyList<CreationDraft> CreateBlankVariants(Guid sessionId, IReadOnlyList<string> platformIds)
    {
        var platforms = platformIds.Where(PlatformIds.IsAuthoringPlatform).Distinct().ToArray();
        if (platforms.Length == 0) throw new InvalidOperationException("请至少选择一个创作平台");
        var result = new List<CreationDraft> { store.CreateDraft(sessionId, DraftContent.Empty, platforms[0]) };
        for (var i = 1; i < platforms.Length; i++)
        {
            result.Add(store.CreateVariant(result[0].CreationId, DraftContent.Empty, platforms[i]));
        }
        return result;
    }

    public CreationDraft Create(Guid sessionId, DraftContent content, string platformId = PlatformIds.Xiaohongshu)
    {
        if (!PlatformIds.IsAuthoringPlatform(platformId)) throw new InvalidOperationException($"不支持的平台：{platformId}");
        content = content.Normalize();
        if (string.IsNullOrWhiteSpace(content.Title) && string.IsNullOrWhiteSpace(content.Body)) throw new InvalidOperationException("标题和正文不能同时为空");
        return store.CreateDraft(sessionId, content, platformId);
    }

    public CreationDraft UpdateManually(Guid draftId, long expectedRevision, DraftContent content) =>
        store.UpdateDraft(draftId, expectedRevision, content, DraftChangeKind.Manual, "手动编辑", false);

    public CreationDraft UpdateByAi(Guid draftId, long expectedRevision, DraftContent content, string summary) =>
        store.UpdateDraft(draftId, expectedRevision, content, DraftChangeKind.Ai, summary, true);

    public CreationDraft UndoLatestAi(Guid draftId)
    {
        var draft = store.GetDraft(draftId) ?? throw new InvalidOperationException("创作不存在");
        var change = store.GetLatestTrackedRevision(draftId) ?? throw new InvalidOperationException("没有可撤销的 AI 修改");
        if (change.Kind != DraftChangeKind.Ai || change.ResultRevision != draft.Revision) throw new InvalidOperationException("AI 修改后又有新编辑，请通过版本历史处理");
        return store.UpdateDraft(draftId, draft.Revision, change.Before, DraftChangeKind.Undo, "撤销 AI 修改", true);
    }

    public async Task<(CreationDraft Draft, LocalAsset Asset)> ImportAssetAsync(Guid draftId, string sourcePath, CancellationToken cancellationToken)
    {
        var draft = store.GetDraft(draftId) ?? throw new InvalidOperationException("创作不存在");
        var asset = await assets.ImportAsync(sourcePath, cancellationToken).ConfigureAwait(false);
        var content = draft.Content with { AssetIds = draft.Content.AssetIds.Concat([asset.Id]).ToArray() };
        return (UpdateManually(draftId, draft.Revision, content), asset);
    }

    public CreationDraft MoveAsset(Guid draftId, Guid assetId, int targetIndex)
    {
        var draft = store.GetDraft(draftId) ?? throw new InvalidOperationException("创作不存在");
        var ids = draft.Content.AssetIds.ToList();
        var oldIndex = ids.IndexOf(assetId);
        if (oldIndex < 0) throw new InvalidOperationException("图片不属于当前创作");
        ids.RemoveAt(oldIndex);
        ids.Insert(Math.Clamp(targetIndex, 0, ids.Count), assetId);
        return UpdateManually(draftId, draft.Revision, draft.Content with { AssetIds = ids });
    }

    public CreationDraft RemoveAsset(Guid draftId, Guid assetId)
    {
        var draft = store.GetDraft(draftId) ?? throw new InvalidOperationException("创作不存在");
        return UpdateManually(draftId, draft.Revision, draft.Content with { AssetIds = draft.Content.AssetIds.Where(id => id != assetId).ToArray() });
    }

    public CreationDraft Copy(Guid draftId) => store.CopyDraft(draftId);

    public VariantSyncPreview PreviewSync(Guid sourceDraftId, Guid targetDraftId)
    {
        var source = store.GetDraft(sourceDraftId) ?? throw new InvalidOperationException("源草稿不存在");
        var target = store.GetDraft(targetDraftId) ?? throw new InvalidOperationException("目标草稿不存在");
        if (source.CreationId != target.CreationId) throw new InvalidOperationException("只能在同一作品的平台版本之间同步");

        var changes = new List<VariantFieldChange>();
        if (!string.Equals(source.Content.Title, target.Content.Title, StringComparison.Ordinal))
            changes.Add(new VariantFieldChange("title", "标题", target.Content.Title, source.Content.Title));
        if (!string.Equals(source.Content.Body, target.Content.Body, StringComparison.Ordinal))
            changes.Add(new VariantFieldChange("body", "正文", target.Content.Body, source.Content.Body));
        if (!source.Content.Topics.SequenceEqual(target.Content.Topics, StringComparer.Ordinal))
            changes.Add(new VariantFieldChange("topics", "话题", string.Join("，", target.Content.Topics), string.Join("，", source.Content.Topics)));
        if (!source.Content.AssetIds.SequenceEqual(target.Content.AssetIds))
            changes.Add(new VariantFieldChange("asset_ids", "配图", $"{target.Content.AssetIds.Count} 张", $"{source.Content.AssetIds.Count} 张"));

        var hasIndependentEdits = target.DerivedBaseSnapshot is { } baseline && !ContentEquals(target.Content, baseline);
        return new VariantSyncPreview(sourceDraftId, targetDraftId, hasIndependentEdits, changes.Count > 0, changes);
    }

    public CreationDraft ApplySync(Guid sourceDraftId, Guid targetDraftId, long expectedTargetRevision, VariantSyncMode mode, DraftContent? adaptedContent = null)
    {
        var source = store.GetDraft(sourceDraftId) ?? throw new InvalidOperationException("源草稿不存在");
        var target = store.GetDraft(targetDraftId) ?? throw new InvalidOperationException("目标草稿不存在");
        if (source.CreationId != target.CreationId) throw new InvalidOperationException("只能在同一作品的平台版本之间同步");

        if (mode == VariantSyncMode.AdaptedContent)
        {
            if (adaptedContent is null) throw new InvalidOperationException("AdaptedContent 同步必须提供改写后的内容");
            return store.ApplyVariantSync(targetDraftId, sourceDraftId, expectedTargetRevision, adaptedContent with { Options = target.Content.Options }, DraftChangeKind.Ai, "AI 同步适配平台版本", true);
        }

        return store.ApplyVariantSync(targetDraftId, sourceDraftId, expectedTargetRevision, source.Content with { Options = target.Content.Options }, DraftChangeKind.Manual, "从主稿同步覆盖", false);
    }

    private static bool ContentEquals(DraftContent left, DraftContent right) =>
        string.Equals(left.Title, right.Title, StringComparison.Ordinal)
        && string.Equals(left.Body, right.Body, StringComparison.Ordinal)
        && left.Topics.SequenceEqual(right.Topics, StringComparer.Ordinal)
        && left.AssetIds.SequenceEqual(right.AssetIds)
        && Equals(left.Options, right.Options);

    public DraftDerivation DeriveVariant(Guid draftId, string targetPlatformId)
    {
        if (!PlatformIds.IsAuthoringPlatform(targetPlatformId)) throw new InvalidOperationException($"不支持的平台：{targetPlatformId}");
        var source = store.GetDraft(draftId) ?? throw new InvalidOperationException("创作不存在");
        if (source.PlatformId == targetPlatformId) throw new InvalidOperationException("派生的目标平台不能与原草稿相同");
        if (store.ListDraftsByCreation(source.CreationId).Any(d => d.PlatformId == targetPlatformId))
            throw new InvalidOperationException($"当前作品已有{PlatformIds.ShortName(targetPlatformId)}版本");
        var derived = store.DeriveDraft(draftId, targetPlatformId);
        var dropped = source.Content.AssetIds.Skip(PlatformIds.MaxImages(targetPlatformId)).ToArray();
        return new DraftDerivation(derived, dropped.Length, dropped);
    }
}

public sealed record DraftDerivation(CreationDraft Draft, int DroppedImageCount, IReadOnlyList<Guid>? DroppedAssetIds = null);

public enum VariantSyncMode
{
    Overwrite,
    AdaptedContent,
}

public sealed record VariantFieldChange(string Field, string Label, string Before, string After);

public sealed record VariantSyncPreview(
    Guid SourceDraftId,
    Guid TargetDraftId,
    bool TargetHasIndependentEdits,
    bool HasSourceUpdates,
    IReadOnlyList<VariantFieldChange> Changes);
