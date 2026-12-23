using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moko.Application;
using Moko.Desktop;
using Moko.Desktop.ViewModels;
using Moko.Domain;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class BatchSafetyUiTests
{
    [AvaloniaFact]
    public async Task Check_all_targets_button_and_cancel_remaining_with_confirmation_work_in_modal()
    {
        using var fixture = new TestStore();
        var runner = new CancelAwareRunner();
        var interactions = new FakeInteractions();
        var publish = new PublishService(fixture.Store, runner);
        publish.SetPreflight(new SimplePreflight());
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, interactions);
        var history = new PublishHistoryViewModel(fixture.Store, publish, interactions);
        var main = new MainViewModel(workspace, history,
            new SettingsViewModel(new Moko.Infrastructure.KeychainSecretStore(), new NullTransport(), interactions),
            new DiagnosticsViewModel(new SerialRunner(), new NullExecutor(), interactions));
        var window = new MainWindow { DataContext = main, Width = 1280, Height = 860 };

        var session = fixture.Store.CreateSession("取消 UI");
        var xhs = fixture.Creations.Create(session.Id, new DraftContent("标题", "正文", [], []), PlatformIds.Xiaohongshu);
        var tw = fixture.Store.CreateVariant(xhs.CreationId, new DraftContent("", "推文", [], []), PlatformIds.Twitter);

        window.Show();
        await workspace.OpenDraftFromHistoryAsync(xhs.Id);
        await workspace.OpenPublishCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        var allTargetsBtn = window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => Equals(b.Content, "核对全部平台账号") && b.IsEffectivelyVisible);
        Assert.NotNull(allTargetsBtn);

        var node = workspace.PublishNode!;
        await node.CheckAllTargetsCommand.ExecuteAsync(null);
        Assert.All(node.Items, i => Assert.True(i.TargetConfirmed));
        Assert.True(node.CanConfirm);

        await node.ConfirmCommand.ExecuteAsync(null);
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(node.Busy);

        // 取消前弹确认；若用户拒绝则不取消
        interactions.ConfirmationResult = false;
        await node.CancelRemainingCommand.ExecuteAsync(null);
        Assert.True(node.Busy);

        interactions.ConfirmationResult = true;
        await node.CancelRemainingCommand.ExecuteAsync(null);
        for (var i = 0; i < 200 && node.Busy; i++) await Task.Delay(20);
        Dispatcher.UIThread.RunJobs();

        Assert.False(node.Busy);
        Assert.Equal(1, runner.Calls); // Twitter 未执行
        Assert.Equal(DraftStatus.Draft, fixture.Store.GetDraft(tw.Id)!.Status);
        Assert.Equal("已取消", node.Items.Single(i => i.DraftId == tw.Id).ItemStatus);

        window.Close();
        workspace.Dispose();
    }

    [AvaloniaFact]
    public async Task History_retry_unsuccessful_opens_only_retryable_variants_with_human_verification_gate()
    {
        using var fixture = new TestStore();
        var runner = new ImmediateOkRunner();
        var interactions = new FakeInteractions();
        var publish = new PublishService(fixture.Store, runner);
        publish.SetPreflight(new SimplePreflight());
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, interactions);
        var history = new PublishHistoryViewModel(fixture.Store, publish, interactions);
        var main = new MainViewModel(workspace, history,
            new SettingsViewModel(new Moko.Infrastructure.KeychainSecretStore(), new NullTransport(), interactions),
            new DiagnosticsViewModel(new SerialRunner(), new NullExecutor(), interactions));
        var window = new MainWindow { DataContext = main, Width = 1280, Height = 860 };

        var session = fixture.Store.CreateSession("重试批次");
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        var imgPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        File.WriteAllBytes(imgPath, png);
        var imgId = fixture.Store.RegisterAsset(imgPath, "a.png", "image/png", png.Length).Id;
        var xhs = fixture.Creations.Create(session.Id, new DraftContent("标题", "正文", [], [imgId]), PlatformIds.Xiaohongshu);
        var tw = fixture.Store.CreateVariant(xhs.CreationId, new DraftContent("", "已发出的推文", [], []), PlatformIds.Twitter);
        fixture.Store.SetDraftStatus(tw.Id, DraftStatus.Submitted);

        // XHS 上次任务 commit_attempted=1 失败
        var oldConf = fixture.Store.PreparePublish(xhs.Id, xhs.Revision);
        fixture.Store.BindPublishTarget(oldConf.Id, new PublishTarget("fp:x", "小红书账号", "xacc"));
        var oldTask = fixture.Store.ConfirmPublish(oldConf.Id, xhs.Revision, "fp:x");
        fixture.Store.CompletePublish(new PublishCompletion(oldTask.Id, PublishRunStatus.Failed, "{}", "提交后超时", true, []));

        window.Show();
        main.NavigateCommand.Execute(AppPage.Publish);
        Dispatcher.UIThread.RunJobs();
        history.RefreshCommand.Execute(null);
        history.SelectedTask = Assert.Single(history.Tasks, t => t.Task.Id == oldTask.Id);

        await history.RetryUnsuccessfulBatchCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.True(main.IsCreative);
        var node = Assert.IsType<PublishNodeViewModel>(workspace.PublishNode);
        Assert.Single(node.Items);
        Assert.Equal(xhs.Id, node.Items[0].DraftId);
        var item = node.Items[0];
        Assert.True(item.RequiresHumanVerification);
        Assert.False(item.HumanVerified);

        await item.CheckTargetCommand.ExecuteAsync(null);
        Assert.False(node.CanConfirm); // 未勾人工确认不能发

        item.HumanVerified = true;
        Assert.True(node.CanConfirm);

        await node.ConfirmCommand.ExecuteAsync(null);
        for (var i = 0; i < 200 && fixture.Store.GetDraft(xhs.Id)!.Status != DraftStatus.Submitted; i++) await Task.Delay(20);
        Assert.Equal(DraftStatus.Submitted, fixture.Store.GetDraft(xhs.Id)!.Status);

        window.Close();
        workspace.Dispose();
    }

    private sealed class CancelAwareRunner : IPublishTaskRunner
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            Started.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                return new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "ok", [], []);
            }
            catch (OperationCanceledException)
            {
                return new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Cancelled, AdapterState.Create("cancelled"), "已取消", [], []);
            }
        }
    }

    private sealed class ImmediateOkRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) =>
            Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "ok", [], []));
    }

    private sealed class SimplePreflight : IPublishTargetPreflight
    {
        public Task<PublishTarget> CheckAsync(CreationDraft draft, CancellationToken cancellationToken) =>
            Task.FromResult(new PublishTarget("fp:" + draft.PlatformId, "账号", "acc"));
    }

    private sealed class NullTransport : IObservationTransport
    {
        public bool IsConnected => false;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NullExecutor : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
