using Moko.Application;
using Moko.Domain;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class PublishPersistenceTests
{
    [Fact]
    public void Running_progress_persists_status_state_commit_flag_and_events_incrementally()
    {
        using var fixture = new TestStore();
        var draft = fixture.Store.CreateDraft(fixture.Store.CreateSession("运行落库").Id, TestData.Content("标题", "正文"), PlatformIds.Xiaohongshu);
        var conf = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        fixture.Store.BindPublishTarget(conf.Id, new PublishTarget("fp", "账号", "acc"));
        var task = fixture.Store.ConfirmPublish(conf.Id, draft.Revision, "fp");

        var e0 = new AuditEventRecord(0, DateTimeOffset.UtcNow, "observation", "{\"n\":0}");
        fixture.Store.UpdateRunningPublishTask(task.Id, "{\"step\":\"title\"}", "正在填写标题", false, [e0]);

        var running = fixture.Store.GetPublishTask(task.Id)!;
        Assert.Equal(PublishRunStatus.Running, running.Status);
        Assert.Contains("title", running.AdapterStateJson);
        Assert.Equal("正在填写标题", running.Message);
        Assert.False(running.CommitAttempted);

        // committing 阶段立即置 commit_attempted=1
        fixture.Store.UpdateRunningPublishTask(task.Id, "{\"step\":\"confirm\"}", "正在提交", true, []);
        Assert.True(fixture.Store.GetPublishTask(task.Id)!.CommitAttempted);

        // 后续非 commit 进度不会把 commit_attempted 清回 0
        fixture.Store.UpdateRunningPublishTask(task.Id, null, "等待结果", false, []);
        Assert.True(fixture.Store.GetPublishTask(task.Id)!.CommitAttempted);

        // 终态写入与增量事件重叠时不报主键冲突
        var e1 = new AuditEventRecord(1, DateTimeOffset.UtcNow, "action_started", "{\"committing\":true}");
        fixture.Store.CompletePublish(new PublishCompletion(
            task.Id, PublishRunStatus.Submitted, "{\"step\":\"done\"}", "发布成功", true, [e0, e1],
            "https://www.xiaohongshu.com/explore/65f0000000000000000000aa", "65f0000000000000000000aa"));

        var detail = fixture.Store.GetPublishTaskDetail(task.Id)!;
        Assert.Equal(2, detail.Events.Count);
        Assert.Equal("https://www.xiaohongshu.com/explore/65f0000000000000000000aa", detail.Overview.Task.PublishedUrl);

        var finishedDraft = fixture.Store.GetDraft(draft.Id)!;
        Assert.Equal(DraftStatus.Submitted, finishedDraft.Status);
        Assert.Equal("https://www.xiaohongshu.com/explore/65f0000000000000000000aa", finishedDraft.PublishedUrl);
        Assert.Equal("65f0000000000000000000aa", finishedDraft.PlatformContentId);
        Assert.NotNull(finishedDraft.PublishedAt);
    }

    [Fact]
    public async Task Crash_recovery_sets_commit_attempted_and_triggers_human_gate_on_retry()
    {
        using var fixture = new TestStore();
        var draft = fixture.Store.CreateDraft(fixture.Store.CreateSession("崩溃恢复").Id, TestData.Content("标题", "正文"), PlatformIds.Xiaohongshu);
        var conf = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        fixture.Store.BindPublishTarget(conf.Id, new PublishTarget("fp", "账号", "acc"));
        var task = fixture.Store.ConfirmPublish(conf.Id, draft.Revision, "fp");
        fixture.Store.UpdateRunningPublishTask(task.Id, "{\"step\":\"x\"}", "运行中", false, []);

        fixture.Store.RecoverInterruptedPublishTasks();

        var recovered = fixture.Store.GetPublishTask(task.Id)!;
        Assert.Equal(PublishRunStatus.NeedsHuman, recovered.Status);
        Assert.True(recovered.CommitAttempted);
        Assert.Equal(DraftStatus.Draft, fixture.Store.GetDraft(draft.Id)!.Status);
        Assert.Contains("人工核对", recovered.Message);

        // 重试必须显式人工确认
        var service = new PublishService(fixture.Store, new InlineOkRunner());
        var retryBatch = service.PrepareBatch(draft.CreationId, [draft.Id]);
        var retryConfId = retryBatch.Confirmations[0].Id;
        await Assert.ThrowsAsync<PublishConfirmationException>(() => service.ConfirmBatchAsync(retryBatch.Batch.Id, [retryConfId]));
    }

    private sealed class InlineOkRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) =>
            Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "ok", [], []));
    }
}
