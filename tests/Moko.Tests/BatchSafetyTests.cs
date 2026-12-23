using Moko.Application;
using Moko.Desktop.Services;
using Moko.Domain;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class BatchSafetyTests
{
    [Fact]
    public async Task Preflight_waits_until_running_batch_task_finishes()
    {
        using var fixture = new TestStore();
        var (xhs, tw) = SeedTwo(fixture);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new DelegateRunner(async (task, ct) =>
        {
            if (task.PlatformId == PlatformIds.Xiaohongshu)
            {
                firstStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(ct);
            }
            return Ok(task);
        });
        var service = new PublishService(fixture.Store, runner);
        var preflight = new CountingPreflight();
        service.SetPreflight(preflight);

        var batch = service.PrepareBatch(xhs.CreationId, [xhs.Id, tw.Id]);
        foreach (var c in batch.Confirmations) await service.CheckTargetAsync(c.Id, CancellationToken.None);
        var beforeCalls = preflight.Calls; // 2 次预检已做

        await service.ConfirmBatchAsync(batch.Batch.Id, batch.Confirmations.Select(c => c.Id).ToArray());
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // 运行中尝试核对另一个新的待确认单
        var otherSession = fixture.Store.CreateSession("另一个待核对");
        var otherDraft = fixture.Store.CreateDraft(otherSession.Id, TestData.Content("核对用标题", "核对用正文"), PlatformIds.Xiaohongshu);
        var extraConf = fixture.Store.PreparePublish(otherDraft.Id, otherDraft.Revision);

        var checkTask = service.CheckTargetAsync(extraConf.Id, CancellationToken.None);
        await Task.Delay(100);
        Assert.False(checkTask.IsCompleted); // 预检被互斥门拦住
        Assert.Equal(beforeCalls, preflight.Calls);

        releaseFirst.TrySetResult();
        var checkedTarget = await checkTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(checkedTarget.Target.IsConfirmed);
        Assert.Equal(beforeCalls + 1, preflight.Calls);
    }

    [Fact]
    public async Task Browser_preflight_polls_until_account_ready_and_times_out_with_clear_message()
    {
        var profile = new ElementSnapshot { Key = "twitter.profile_link", Bounds = new Rect(0, 0, 100, 30), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["href"] = "/ready_user" } };
        var calls = 0;
        var transport = new ScriptedTransport(q =>
        {
            calls++;
            if (calls < 3) return new Observation { Url = "https://x.com/home" };
            return new Observation { Url = "https://x.com/home", Elements = [profile] };
        });
        var input = new StubInput();
        var preflight = new BrowserPublishTargetPreflight(transport, input, readyTimeout: TimeSpan.FromSeconds(3), pollInterval: TimeSpan.FromMilliseconds(10));

        using var fixture = new TestStore();
        var draft = fixture.Store.CreateDraft(fixture.Store.CreateSession("推").Id, TestData.Content("", "推文"), PlatformIds.Twitter);
        var target = await preflight.CheckAsync(draft, CancellationToken.None);
        Assert.Equal("ready_user", target.AccountId);
        Assert.True(calls >= 3);

        // 一直无账号 → 超时抛明确原因
        var neverReady = new BrowserPublishTargetPreflight(new ScriptedTransport(q => new Observation { Url = "https://x.com/home" }), new StubInput(), readyTimeout: TimeSpan.FromMilliseconds(150), pollInterval: TimeSpan.FromMilliseconds(20));
        var ex = await Assert.ThrowsAsync<PublishConfirmationException>(() => neverReady.CheckAsync(draft, CancellationToken.None));
        Assert.Contains("超时", ex.Message);

        // 错误标签页 URL 不匹配时不误绑
        var wrongPage = new BrowserPublishTargetPreflight(new ScriptedTransport(q => new Observation { Url = "https://www.bing.com/", Elements = [profile] }), new StubInput(), readyTimeout: TimeSpan.FromMilliseconds(150), pollInterval: TimeSpan.FromMilliseconds(20));
        await Assert.ThrowsAsync<PublishConfirmationException>(() => wrongPage.CheckAsync(draft, CancellationToken.None));
    }

    [Fact]
    public async Task CheckBatchTargets_runs_sequentially_and_continues_after_one_failure()
    {
        using var fixture = new TestStore();
        var (xhs, tw) = SeedTwo(fixture);
        var active = 0;
        var maxActive = 0;
        var service = new PublishService(fixture.Store, new DelegateRunner((t, _) => Task.FromResult(Ok(t))));
        service.SetPreflight(new DelegatePreflight(async (draft, ct) =>
        {
            var now = Interlocked.Increment(ref active);
            maxActive = Math.Max(maxActive, now);
            try
            {
                await Task.Delay(30, ct);
                if (draft.PlatformId == PlatformIds.Twitter) throw new PublishConfirmationException("Twitter 未登录");
                return new PublishTarget("fp:" + draft.PlatformId, "小红书账号A", "xhs_acc");
            }
            finally { Interlocked.Decrement(ref active); }
        }));

        var prepared = service.PrepareBatch(xhs.CreationId, [xhs.Id, tw.Id]);
        var ids = prepared.Confirmations.Select(c => c.Id).ToArray();
        var results = await service.CheckBatchTargetsAsync(ids, CancellationToken.None);

        Assert.Equal(2, results.Count);
        Assert.True(results.Single(r => r.ConfirmationId == ids[0]).Confirmed);
        Assert.False(results.Single(r => r.ConfirmationId == ids[1]).Confirmed);
        Assert.Contains("未登录", results.Single(r => r.ConfirmationId == ids[1]).Error);
        Assert.Equal(1, maxActive);
        Assert.True(fixture.Store.GetPublishConfirmation(ids[0])!.Target.IsConfirmed);
        Assert.False(fixture.Store.GetPublishConfirmation(ids[1])!.Target.IsConfirmed);
    }

    [Fact]
    public async Task CancelBatch_cancels_running_token_and_never_starts_remaining_tasks()
    {
        using var fixture = new TestStore();
        var (xhs, tw) = SeedTwo(fixture);
        var runner = new DelegateRunner(async (task, ct) =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return Ok(task);
            }
            catch (OperationCanceledException)
            {
                return new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Cancelled, AdapterState.Create("cancelled"), "已取消", [], []);
            }
        });
        var service = new PublishService(fixture.Store, runner);
        service.SetPreflight(new CountingPreflight());
        var prepared = service.PrepareBatch(xhs.CreationId, [xhs.Id, tw.Id]);
        foreach (var c in prepared.Confirmations) await service.CheckTargetAsync(c.Id, CancellationToken.None);

        await service.ConfirmBatchAsync(prepared.Batch.Id, prepared.Confirmations.Select(c => c.Id).ToArray());
        await Task.Delay(80);
        await service.CancelBatchAsync(prepared.Batch.Id);

        await WaitUntilAsync(() =>
        {
            var s = fixture.Store.GetPublishBatch(prepared.Batch.Id)!.Status;
            return s is PublishBatchStatus.Cancelled or PublishBatchStatus.PartiallyCompleted;
        });

        Assert.Equal(1, runner.Calls); // Twitter 从未运行
        var twitterTask = fixture.Store.ListPublishTasksByBatch(prepared.Batch.Id).Single(t => t.PlatformId == PlatformIds.Twitter);
        Assert.Equal(PublishRunStatus.Cancelled, twitterTask.Status);
        Assert.Equal(DraftStatus.Draft, fixture.Store.GetDraft(tw.Id)!.Status);
        Assert.Equal(DraftStatus.Draft, fixture.Store.GetDraft(xhs.Id)!.Status);
    }

    [Fact]
    public async Task Retry_requires_explicit_human_verification_for_commit_attempted_tasks()
    {
        using var fixture = new TestStore();
        var (xhs, _) = SeedTwo(fixture);
        // 制造一次 CommitAttempted=true 但草稿恢复 Draft 的历史任务
        var oldConf = fixture.Store.PreparePublish(xhs.Id, xhs.Revision);
        fixture.Store.BindPublishTarget(oldConf.Id, new PublishTarget("fp", "账号", "acc"));
        var oldTask = fixture.Store.ConfirmPublish(oldConf.Id, xhs.Revision, "fp");
        fixture.Store.CompletePublish(new PublishCompletion(oldTask.Id, PublishRunStatus.Failed, "{}", "提交后超时", true, []));
        Assert.Equal(DraftStatus.Draft, fixture.Store.GetDraft(xhs.Id)!.Status);

        var runner = new DelegateRunner((t, _) => Task.FromResult(Ok(t)));
        var service = new PublishService(fixture.Store, runner);
        service.SetPreflight(new CountingPreflight());
        var batch = service.PrepareBatch(xhs.CreationId, [xhs.Id]);
        var confId = batch.Confirmations.Single().Id;
        await service.CheckTargetAsync(confId, CancellationToken.None);

        await Assert.ThrowsAsync<PublishConfirmationException>(() => service.ConfirmBatchAsync(batch.Batch.Id, [confId]));
        Assert.Equal(0, runner.Calls);
        Assert.Equal(PublishConfirmationStatus.Pending, fixture.Store.GetPublishConfirmation(confId)!.Status);

        // 显式传入人工确认 ID 集合后可执行
        var tasks = await service.ConfirmBatchAsync(batch.Batch.Id, [confId], humanVerifiedConfirmationIds: [confId]);
        Assert.Single(tasks);
        await WaitUntilAsync(() => fixture.Store.GetPublishBatch(batch.Batch.Id)!.Status == PublishBatchStatus.Completed);
        Assert.Equal(1, runner.Calls);
    }

    private static (CreationDraft, CreationDraft) SeedTwo(TestStore fixture)
    {
        var session = fixture.Store.CreateSession("安全测试");
        var xhs = fixture.Store.CreateDraft(session.Id, TestData.Content("标题", "正文"), PlatformIds.Xiaohongshu);
        var tw = fixture.Store.CreateVariant(xhs.CreationId, TestData.Content("", "推文"), PlatformIds.Twitter);
        return (xhs, tw);
    }

    private static PublishTaskResult Ok(PublishTask task) => new(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "ok", [], []);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200; i++)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        Assert.True(condition());
    }

    private sealed class DelegateRunner(Func<PublishTask, CancellationToken, Task<PublishTaskResult>> fn) : IPublishTaskRunner
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return fn(task, cancellationToken);
        }
    }

    private sealed class CountingPreflight : IPublishTargetPreflight
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task<PublishTarget> CheckAsync(CreationDraft draft, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new PublishTarget("fp:" + draft.PlatformId, "账号", "acc"));
        }
    }

    private sealed class DelegatePreflight(Func<CreationDraft, CancellationToken, Task<PublishTarget>> fn) : IPublishTargetPreflight
    {
        public Task<PublishTarget> CheckAsync(CreationDraft draft, CancellationToken cancellationToken) => fn(draft, cancellationToken);
    }

    private sealed class ScriptedTransport(Func<ObservationQuery, Observation> fn) : IObservationTransport
    {
        public bool IsConnected => true;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => Task.FromResult(fn(query));
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class StubInput : IInputController
    {
        public void ActivateChrome() { }
        public void EnsureChromeFrontmost() { }
        public void EnsureChromeTabActive(ulong tabId) { }
        public void ActivateChromeTab(ulong tabId) { }
        public void OpenUrl(string url) { }
        public void MoveTo(ScreenPoint point) { }
        public void Click(ScreenPoint point) { }
        public void ClickCurrent() { }
        public void TypeText(string text) { }
        public void KeyPress(string key) { }
        public void SelectAll() { }
        public void PasteText(string text) { }
        public void RestoreClipboardAfterPaste() { }
        public void Scroll(int deltaY) { }
        public void SelectFiles(IReadOnlyList<string> paths) { }
    }
}
