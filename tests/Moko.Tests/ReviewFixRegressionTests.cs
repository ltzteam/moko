using Avalonia;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Controls;
using Moko.Application;
using Moko.Desktop;
using Moko.Desktop.ViewModels;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Twitter;
using Xunit;

namespace Moko.Tests;

public sealed class ReviewFixRegressionTests
{
    [Fact]
    public async Task Commit_attempted_is_monotonic_and_post_commit_cancel_becomes_NeedsHuman()
    {
        using var fixture = new TestStore();
        var draft = fixture.Store.CreateDraft(fixture.Store.CreateSession("防重单调").Id, TestData.Content("标题", "正文"), PlatformIds.Xiaohongshu);
        var conf = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        fixture.Store.BindPublishTarget(conf.Id, new PublishTarget("fp", "账号", "acc"));
        var task = fixture.Store.ConfirmPublish(conf.Id, draft.Revision, "fp");
        fixture.Store.UpdateRunningPublishTask(task.Id, "{\"step\":\"confirm\"}", "提交中", true, []);

        // 即使上层误传 commitAttempted=false，存储层也绝不把 1 覆盖回 0
        fixture.Store.CompletePublish(new PublishCompletion(task.Id, PublishRunStatus.Cancelled, "{}", "误传0", false, []));
        Assert.True(fixture.Store.GetPublishTask(task.Id)!.CommitAttempted);

        // 运行中上报 committing 后抛取消异常：任务必须进入 NeedsHuman 且重试需人工确认
        var draft2 = fixture.Store.CreateDraft(fixture.Store.CreateSession("提交后取消").Id, TestData.Content("标题2", "正文2"), PlatformIds.Xiaohongshu);
        var runner = new CommitThenCancelRunner();
        var service = new PublishService(fixture.Store, runner);
        var preflight = new SimplePreflightImpl();
        service.SetPreflight(preflight);
        var batch = service.PrepareBatch(draft2.CreationId, [draft2.Id]);
        await service.CheckTargetAsync(batch.Confirmations[0].Id, CancellationToken.None);
        await service.ConfirmBatchAsync(batch.Batch.Id, batch.Confirmations.Select(c => c.Id).ToArray());

        for (var i = 0; i < 200; i++)
        {
            var t = fixture.Store.GetPublishTaskByBatchFirst(batch.Batch.Id);
            if (t is { Status: PublishRunStatus.NeedsHuman or PublishRunStatus.Cancelled or PublishRunStatus.Failed }) break;
            await Task.Delay(20);
        }
        var finalTask = fixture.Store.ListPublishTasksByBatch(batch.Batch.Id).Single();
        Assert.Equal(PublishRunStatus.NeedsHuman, finalTask.Status);
        Assert.True(finalTask.CommitAttempted);

        var retryBatch = service.PrepareBatch(draft2.CreationId, [draft2.Id]);
        await service.CheckTargetAsync(retryBatch.Confirmations[0].Id, CancellationToken.None);
        await Assert.ThrowsAsync<PublishConfirmationException>(() => service.ConfirmBatchAsync(retryBatch.Batch.Id, retryBatch.Confirmations.Select(c => c.Id).ToArray()));
    }

    [AvaloniaFact]
    public async Task Batch_conflict_refresh_keeps_one_batch_id_and_recovers()
    {
        using var fixture = new TestStore();
        var publish = new PublishService(fixture.Store, new InlineOkRunner2());
        publish.SetPreflight(new SimplePreflightImpl());
        var interactions = new FakeInteractions();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, interactions);

        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        var imgPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        File.WriteAllBytes(imgPath, png);
        var imgId = fixture.Store.RegisterAsset(imgPath, "a.png", "image/png", png.Length).Id;
        var session = fixture.Store.CreateSession("冲突刷新");
        var xhs = fixture.Creations.Create(session.Id, new DraftContent("标题", "正文", [], [imgId]), PlatformIds.Xiaohongshu);
        var tw = fixture.Store.CreateVariant(xhs.CreationId, new DraftContent("", "推文", [], []), PlatformIds.Twitter);

        await workspace.OpenDraftFromHistoryAsync(xhs.Id);
        await workspace.OpenPublishCommand.ExecuteAsync(null);
        var node = workspace.PublishNode!;
        await node.CheckAllTargetsCommand.ExecuteAsync(null);
        Assert.True(node.CanConfirm);
        var oldBatchId = fixture.Store.GetPublishConfirmation(node.Items[0].Confirmation!.Id)!.BatchId;

        // 外部修改其中一个草稿造成 revision 冲突
        var currentTw = fixture.Store.GetDraft(tw.Id)!;
        fixture.Creations.UpdateManually(tw.Id, currentTw.Revision, currentTw.Content with { Body = "外部改过的推文" });

        await node.ConfirmCommand.ExecuteAsync(null);
        Assert.False(node.CanConfirm);

        await node.RefreshBatchSnapshotsCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        var batchIds = node.Items.Where(i => i.Confirmation is not null).Select(i => i.Confirmation!.BatchId).Distinct().ToList();
        Assert.Single(batchIds);
        Assert.NotNull(batchIds[0]);
        Assert.NotEqual(oldBatchId, batchIds[0]);

        await node.CheckAllTargetsCommand.ExecuteAsync(null);
        Assert.True(node.CanConfirm, node.Error);
        await node.ConfirmCommand.ExecuteAsync(null);
        for (var i = 0; i < 200 && node.Busy; i++) await Task.Delay(20);
        Assert.Equal(2, fixture.Store.ListPublishTasksByBatch(batchIds[0]!.Value).Count);
        Assert.All(fixture.Store.ListPublishTasksByBatch(batchIds[0]!.Value), t => Assert.Equal(PublishRunStatus.Submitted, t.Status));
    }

    [AvaloniaFact]
    public async Task Canvas_renders_sync_adapt_buttons_without_overlap_and_N1_modal_shows_gates()
    {
        using var fixture = new TestStore();
        var publish = new PublishService(fixture.Store, new InlineOkRunner2());
        publish.SetPreflight(new SimplePreflightImpl());
        var interactions = new FakeInteractions();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, interactions);
        var main = new MainViewModel(workspace, new PublishHistoryViewModel(fixture.Store, publish, interactions),
            new SettingsViewModel(new Moko.Infrastructure.KeychainSecretStore(), new NullTransport2(), interactions),
            new DiagnosticsViewModel(new SerialRunner(), new NullExecutor2(), interactions));
        var window = new MainWindow { DataContext = main, Width = 1440, Height = 960 };

        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        var imgPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        File.WriteAllBytes(imgPath, png);
        var imgId = fixture.Store.RegisterAsset(imgPath, "a.png", "image/png", png.Length).Id;
        var session = fixture.Store.CreateSession("画布按钮");
        var xhs = fixture.Creations.Create(session.Id, new DraftContent("标题", "正文", [], [imgId]), PlatformIds.Xiaohongshu);
        var tw = fixture.Store.CreateVariant(xhs.CreationId, new DraftContent("", "推文", [], []), PlatformIds.Twitter);

        window.Show();
        await workspace.OpenDraftFromHistoryAsync(xhs.Id);
        await workspace.SelectVariantCommand.ExecuteAsync(tw.Id);
        await workspace.OpenSyncPanelCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        var syncBtn = window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => Equals(b.Content, "同步主稿到…") && b.IsEffectivelyVisible);
        var adaptBtn = window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => Equals(b.Content, "AI 改写适配到此平台") && b.IsEffectivelyVisible);
        Assert.NotNull(syncBtn);
        Assert.NotNull(adaptBtn);

        // 同步面板打开时不得与下方编辑/预览切换栏重叠
        var switchBtn = window.GetVisualDescendants().OfType<Button>().First(b => Equals(b.Content, workspace.EditTabLabel) && b.IsEffectivelyVisible);
        var syncBorder = Assert.Single(window.GetVisualDescendants().OfType<Border>(), b => b.Name == "SyncPanelBorder");
        var bottomOfPanel = syncBorder.TranslatePoint(new Avalonia.Point(0, syncBorder.Bounds.Height), window)!.Value.Y;
        var topOfSwitch = switchBtn.TranslatePoint(new Avalonia.Point(0, 0), window)!.Value.Y;
        Assert.True(bottomOfPanel <= topOfSwitch + 1, $"同步面板底部 {bottomOfPanel} 覆盖了切换栏顶部 {topOfSwitch}");

        // N=1 带 commit_attempted 的重试：HumanVerified 勾选框在界面上真实渲染可操作
        var oldConf = fixture.Store.PreparePublish(tw.Id, fixture.Store.GetDraft(tw.Id)!.Revision);
        fixture.Store.BindPublishTarget(oldConf.Id, new PublishTarget("fp", "账号", "acc"));
        var oldTask = fixture.Store.ConfirmPublish(oldConf.Id, fixture.Store.GetDraft(tw.Id)!.Revision, "fp");
        fixture.Store.CompletePublish(new PublishCompletion(oldTask.Id, PublishRunStatus.Failed, "{}", "提交超时", true, []));

        // 单独构造 N=1 弹窗测试勾选框渲染
        var singleConf = publish.Prepare(tw.Id, fixture.Store.GetDraft(tw.Id)!.Revision);
        var node = new PublishNodeViewModel(publish, fixture.Store, fixture.Store.GetDraft(tw.Id)!, singleConf, interactions: interactions);
        await node.CheckTargetCommand.ExecuteAsync(null);
        var singleView = new Moko.Desktop.Views.PublishNodeView { DataContext = node };
        var singleWindow = new Window { Content = singleView, Width = 560, Height = 700 };
        singleWindow.Show();
        Dispatcher.UIThread.RunJobs();
        singleWindow.UpdateLayout();

        Assert.False(node.CanConfirm);
        var checkbox = singleWindow.GetVisualDescendants().OfType<CheckBox>().FirstOrDefault(c => Equals(c.Content, node.Items[0].HumanVerificationText) && c.IsEffectivelyVisible);
        Assert.NotNull(checkbox);
        checkbox!.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(node.Items[0].HumanVerified);
        Assert.True(node.CanConfirm);

        // N=1 下「核对全部平台账号」入口可见
        Assert.NotNull(singleWindow.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => Equals(b.Content, "核对全部平台账号") && b.IsEffectivelyVisible));
        Assert.NotNull(singleWindow.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => Equals(b.Content, "查看发布记录") && b.IsEffectivelyVisible));

        singleWindow.Close();
        window.Close();
        workspace.Dispose();
    }

    [Fact]
    public async Task Sync_baseline_and_upsert_expected_revision_guard()
    {
        using var fixture = new TestStore();
        var ids = Enumerable.Range(0, 5).Select(i =>
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
            File.WriteAllBytes(path, [1, 2, 3]);
            return fixture.Store.RegisterAsset(path, $"i{i}.png", "image/png", 3).Id;
        }).ToArray();
        var source = fixture.Store.CreateDraft(fixture.Store.CreateSession("基线").Id, new DraftContent("标题", string.Concat(Enumerable.Repeat("正文", 200)), ["日常 cafe"], ids), PlatformIds.Xiaohongshu);
        var derived = fixture.Store.DeriveDraft(source.Id, PlatformIds.Twitter);

        // 派生即发生话题清理和选图，不能误判为“目标独立修改”
        var p0 = fixture.Creations.PreviewSync(source.Id, derived.Id);
        Assert.False(p0.TargetHasIndependentEdits);

        // AdaptedContent 同步后目标与基线一致 → 无独立修改
        var adapted = fixture.Creations.ApplySync(source.Id, derived.Id, derived.Revision, VariantSyncMode.AdaptedContent, derived.Content with { Body = "短推文" });
        var p1 = fixture.Creations.PreviewSync(source.Id, adapted.Id);
        Assert.False(p1.TargetHasIndependentEdits);

        // upsert 带过期 expected_revision 拒绝更新
        var tools = new CreativeTools(fixture.Store, fixture.Creations, source.SessionId, new HashSet<Guid>(ids));
        var json = await tools.ExecuteAsync(new ModelToolCall("u", "upsert_platform_variant", new JsonObject
        {
            ["target_platform"] = "twitter",
            ["body"] = "并发错误写入",
            ["expected_revision"] = 1,
        }), CancellationToken.None);
        Assert.False(JsonDocument.Parse(json).RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("短推文", fixture.Store.GetDraft(derived.Id)!.Content.Body);
    }

    [Fact]
    public async Task URL_extraction_ignores_unrelated_links_and_batch_confirm_requires_target()
    {
        var adapter = new TwitterAdapter();
        var browser = new TwitterAdapterTests.SimulatedTwitterBrowser { Toast = "Your post was sent. View" };
        var state = adapter.InitialState(new PublishDraft("1", "twitter", 1, 1, "", "正文", [], [], new JsonObject { ["editor_url"] = browser.Url, ["account_id"] = browser.Account })) with { Step = "confirm" };
        state.Data["account_handle"] = browser.Account;
        var obs = browser.Observe();
        obs.Elements.Add(new ElementSnapshot { Key = "timeline.other", Role = "link", Bounds = new Moko.Publishing.Rect(0, 0, 100, 30), Visible = true, Attributes = new Dictionary<string, string> { ["href"] = "/someone_else/status/999999999999999999" } });
        var decision = adapter.Next(state, obs);
        Assert.Equal(DecisionType.Succeeded, decision.Type);
        Assert.False(decision.State.Data.ContainsKey("published_url"), "不得把他人推文链接当作本次发布结果");

        // 未核对账号直接调 ConfirmBatchAsync 拒绝
        using var fixture = new TestStore();
        var draft = fixture.Store.CreateDraft(fixture.Store.CreateSession("未核对").Id, TestData.Content("标题", "正文"), PlatformIds.Xiaohongshu);
        var batch = fixture.Store.PrepareBatch(draft.CreationId, [draft.Id]);
        var service = new PublishService(fixture.Store, new InlineOkRunner2());
        await Assert.ThrowsAsync<PublishConfirmationException>(() => service.ConfirmBatchAsync(batch.Batch.Id, batch.Confirmations.Select(c => c.Id).ToArray()));
        Assert.Equal(DraftStatus.Draft, fixture.Store.GetDraft(draft.Id)!.Status);
    }

    private static PublishDraft DraftXhs() => new("1", "xiaohongshu", 1, 1, "标题", "正文", [], [], []);

    private sealed class CommitThenCancelRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => throw new NotSupportedException();
        public async Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken, IProgress<PublishTaskProgress>? progress)
        {
            progress?.Report(new PublishTaskProgress("committing", "{\"step\":\"confirm\"}", "提交中", true, []));
            await Task.Yield();
            throw new OperationCanceledException("模拟提交后超时/取消");
        }
    }

    private sealed class InlineOkRunner2 : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) =>
            Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "ok", [], []));
    }

    private sealed class SimplePreflightImpl : IPublishTargetPreflight
    {
        public Task<PublishTarget> CheckAsync(CreationDraft draft, CancellationToken cancellationToken) =>
            Task.FromResult(new PublishTarget("fp:" + draft.PlatformId, "账号", "acc"));
    }

    private sealed class NullTransport2 : IObservationTransport
    {
        public bool IsConnected => false;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NullExecutor2 : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}

internal static class ReviewTestStoreExtensions
{
    public static PublishTask? GetPublishTaskByBatchFirst(this IMokoStore store, Guid batchId) =>
        store.ListPublishTasksByBatch(batchId).FirstOrDefault();
}
