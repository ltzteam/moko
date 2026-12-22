using Moko.Application;
using Moko.Domain;
using Xunit;

namespace Moko.Tests;

public sealed class StoreTests
{
    [Fact]
    public void Conversation_does_not_create_draft_and_restart_restores_messages()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("讨论选题");
        fixture.Store.AppendMessage(session.Id, ChatRole.User, "可以怎么写？", "{}", MessageStatus.Complete);
        fixture.Store.AppendMessage(session.Id, ChatRole.Assistant, "可以从真实经历开始。", "{}", MessageStatus.Complete);
        var reopened = fixture.Reopen();
        Assert.Equal(2, reopened.ListMessages(session.Id).Count);
        Assert.Null(reopened.GetDraftBySession(session.Id));
        Assert.Equal("对话", reopened.ListSessions().Single().Kind);
    }

    [Fact]
    public void Ai_update_is_revision_checked_and_undoable()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("创作");
        var draft = fixture.Creations.Create(session.Id, TestData.Content());
        var changed = fixture.Creations.UpdateByAi(draft.Id, draft.Revision, TestData.Content("更短的标题", "新的正文"), "缩短");
        Assert.Equal(2, changed.Revision);
        Assert.Throws<RevisionConflictException>(() => fixture.Creations.UpdateByAi(draft.Id, draft.Revision, TestData.Content("冲突", ""), "冲突"));
        var undone = fixture.Creations.UndoLatestAi(draft.Id);
        Assert.Equal(draft.Content.Title, undone.Content.Title);
        Assert.Equal(draft.Content.Body, undone.Content.Body);
        Assert.Equal(3, undone.Revision);
    }

    [Fact]
    public void Publish_confirmation_is_single_use_without_browser_precheck()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("创作");
        var draft = fixture.Creations.Create(session.Id, TestData.Content());
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        Assert.False(confirmation.Target.IsConfirmed);
        var task = fixture.Store.ConfirmPublish(confirmation.Id, draft.Revision, confirmation.Target.Fingerprint);
        Assert.Equal(PublishRunStatus.Queued, task.Status);
        Assert.Throws<PublishConfirmationException>(() => fixture.Store.ConfirmPublish(confirmation.Id, draft.Revision, confirmation.Target.Fingerprint));
        Assert.Throws<DraftLockedException>(() => fixture.Creations.UpdateManually(draft.Id, draft.Revision, TestData.Content("新标题")));
        fixture.Store.CompletePublish(new PublishCompletion(task.Id, PublishRunStatus.Submitted, "{}", "已提交", true, []));
        Assert.Equal(DraftStatus.Submitted, fixture.Store.GetDraft(draft.Id)!.Status);
        var copy = fixture.Creations.Copy(draft.Id);
        Assert.Equal(DraftStatus.Draft, copy.Status);
        Assert.NotEqual(session.Id, copy.SessionId);
    }

    [Fact]
    public void Interrupted_tasks_remain_retryable_after_restart()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("创作");
        var draft = fixture.Creations.Create(session.Id, TestData.Content());
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        var task = fixture.Store.ConfirmPublish(confirmation.Id, draft.Revision, confirmation.Target.Fingerprint);
        fixture.Reopen().RecoverInterruptedPublishTasks();
        Assert.Equal(PublishRunStatus.NeedsHuman, fixture.Store.ListPublishTasks(1).Single().Status);
        Assert.Equal(DraftStatus.Draft, fixture.Store.GetDraft(draft.Id)!.Status);
        Assert.Contains("人工核对", fixture.Store.ListPublishTasks(1).Single().Message, StringComparison.Ordinal);
        Assert.NotNull(fixture.Store.PreparePublish(draft.Id, draft.Revision));
    }

    [Fact]
    public void Failed_publish_remains_editable_and_retryable_even_after_commit_attempt()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("创作");
        var draft = fixture.Creations.Create(session.Id, TestData.Content());
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        var task = fixture.Store.ConfirmPublish(confirmation.Id, draft.Revision, confirmation.Target.Fingerprint);

        fixture.Store.CompletePublish(new PublishCompletion(task.Id, PublishRunStatus.NeedsHuman, "{}", "提交结果未知", true, []));

        Assert.Equal(DraftStatus.Draft, fixture.Store.GetDraft(draft.Id)!.Status);
        var changed = fixture.Creations.UpdateManually(draft.Id, draft.Revision, TestData.Content("修改后继续发布"));
        Assert.NotNull(fixture.Store.PreparePublish(changed.Id, changed.Revision));
    }

    [Fact]
    public void Publish_history_reads_snapshot_target_assets_and_ordered_events()
    {
        using var fixture = new TestStore();
        var first = fixture.Store.RegisterAsset("/tmp/first.png", "first.png", "image/png", 10);
        var second = fixture.Store.RegisterAsset("/tmp/second.png", "second.png", "image/png", 20);
        var session = fixture.Store.CreateSession("历史创作");
        var draft = fixture.Creations.Create(session.Id, TestData.Content("发布时标题") with { AssetIds = [second.Id, first.Id] });
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        fixture.Store.BindPublishTarget(confirmation.Id, new PublishTarget("default-chrome:user-1", "创作者一号", "user-1"));
        var task = fixture.Store.ConfirmPublish(confirmation.Id, draft.Revision, "default-chrome:user-1");
        var later = DateTimeOffset.UtcNow;
        fixture.Store.CompletePublish(new PublishCompletion(task.Id, PublishRunStatus.Failed, "{}", "模拟失败", false,
        [
            new AuditEventRecord(1, later, "action_failed", "{\"message\":\"失败\"}"),
            new AuditEventRecord(0, later.AddSeconds(-1), "observation", "{}"),
        ]));
        fixture.Creations.UpdateManually(draft.Id, draft.Revision, TestData.Content("后来修改的标题") with { AssetIds = [first.Id] });

        var overview = fixture.Store.ListPublishTaskOverviews(10).Single();
        var detail = fixture.Store.GetPublishTaskDetail(task.Id)!;

        Assert.Equal(session.Id, overview.SessionId);
        Assert.Equal("发布时标题", overview.Confirmation.Snapshot.Title);
        Assert.Equal("创作者一号", overview.Confirmation.Target.DisplayName);
        Assert.Equal("发布时标题", detail.Overview.Confirmation.Snapshot.Title);
        Assert.Equal([second.Id, first.Id], detail.Assets.Select(asset => asset.Id));
        Assert.Equal([0L, 1L], detail.Events.Select(item => item.Sequence));
        Assert.Equal("observation", detail.Events[0].Kind);
        Assert.Null(fixture.Store.GetPublishTaskDetail(Guid.NewGuid()));
    }

    [Fact]
    public void Editing_after_prepare_expires_confirmation()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("创作");
        var draft = fixture.Creations.Create(session.Id, TestData.Content());
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        var target = new PublishTarget("default-chrome:user-1", "创作者", "user-1");
        fixture.Store.BindPublishTarget(confirmation.Id, target);
        var changed = fixture.Creations.UpdateManually(draft.Id, draft.Revision, TestData.Content("修改后的标题"));
        Assert.Throws<PublishConfirmationException>(() => fixture.Store.ConfirmPublish(confirmation.Id, changed.Revision, target.Fingerprint));
        Assert.Equal(PublishConfirmationStatus.Expired, fixture.Store.GetPublishConfirmation(confirmation.Id)!.Status);
    }
}
