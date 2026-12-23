using Moko.Application;
using Moko.Domain;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class BatchPublishServiceTests
{
    [Fact]
    public async Task Batch_executes_children_strictly_sequentially_in_ordinal_order()
    {
        using var fixture = new TestStore();
        var (xhs, tw) = SeedTwoVariants(fixture);
        var runner = new ScriptedRunner((task, _) => Task.FromResult(OkResult(task)), gated: true);
        var service = new PublishService(fixture.Store, runner);
        service.SetPreflight(new StubPreflight());

        var prepared = service.PrepareBatch(xhs.CreationId, [xhs.Id, tw.Id]);
        foreach (var c in prepared.Confirmations) await service.CheckTargetAsync(c.Id, CancellationToken.None);

        var accepted = await service.ConfirmBatchAsync(prepared.Batch.Id, prepared.Confirmations.Select(c => c.Id).ToArray());
        Assert.Equal(2, accepted.Count);
        Assert.Equal([1, 2], accepted.Select(t => t.BatchOrdinal).ToArray());

        await runner.WaitForStartCountAsync(1);
        await Task.Delay(50);
        Assert.Single(runner.StartedOrdinals); // 第 2 个尚未启动
        Assert.Equal(1, runner.PeakConcurrency);

        runner.ReleaseGate(0);
        await WaitUntilAsync(() => fixture.Store.GetPublishBatch(prepared.Batch.Id)!.Status == PublishBatchStatus.Completed);

        Assert.Equal([1, 2], runner.StartedOrdinals.ToArray());
        Assert.Equal(1, runner.PeakConcurrency);
        Assert.Equal(2, fixture.Store.GetPublishBatch(prepared.Batch.Id)!.SucceededCount);
        Assert.Equal(DraftStatus.Submitted, fixture.Store.GetDraft(xhs.Id)!.Status);
        Assert.Equal(DraftStatus.Submitted, fixture.Store.GetDraft(tw.Id)!.Status);
    }

    [Fact]
    public async Task Batch_partial_failure_locks_only_succeeded_variant_and_keeps_failed_editable()
    {
        using var fixture = new TestStore();
        var (xhs, tw) = SeedTwoVariants(fixture);
        var runner = new ScriptedRunner((task, _) => Task.FromResult(
            task.PlatformId == PlatformIds.Xiaohongshu ? OkResult(task) : FailResult(task)));
        var service = new PublishService(fixture.Store, runner);
        service.SetPreflight(new StubPreflight());

        var prepared = service.PrepareBatch(xhs.CreationId, [tw.Id, xhs.Id]); // 故意调换顺序验证按确认顺序执行
        foreach (var c in prepared.Confirmations) await service.CheckTargetAsync(c.Id, CancellationToken.None);
        await service.ConfirmBatchAsync(prepared.Batch.Id, prepared.Confirmations.Select(c => c.Id).ToArray());

        await WaitUntilAsync(() =>
        {
            var status = fixture.Store.GetPublishBatch(prepared.Batch.Id)!.Status;
            return status is PublishBatchStatus.Completed or PublishBatchStatus.PartiallyCompleted or PublishBatchStatus.Failed;
        });

        Assert.Equal(PlatformIds.Twitter, fixture.Store.ListPublishTasksByBatch(prepared.Batch.Id)[0].PlatformId);
        Assert.Equal(DraftStatus.Draft, fixture.Store.GetDraft(tw.Id)!.Status);
        Assert.Equal(DraftStatus.Submitted, fixture.Store.GetDraft(xhs.Id)!.Status);

        var batch = fixture.Store.GetPublishBatch(prepared.Batch.Id)!;
        Assert.Equal(PublishBatchStatus.PartiallyCompleted, batch.Status);
        Assert.Equal(1, batch.SucceededCount);

        // 失败的平台版本仍可编辑；已提交的小红书仍锁定
        fixture.Creations.UpdateManually(tw.Id, fixture.Store.GetDraft(tw.Id)!.Revision, tw.Content with { Body = "失败后修改的推文" });
        Assert.Equal(DraftStatus.Submitted, fixture.Store.GetDraft(xhs.Id)!.Status);
    }

    [Fact]
    public async Task Repeat_batch_confirm_is_rejected_without_duplicate_runner_calls_and_single_prepare_uses_batch_engine()
    {
        using var fixture = new TestStore();
        var (xhs, tw) = SeedTwoVariants(fixture);
        var runner = new ScriptedRunner((task, _) => Task.FromResult(OkResult(task)));
        var service = new PublishService(fixture.Store, runner);
        service.SetPreflight(new StubPreflight());

        var prepared = service.PrepareBatch(xhs.CreationId, [xhs.Id, tw.Id]);
        foreach (var c in prepared.Confirmations) await service.CheckTargetAsync(c.Id, CancellationToken.None);
        await service.ConfirmBatchAsync(prepared.Batch.Id, prepared.Confirmations.Select(c => c.Id).ToArray());

        await Assert.ThrowsAsync<PublishConfirmationException>(() => service.ConfirmBatchAsync(prepared.Batch.Id, prepared.Confirmations.Select(c => c.Id).ToArray()));
        await WaitUntilAsync(() => fixture.Store.GetPublishBatch(prepared.Batch.Id)!.Status == PublishBatchStatus.Completed);
        Assert.Equal(2, runner.CallCount);

        // 单平台 Prepare 也生成批次确认并走批次引擎（N=1）
        var fresh = fixture.Creations.Create(fixture.Store.CreateSession("单平台").Id, TestData.Content("单发标题", "单发正文") with { AssetIds = [] }, PlatformIds.Twitter);
        var singleConf = service.Prepare(fresh.Id, fresh.Revision);
        Assert.NotNull(singleConf.BatchId);
        await service.CheckTargetAsync(singleConf.Id, CancellationToken.None);
        var singleTask = await service.ConfirmAsync(singleConf.Id);
        Assert.NotNull(singleTask.BatchId);
        await WaitUntilAsync(() => fixture.Store.GetPublishBatch(singleConf.BatchId!.Value)!.Status == PublishBatchStatus.Completed);
        Assert.Equal(DraftStatus.Submitted, fixture.Store.GetDraft(fresh.Id)!.Status);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200; i++)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        Assert.True(condition(), "等待条件超时");
    }

    private static (CreationDraft, CreationDraft) SeedTwoVariants(TestStore fixture)
    {
        var session = fixture.Store.CreateSession("批次服务");
        var xhs = fixture.Creations.Create(session.Id, TestData.Content("标题", "正文"), PlatformIds.Xiaohongshu);
        var tw = fixture.Store.CreateVariant(xhs.CreationId, TestData.Content("", "推文"), PlatformIds.Twitter);
        return (xhs, tw);
    }

    private static PublishTaskResult OkResult(PublishTask task) =>
        new(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "ok", [], []);

    private static PublishTaskResult FailResult(PublishTask task) =>
        new(task.Id, task.PlatformId, PublishTaskStatus.Failed, AdapterState.Create("fail"), "模拟发布失败", [], []);

    private sealed class StubPreflight : IPublishTargetPreflight
    {
        public Task<PublishTarget> CheckAsync(CreationDraft draft, CancellationToken cancellationToken) =>
            Task.FromResult(new PublishTarget("test:" + draft.PlatformId, "账号-" + draft.PlatformId, "acc1"));
    }

    private sealed class ScriptedRunner(Func<PublishTask, int, Task<PublishTaskResult>> script, bool gated = false) : IPublishTaskRunner
    {
        private readonly TaskCompletionSource[] _gates = [new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)];
        private readonly TaskCompletionSource _firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        private int _active;
        private readonly object _sync = new();

        public List<int> StartedOrdinals { get; } = [];
        public int PeakConcurrency { get; private set; }
        public int CallCount => Volatile.Read(ref _calls);

        public async Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken)
        {
            var index = Interlocked.Increment(ref _calls) - 1;
            lock (_sync)
            {
                StartedOrdinals.Add(task.BatchOrdinal);
                _active++;
                PeakConcurrency = Math.Max(PeakConcurrency, _active);
            }
            if (index == 0) _firstStarted.TrySetResult();

            try
            {
                var tcsIndex = index;
                if (gated && tcsIndex == 0) await _gates[tcsIndex].Task.WaitAsync(cancellationToken);
                return await script(task, index);
            }
            finally
            {
                lock (_sync) _active--;
            }
        }

        public async Task WaitForStartCountAsync(int count)
        {
            for (var i = 0; i < 200; i++)
            {
                lock (_sync) { if (StartedOrdinals.Count >= count) return; }
                await Task.Delay(10);
            }
            Assert.Fail("等待任务启动超时");
        }

        public void ReleaseGate(int index) => _gates[index].TrySetResult();
    }
}
