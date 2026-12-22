using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moko.Application;
using Moko.Desktop;
using Moko.Desktop.ViewModels;
using Moko.Desktop.Views;
using Moko.Domain;
using Moko.Infrastructure;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class ReviewRegressionTests
{
    private const string OnePixelPngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    [AvaloniaFact]
    public async Task Ai_inline_publish_node_is_visible_without_manual_modal()
    {
        using var fixture = new TestStore();
        var (workspace, main, _) = CreateShell(fixture, new FakeChatModel());
        var draft = SeedImageDraft(fixture);
        await workspace.OpenDraftFromHistoryAsync(draft.Id);

        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        workspace.PublishNode = new PublishNodeViewModel(new PublishService(fixture.Store, new StubRunner()), fixture.Store, draft, confirmation);
        workspace.HasPublishNode = true;

        Assert.False(workspace.ManualPublishOpen);
        Assert.True(workspace.HasInlinePublishNode);

        var window = new MainWindow { DataContext = main, Width = 1440, Height = 900 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var inlineCard = window.GetVisualDescendants().OfType<PublishNodeView>().FirstOrDefault(c => c.IsEffectivelyVisible);
        Assert.NotNull(inlineCard);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Empty_draft_hint_watermark_and_context_menu_present()
    {
        using var fixture = new TestStore();
        var draft = SeedImageDraft(fixture);
        var (workspace, main, _) = CreateShell(fixture, new FakeChatModel());
        await workspace.OpenDraftFromHistoryAsync(draft.Id);
        Assert.True(workspace.ShowEmptyDraftConversationHint);

        var window = new MainWindow { DataContext = main, Width = 1440, Height = 900 };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "这篇草稿还没有对话记录" && t.IsEffectivelyVisible);
        var composer = window.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Watermark?.Contains("⌘L") == true && t.IsEffectivelyVisible);
        Assert.NotNull(composer);
        var row = window.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("session-row"));
        Assert.NotNull(row.ContextFlyout);
        window.Close();

        var second = fixture.Store.CreateSession("另一个会话");
        await workspace.SelectSessionCommand.ExecuteAsync(second.Id);
        fixture.Store.AppendMessage(draft.SessionId, ChatRole.User, "加一句话", "{}", MessageStatus.Complete);
        // Open the draft session again to reload from store.
        await workspace.OpenDraftFromHistoryAsync(draft.Id);
        Assert.False(workspace.ShowEmptyDraftConversationHint);
    }

    [AvaloniaFact]
    public async Task Stale_confirmation_after_external_edit_recovers_and_can_recheck()
    {
        using var fixture = new TestStore();
        var (workspace, _, publish) = CreateShell(fixture, new FakeChatModel());
        publish.SetPreflight(new SimplePreflight());
        var draft = SeedImageDraft(fixture);
        await workspace.OpenDraftFromHistoryAsync(draft.Id);
        await workspace.OpenPublishCommand.ExecuteAsync(null);
        var node = workspace.PublishNode!;
        await node.CheckTargetCommand.ExecuteAsync(null);
        Assert.True(node.CanConfirm);
        var oldConfirmationId = node.ConfirmationId;

        // External draft edit expires pending confirmation in SQLite.
        fixture.Creations.UpdateManually(draft.Id, draft.Revision, TestData.Content("外部修改后的新标题", "外部修改正文") with { AssetIds = draft.Content.AssetIds });

        await node.ConfirmCommand.ExecuteAsync(null);

        Assert.NotEqual(oldConfirmationId, node.ConfirmationId);
        Assert.False(node.TargetConfirmed);
        Assert.False(node.CanConfirm);

        await node.CheckTargetCommand.ExecuteAsync(null);
        Assert.True(node.CanConfirm);
        Assert.Equal("外部修改后的新标题", fixture.Store.GetPublishConfirmation(node.ConfirmationId)!.Snapshot.Title);
    }

    [AvaloniaFact]
    public async Task Ctrl_n_does_not_hijack_text_navigation_on_macos()
    {
        if (!OperatingSystem.IsMacOS()) return;
        using var fixture = new TestStore();
        var interactions = new FakeInteractions();
        var publish = new PublishService(fixture.Store, new StubRunner());
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, interactions);
        var session = fixture.Store.CreateSession("当前会话");
        await workspace.SelectSessionCommand.ExecuteAsync(session.Id);
        workspace.Composer = "正在输入的草稿想法";
        var main = new MainViewModel(workspace, new PublishHistoryViewModel(fixture.Store, publish, interactions),
            new SettingsViewModel(new FakeKeyStore(), new NullTransport(), interactions),
            new DiagnosticsViewModel(new SerialRunner(), new NullExecutor(), interactions));
        var window = new MainWindow { DataContext = main, Width = 1200, Height = 800 };
        window.Show();

        window.KeyPressQwerty(PhysicalKey.N, RawInputModifiers.Control);
        Assert.Equal(session.Id, workspace.CurrentSessionId);
        Assert.Equal("正在输入的草稿想法", workspace.Composer);
        Assert.Equal(0, interactions.ConfirmationCalls);

        window.KeyPressQwerty(PhysicalKey.N, RawInputModifiers.Meta);
        Assert.Null(workspace.CurrentSessionId);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Retry_preserves_next_message_attachments_and_cancel_keeps_partial_text()
    {
        using var fixture = new TestStore();
        var model = new FlakyOnceModel();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets, new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load()), new PublishService(fixture.Store, new StubRunner()), new FakeInteractions());
        workspace.Composer = "第一段要求";
        await workspace.SendCommand.ExecuteAsync(null);
        Assert.Equal("失败", workspace.Messages[^1].Status);

        await workspace.AttachImageFilesAsync([CreateTempPng()]);
        Assert.Single(workspace.PendingAttachments);
        await workspace.Messages[^1].RetryCommand.ExecuteAsync(null);
        Assert.Single(workspace.PendingAttachments);

        // Cancellation during current round preserves partial round text in store.
        var cancellingModel = new PartialCancelModel();
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, cancellingModel, CreativeSkill.Load());
        var session = fixture.Store.CreateSession("停止测试");
        await agent.SendAsync(new AgentRequest(session.Id, "继续写", [], []), _ => Task.CompletedTask, CancellationToken.None);
        var lastAssistant = fixture.Store.ListMessages(session.Id).Last(m => m.Role == ChatRole.Assistant);
        Assert.Equal(MessageStatus.Stopped, lastAssistant.Status);
        Assert.Contains("第一段局部输出", lastAssistant.Content, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public void Publish_toolbar_at_960_full_shell_has_no_overlapping_buttons()
    {
        using var fixture = new TestStore();
        var (workspace, main, publish) = CreateShell(fixture, new FakeChatModel());
        var draft = SeedImageDraft(fixture);
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        fixture.Store.ConfirmPublish(confirmation.Id, draft.Revision, confirmation.Target.Fingerprint);

        main.NavigateCommand.Execute(AppPage.Publish);
        var window = new MainWindow { DataContext = main, Width = 960, Height = 640 };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var buttons = window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
        var tabPublish = buttons.First(b => Equals(b.Content, "发布内容"));
        var tabTimeline = buttons.First(b => Equals(b.Content, "执行记录"));
        var openDraft = buttons.First(b => Equals(b.Content, "查看原创作"));
        var copyDraft = buttons.First(b => Equals(b.Content, "复制为新创作"));

        Assert.False(Overlaps(tabTimeline, openDraft, window));
        Assert.False(Overlaps(openDraft, copyDraft, window));
        Assert.False(Overlaps(tabPublish, openDraft, window));
        var right = copyDraft.TranslatePoint(new Point(copyDraft.Bounds.Width, 0), window)!.Value.X;
        Assert.True(right <= window.Bounds.Width - 8, $"Action button right {right} exceeds window {window.Bounds.Width}");
        window.Close();
    }

    private static bool Overlaps(Control a, Control b, Window window)
    {
        var pa = a.TranslatePoint(new Point(0, 0), window)!.Value;
        var pb = b.TranslatePoint(new Point(0, 0), window)!.Value;
        var ra = new Avalonia.Rect(pa, new Size(a.Bounds.Width, a.Bounds.Height));
        var rb = new Avalonia.Rect(pb, new Size(b.Bounds.Width, b.Bounds.Height));
        return ra.Intersects(rb);
    }

    private static CreationDraft SeedImageDraft(TestStore fixture)
    {
        var path = CreateTempPng();
        var asset = fixture.Store.RegisterAsset(path, "c.png", "image/png", 4);
        var session = fixture.Store.CreateSession("创作");
        return fixture.Creations.Create(session.Id, TestData.Content("有效标题", "有效正文") with { AssetIds = [asset.Id] });
    }

    private static string CreateTempPng()
    {
        var p = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        File.WriteAllBytes(p, Convert.FromBase64String(OnePixelPngBase64));
        return p;
    }

    private static (CreativeWorkspaceViewModel Workspace, MainViewModel Main, PublishService Publish) CreateShell(TestStore fixture, IChatModel model)
    {
        var publish = new PublishService(fixture.Store, new StubRunner());
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets, new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load()), publish, new FakeInteractions());
        var main = new MainViewModel(workspace, new PublishHistoryViewModel(fixture.Store, publish, new FakeInteractions()),
            new SettingsViewModel(new FakeKeyStore(), new NullTransport(), new FakeInteractions()),
            new DiagnosticsViewModel(new SerialRunner(), new NullExecutor(), new FakeInteractions()));
        return (workspace, main, publish);
    }

    private sealed class StubRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken)
            => Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Failed, AdapterState.Create("x"), "fail", [], []));
    }

    private sealed class SimplePreflight : IPublishTargetPreflight
    {
        public Task<PublishTarget> CheckAsync(CreationDraft draft, CancellationToken cancellationToken)
            => Task.FromResult(new PublishTarget("default-chrome:u1", "账号一号", "u1"));
    }

    private sealed class FakeKeyStore : IApiKeyStore
    {
        public bool IsConfigured() => false;
        public void SaveApiKey(string apiKey) { }
        public void Clear() { }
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

    private sealed class FlakyOnceModel : IChatModel
    {
        private int _calls;
        public async IAsyncEnumerable<ChatModelEvent> StreamAsync(ChatModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (_calls++ == 0) throw new InvalidOperationException("模拟网络失败");
            yield return new TextDelta("重试成功");
            await Task.CompletedTask;
        }
    }

    private sealed class PartialCancelModel : IChatModel
    {
        public async IAsyncEnumerable<ChatModelEvent> StreamAsync(ChatModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return new TextDelta("第一段局部输出");
            throw new OperationCanceledException();
#pragma warning disable CS0162
            await Task.CompletedTask;
#pragma warning restore CS0162
        }
    }
}
