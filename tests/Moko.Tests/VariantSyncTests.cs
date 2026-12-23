using Moko.Application;
using Moko.Domain;
using Xunit;

namespace Moko.Tests;

public sealed class VariantSyncTests
{
    [Fact]
    public void PreviewSync_and_ApplySync_track_baseline_independent_edits_and_overwrite_atomically()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("同步测试");
        var source = fixture.Creations.Create(session.Id, new DraftContent("主稿标题 v1", "主稿正文 v1", ["咖啡"], []), PlatformIds.Xiaohongshu);
        var derived = fixture.Creations.DeriveVariant(source.Id, PlatformIds.Twitter).Draft;

        // 初始派生后目标与基线一致（派生时 Twitter 去除了话题空白等基础整理，正文一致）
        var p0 = fixture.Creations.PreviewSync(source.Id, derived.Id);
        Assert.False(p0.TargetHasIndependentEdits);

        // 源修改 + 目标独立修改
        source = fixture.Creations.UpdateManually(source.Id, source.Revision, source.Content with { Body = "主稿正文 v2", Title = "主稿标题 v2" });
        var targetEdited = fixture.Creations.UpdateManually(derived.Id, derived.Revision, derived.Content with { Body = "目标自己的独立润色" });
        var p1 = fixture.Creations.PreviewSync(source.Id, targetEdited.Id);
        Assert.True(p1.TargetHasIndependentEdits);
        Assert.True(p1.Changes.Count > 0);
        Assert.Contains(p1.Changes, c => c.Field == "body");

        // 显式 Overwrite 后更新内容与基线
        var synced = fixture.Creations.ApplySync(source.Id, targetEdited.Id, targetEdited.Revision, VariantSyncMode.Overwrite);
        Assert.Equal("主稿正文 v2", synced.Content.Body);
        Assert.Equal("主稿标题 v2", synced.Content.Title);
        Assert.NotNull(synced.DerivedBaseSnapshot);
        Assert.Equal("主稿正文 v2", synced.DerivedBaseSnapshot!.Body);

        var p2 = fixture.Creations.PreviewSync(source.Id, synced.Id);
        Assert.False(p2.TargetHasIndependentEdits);
        Assert.Empty(p2.Changes);

        // revision 冲突拒绝
        Assert.Throws<RevisionConflictException>(() => fixture.Creations.ApplySync(source.Id, synced.Id, targetEdited.Revision, VariantSyncMode.Overwrite));

        // Submitted 目标拒绝同步
        fixture.Store.SetDraftStatus(synced.Id, DraftStatus.Submitted);
        Assert.Throws<DraftLockedException>(() => fixture.Creations.ApplySync(source.Id, synced.Id, synced.Revision, VariantSyncMode.Overwrite));
    }

    [Fact]
    public void Adapted_sync_records_ai_revision_for_undo()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("AI 同步");
        var source = fixture.Creations.Create(session.Id, new DraftContent("长文标题", string.Concat(Enumerable.Repeat("很长的一段正文。", 40)), ["咖啡"], []), PlatformIds.Xiaohongshu);
        var target = fixture.Creations.DeriveVariant(source.Id, PlatformIds.Twitter).Draft;
        var adapted = target.Content with { Body = "精简后的推文", Topics = ["手冲"] };

        var synced = fixture.Creations.ApplySync(source.Id, target.Id, target.Revision, VariantSyncMode.AdaptedContent, adapted);
        Assert.Equal("精简后的推文", synced.Content.Body);

        var undone = fixture.Creations.UndoLatestAi(target.Id);
        Assert.Equal(target.Content.Body, undone.Content.Body);
    }
}
