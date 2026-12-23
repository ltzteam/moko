using Moko.Domain;
using Xunit;

namespace Moko.Tests;

public sealed class PublishBatchStoreTests
{
    [Fact]
    public void PrepareBatch_and_ConfirmBatchPublish_are_atomic_and_ordered()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("批次存储");
        var xhs = fixture.Creations.Create(session.Id, new DraftContent("标题", "正文", ["咖啡"], []), PlatformIds.Xiaohongshu);
        var tw = fixture.Store.CreateVariant(xhs.CreationId, new DraftContent("", "推文", [], []), PlatformIds.Twitter);

        var prepared = fixture.Store.PrepareBatch(xhs.CreationId, [xhs.Id, tw.Id]);
        Assert.Equal(xhs.CreationId, prepared.Batch.CreationId);
        Assert.Equal(PublishBatchStatus.Pending, prepared.Batch.Status);
        Assert.Equal(2, prepared.Batch.TotalCount);
        Assert.Equal(2, prepared.Confirmations.Count);
        Assert.All(prepared.Confirmations, c => Assert.Equal(prepared.Batch.Id, c.BatchId));
        Assert.All(prepared.Confirmations, c => Assert.Equal(PublishConfirmationStatus.Pending, c.Status));

        // 为两条确认单绑定目标并确认
        foreach (var c in prepared.Confirmations)
        {
            fixture.Store.BindPublishTarget(c.Id, new PublishTarget("fp:" + c.Id, "账号" + c.Id.ToString()[..4], "acc"));
        }

        var tasks = fixture.Store.ConfirmBatchPublish(prepared.Batch.Id, prepared.Confirmations.Select(c => c.Id).ToArray());
        Assert.Equal(2, tasks.Count);
        Assert.Equal([1, 2], tasks.Select(t => t.BatchOrdinal).ToArray());
        Assert.All(tasks, t => Assert.Equal(prepared.Batch.Id, t.BatchId));
        Assert.Equal(PublishRunStatus.Queued, tasks[0].Status);
        Assert.Equal(DraftStatus.Publishing, fixture.Store.GetDraft(xhs.Id)!.Status);
        Assert.Equal(DraftStatus.Publishing, fixture.Store.GetDraft(tw.Id)!.Status);
        Assert.All(prepared.Confirmations, c => Assert.Equal(PublishConfirmationStatus.Accepted, fixture.Store.GetPublishConfirmation(c.Id)!.Status));

        // 同一批次不可重复确认
        Assert.Throws<PublishConfirmationException>(() => fixture.Store.ConfirmBatchPublish(prepared.Batch.Id, prepared.Confirmations.Select(c => c.Id).ToArray()));
        Assert.Equal(2, fixture.Store.ListPublishTasksByBatch(prepared.Batch.Id).Count);
    }

    [Fact]
    public void ConfirmBatchPublish_rolls_back_all_when_one_item_conflicts_and_skips_locked_in_prepare()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("批次回滚");
        var xhs = fixture.Creations.Create(session.Id, new DraftContent("标题", "正文", [], []), PlatformIds.Xiaohongshu);
        var tw = fixture.Store.CreateVariant(xhs.CreationId, new DraftContent("", "推文", [], []), PlatformIds.Twitter);
        // 同平台已有 xhs，另建独立作品验证同 Creation 排除锁定版本
        var otherCreation = fixture.Store.CreateDraft(session.Id, TestData.Content("已发布版本", "正文"), PlatformIds.Xiaohongshu);
        fixture.Store.SetDraftStatus(otherCreation.Id, DraftStatus.Submitted);

        var excludedPrepared = fixture.Store.PrepareBatch(xhs.CreationId, [xhs.Id, tw.Id, Guid.NewGuid()]);
        Assert.Equal(2, excludedPrepared.Confirmations.Count);

        foreach (var c in excludedPrepared.Confirmations)
            fixture.Store.BindPublishTarget(c.Id, new PublishTarget("fp:" + c.Id, "账号", "acc"));

        // 在确认前修改其中一个小红书草稿的 revision → 整批必须回滚
        fixture.Store.UpdateDraft(xhs.Id, xhs.Revision, xhs.Content with { Body = "被改过的正文" }, DraftChangeKind.Manual, "改", false);
        Assert.Throws<PublishConfirmationException>(() => fixture.Store.ConfirmBatchPublish(excludedPrepared.Batch.Id, excludedPrepared.Confirmations.Select(c => c.Id).ToArray()));

        Assert.Empty(fixture.Store.ListPublishTasksByBatch(excludedPrepared.Batch.Id));
        Assert.Equal(DraftStatus.Draft, fixture.Store.GetDraft(tw.Id)!.Status);
        Assert.All(excludedPrepared.Confirmations, c => Assert.Equal(PublishConfirmationStatus.Pending, fixture.Store.GetPublishConfirmation(c.Id)!.Status));

        // PrepareBatch 跳过已 Submitted 的版本并给出排除原因
        var anotherSession = fixture.Store.CreateSession("排除测试");
        var okDraft = fixture.Store.CreateDraft(anotherSession.Id, TestData.Content("正常", "正文"), PlatformIds.Xiaohongshu);
        var lockedDraft = fixture.Store.CreateDraft(anotherSession.Id, TestData.Content("锁定", "正文"), PlatformIds.Twitter);
        fixture.Store.SetDraftStatus(lockedDraft.Id, DraftStatus.Submitted);
        // 不同 Creation 拒绝混入同一批次
        Assert.Throws<InvalidOperationException>(() => fixture.Store.PrepareBatch(okDraft.CreationId, [okDraft.Id, lockedDraft.Id]));

        var lockedExcluded = fixture.Store.PrepareBatch(okDraft.CreationId, [okDraft.Id]);
        Assert.Single(lockedExcluded.Confirmations);
    }
}
