using Moko.Application;
using Moko.Domain;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class MultiPlatformVariantTests
{
    private const string OnePixelPngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    [Fact]
    public void DeriveVariant_stays_in_same_creation_and_never_truncates_body()
    {
        using var fixture = new TestStore();
        var ids = Enumerable.Range(0, 6).Select(i =>
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
            File.WriteAllBytes(path, Convert.FromBase64String(OnePixelPngBase64));
            return fixture.Store.RegisterAsset(path, $"img-{i}.png", "image/png", 68).Id;
        }).ToArray();
        var session = fixture.Store.CreateSession("原始标题");
        var longBody = string.Concat(Enumerable.Repeat("手冲咖啡与周末生活记录。", 40));
        var source = fixture.Creations.Create(session.Id, new DraftContent("原标题", longBody, ["咖啡", "日常 cafe"], ids), PlatformIds.Xiaohongshu);
        var originalTitle = fixture.Store.GetSession(session.Id)!.Title;

        var result = fixture.Creations.DeriveVariant(source.Id, PlatformIds.Twitter);
        var derived = result.Draft;

        Assert.Equal(session.Id, derived.SessionId);
        Assert.Equal(source.CreationId, derived.CreationId);
        Assert.Equal(source.Id, derived.DerivedFromDraftId);
        Assert.NotNull(derived.DerivedBaseSnapshot);
        Assert.Equal(source.Content.Body, derived.DerivedBaseSnapshot!.Body);
        Assert.Equal(source.Content.Body, derived.Content.Body); // 不截断正文
        Assert.Equal(4, derived.Content.AssetIds.Count);
        Assert.Equal(2, result.DroppedImageCount);
        Assert.Equal(ids.Skip(4).ToArray(), result.DroppedAssetIds);
        Assert.DoesNotContain(derived.Content.Topics, t => t.Any(char.IsWhiteSpace) || t.StartsWith('#'));

        // 原版本不变，会话标题未被派生改动，消息保留
        var unchanged = fixture.Store.GetDraft(source.Id)!;
        Assert.Equal(source.Revision, unchanged.Revision);
        Assert.Equal(ids, unchanged.Content.AssetIds);
        Assert.Equal(originalTitle, fixture.Store.GetSession(session.Id)!.Title);
        Assert.Equal(2, fixture.Store.ListDraftsByCreation(source.CreationId).Count);
        Assert.Throws<InvalidOperationException>(() => fixture.Creations.DeriveVariant(source.Id, PlatformIds.Twitter));
    }

    [Fact]
    public void DeriveVariant_from_twitter_to_xiaohongshu_gives_provisional_title()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("推文");
        var source = fixture.Store.CreateDraft(session.Id, new DraftContent("", "第一条推文的精彩开头用来生成标题", ["AI"], []), PlatformIds.Twitter);
        var result = fixture.Creations.DeriveVariant(source.Id, PlatformIds.Xiaohongshu);
        Assert.False(string.IsNullOrWhiteSpace(result.Draft.Content.Title));
        Assert.True(result.Draft.Content.Title.Length <= 20);
        Assert.Equal(source.CreationId, result.Draft.CreationId);
        Assert.Equal(0, result.DroppedImageCount);
    }

    [Fact]
    public void Publishing_one_variant_only_locks_that_variant_and_sidebar_shows_aggregate_kind()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("多平台作品");
        var xhs = fixture.Creations.Create(session.Id, new DraftContent("笔记标题", "笔记正文", ["咖啡"], []), PlatformIds.Xiaohongshu);
        var tw = fixture.Store.CreateVariant(xhs.CreationId, new DraftContent("", "推文正文", [], []), PlatformIds.Twitter);

        var summaries = fixture.Store.ListSessions().Where(s => s.Id == session.Id).ToList();
        Assert.Single(summaries);
        Assert.Equal("草稿", summaries[0].Kind);

        PublishVariantToSubmitted(fixture.Store, xhs);
        Assert.Equal(DraftStatus.Submitted, fixture.Store.GetDraft(xhs.Id)!.Status);
        Assert.Throws<DraftLockedException>(() => fixture.Store.UpdateDraft(xhs.Id, fixture.Store.GetDraft(xhs.Id)!.Revision, xhs.Content, DraftChangeKind.Manual, "改", false));
        Assert.Throws<DraftLockedException>(() => fixture.Store.PreparePublish(xhs.Id, fixture.Store.GetDraft(xhs.Id)!.Revision));

        // Twitter 版本完全不受影响
        var updatedTw = fixture.Creations.UpdateManually(tw.Id, tw.Revision, tw.Content with { Body = "修改后的推文" });
        Assert.Equal("修改后的推文", updatedTw.Content.Body);

        var midSummary = fixture.Store.ListSessions().Single(s => s.Id == session.Id);
        Assert.Equal("部分已发", midSummary.Kind);

        PublishVariantToSubmitted(fixture.Store, updatedTw);
        Assert.Equal("已提交", fixture.Store.ListSessions().Single(s => s.Id == session.Id).Kind);
    }

    private static void PublishVariantToSubmitted(IMokoStore store, CreationDraft draft)
    {
        var confirmation = store.PreparePublish(draft.Id, draft.Revision);
        store.BindPublishTarget(confirmation.Id, new PublishTarget("test:" + draft.PlatformId, "测试账号", "acc1"));
        var task = store.ConfirmPublish(confirmation.Id, draft.Revision, "test:" + draft.PlatformId);
        store.CompletePublish(new PublishCompletion(task.Id, PublishRunStatus.Submitted, "{}", "ok", true, []));
        Assert.Equal(DraftStatus.Submitted, store.GetDraft(draft.Id)!.Status);
    }
}
