using Microsoft.Data.Sqlite;
using Moko.Application;
using Moko.Desktop.ViewModels;
using Moko.Domain;
using Moko.Infrastructure;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class SessionDeletionTests
{
    [Fact]
    public void Store_deletes_submitted_creation_with_messages_variants_revisions_and_publish_records_atomically()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("已发布作品");
        var xhs = fixture.Creations.Create(session.Id, TestData.Content("标题", "正文"), PlatformIds.Xiaohongshu);
        var tw = fixture.Store.CreateVariant(xhs.CreationId, TestData.Content("推", "推正文"), PlatformIds.Twitter);
        fixture.Store.UpdateDraft(xhs.Id, xhs.Revision, TestData.Content("标题2", "正文2"), DraftChangeKind.Manual, "改稿", true);
        fixture.Store.AppendMessage(session.Id, ChatRole.User, "写一篇", "{}", MessageStatus.Complete);

        var conf = fixture.Store.PreparePublish(xhs.Id, fixture.Store.GetDraft(xhs.Id)!.Revision);
        fixture.Store.BindPublishTarget(conf.Id, new PublishTarget("fp", "账号", "acc"));
        var task = fixture.Store.ConfirmPublish(conf.Id, fixture.Store.GetDraft(xhs.Id)!.Revision, "fp");
        fixture.Store.CompletePublish(new PublishCompletion(task.Id, PublishRunStatus.Submitted, "{}", "已发布", true, [], "https://www.xiaohongshu.com/explore/1"));
        var batch = fixture.Store.PrepareBatch(xhs.CreationId, [tw.Id]);

        var otherSession = fixture.Store.CreateSession("不受影响");
        fixture.Store.CreateDraft(otherSession.Id, TestData.Content("保留", "正文"), PlatformIds.Xiaohongshu);

        fixture.Store.DeleteSession(session.Id);

        Assert.Null(fixture.Store.GetSession(session.Id));
        Assert.Null(fixture.Store.GetDraft(xhs.Id));
        Assert.Null(fixture.Store.GetDraft(tw.Id));
        Assert.Empty(fixture.Store.ListMessages(session.Id));
        Assert.Null(fixture.Store.GetPublishTask(task.Id));
        Assert.Null(fixture.Store.GetPublishConfirmation(conf.Id));
        Assert.Null(fixture.Store.GetPublishBatch(batch.BatchId));
        Assert.Empty(fixture.Store.ListPublishConfirmationsByBatch(batch.BatchId));
        Assert.DoesNotContain(fixture.Store.ListSessions(), s => s.Id == session.Id);
        Assert.Single(fixture.Store.ListSessions(), s => s.Id == otherSession.Id);

        using var conn = new SqliteConnection($"Data Source={fixture.DatabasePath}");
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_key_check;";
        using var reader = pragma.ExecuteReader();
        Assert.False(reader.Read(), "foreign_key_check 不应有残留违反约束的记录");
    }

    [Fact]
    public void Store_refuses_to_delete_while_publish_task_is_running_or_queued()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("执行中");
        var draft = fixture.Store.CreateDraft(session.Id, TestData.Content("标题", "正文"), PlatformIds.Xiaohongshu);
        var conf = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        fixture.Store.BindPublishTarget(conf.Id, new PublishTarget("fp", "账号", "acc"));
        fixture.Store.ConfirmPublish(conf.Id, draft.Revision, "fp");

        Assert.Throws<InvalidOperationException>(() => fixture.Store.DeleteSession(session.Id));
        Assert.NotNull(fixture.Store.GetSession(session.Id));
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task Workspace_delete_requires_confirmation_and_handles_active_session_and_archived_items()
    {
        using var fixture = new TestStore();
        var publishedSession = fixture.Store.CreateSession("已发布的笔记");
        var draft = fixture.Store.CreateDraft(publishedSession.Id, TestData.Content("标题", "正文"), PlatformIds.Xiaohongshu);
        fixture.Store.SetDraftStatus(draft.Id, DraftStatus.Submitted);

        var otherSession = fixture.Store.CreateSession("另一篇");
        fixture.Store.SetSessionArchived(otherSession.Id, true);

        var interactions = new FakeInteractions { ConfirmationResult = false };
        var publish = new PublishService(fixture.Store, new NoopRunner());
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, interactions);
        await workspace.OpenDraftFromHistoryAsync(draft.Id);

        var target = workspace.Sessions.Single(i => i.Id == publishedSession.Id);
        await target.DeleteCommand.ExecuteAsync(null);
        Assert.NotNull(fixture.Store.GetSession(publishedSession.Id)); // 取消删除不改数据
        Assert.Contains("不会撤回", interactions.LastConfirmationMessage);

        interactions.ConfirmationResult = true;
        target = workspace.Sessions.Single(i => i.Id == publishedSession.Id);
        await target.DeleteCommand.ExecuteAsync(null);
        Assert.Null(fixture.Store.GetSession(publishedSession.Id));
        Assert.Null(workspace.CurrentSessionId);
        Assert.True(workspace.IsStarting);
        Assert.DoesNotContain(workspace.Sessions, i => i.Id == publishedSession.Id);

        workspace.ShowArchived = true;
        var archivedItem = workspace.ArchivedSessions.Single(i => i.Id == otherSession.Id);
        await archivedItem.DeleteCommand.ExecuteAsync(null);
        Assert.Null(fixture.Store.GetSession(otherSession.Id));
        Assert.Empty(workspace.ArchivedSessions);
    }

    private sealed class NoopRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => Task.FromResult(
            new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Failed, AdapterState.Create("x"), "noop", [], []));
    }
}
