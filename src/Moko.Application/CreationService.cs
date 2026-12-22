using Moko.Domain;

namespace Moko.Application;

public interface IAssetStorage
{
    Task<LocalAsset> ImportAsync(string sourcePath, CancellationToken cancellationToken);
}

public sealed class CreationService(IMokoStore store, IAssetStorage assets)
{
    public CreationDraft CreateBlank(Guid sessionId, string platformId = PlatformIds.Xiaohongshu) =>
        store.GetDraftBySession(sessionId) ?? store.CreateDraft(sessionId, DraftContent.Empty, platformId);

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

    public DraftDerivation Derive(Guid draftId, string targetPlatformId)
    {
        if (!PlatformIds.IsAuthoringPlatform(targetPlatformId)) throw new InvalidOperationException($"不支持的平台：{targetPlatformId}");
        var source = store.GetDraft(draftId) ?? throw new InvalidOperationException("创作不存在");
        if (source.PlatformId == targetPlatformId) throw new InvalidOperationException("派生的目标平台不能与原草稿相同");
        var derived = store.DeriveDraft(draftId, targetPlatformId);
        var dropped = Math.Max(0, source.Content.AssetIds.Count - derived.Content.AssetIds.Count);
        return new DraftDerivation(derived, dropped);
    }
}

public sealed record DraftDerivation(CreationDraft Draft, int DroppedImageCount);
