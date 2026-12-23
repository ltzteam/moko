using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Moko.Application;
using Moko.Desktop;
using Moko.Desktop.ViewModels;
using Moko.Domain;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class MultiPlatformWorkspaceTests
{
    [AvaloniaFact]
    public async Task Multi_select_create_builds_one_creation_with_variant_tabs_and_isolated_editing()
    {
        using var fixture = new TestStore();
        var workspace = CreateWorkspace(fixture, out _);
        workspace.NewDraftIncludeXiaohongshu = true;
        workspace.NewDraftIncludeTwitter = true;

        await workspace.CreateSelectedPlatformsCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.True(workspace.HasDraft);
        Assert.Equal(2, workspace.VariantTabs.Count);
        Assert.Equal(2, fixture.Store.ListDraftsByCreation(workspace.CurrentCreationId!.Value).Count);
        Assert.Single(fixture.Store.ListDraftsBySession(workspace.CurrentSessionId!.Value).Select(d => d.CreationId).Distinct());

        // 当前选中第一个标签（小红书），改标题；切到 Twitter 改推文
        workspace.EditorTitle = "小红书专属标题";
        workspace.EditorBody = "小红书正文";
        var firstDraftId = workspace.SelectedVariantDraftId!.Value;
        await workspace.FlushPendingSaveAsync();

        var twitterTab = workspace.VariantTabs.Single(t => t.PlatformId == PlatformIds.Twitter);
        await workspace.SelectVariantCommand.ExecuteAsync(twitterTab.DraftId);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(PlatformIds.Twitter, workspace.CurrentPlatformId);
        Assert.False(workspace.ShowTitleField);

        workspace.EditorBody = "Twitter 专属文案";
        await workspace.FlushPendingSaveAsync();

        Assert.Equal("小红书专属标题", fixture.Store.GetDraft(firstDraftId)!.Content.Title);
        Assert.Equal("Twitter 专属文案", fixture.Store.GetDraft(workspace.SelectedVariantDraftId!.Value)!.Content.Body);
        Assert.Equal("小红书正文", fixture.Store.GetDraft(firstDraftId)!.Content.Body);

        // 小红书设 21 字标题实时提示，切回后校验独立生效；把小红书发布提交后只锁小红书
        await workspace.SelectVariantCommand.ExecuteAsync(firstDraftId);
        Dispatcher.UIThread.RunJobs();
        workspace.EditorTitle = new string('题', 21);
        Dispatcher.UIThread.RunJobs();
        Assert.True(workspace.TitleLengthIsError);
        workspace.EditorTitle = "小红书专属标题";
        await workspace.FlushPendingSaveAsync();

        var xhsDraft = fixture.Store.GetDraft(firstDraftId)!;
        fixture.Store.SetDraftStatus(xhsDraft.Id, DraftStatus.Submitted);
        // 重新加载小红书（已提交只读），再切回 Twitter（可编辑）
        await workspace.SelectVariantCommand.ExecuteAsync(twitterTab.DraftId);
        await workspace.SelectVariantCommand.ExecuteAsync(firstDraftId);
        Dispatcher.UIThread.RunJobs();
        Assert.True(workspace.ReadOnly);
        Assert.False(workspace.IsEditorEditable);

        await workspace.SelectVariantCommand.ExecuteAsync(twitterTab.DraftId);
        Dispatcher.UIThread.RunJobs();
        Assert.False(workspace.ReadOnly);
        Assert.True(workspace.IsEditorEditable);

        // 切到 Twitter 后派生小红书按钮切回已有小红书标签而不是报错
        workspace.Dispose();
    }

    [AvaloniaFact]
    public async Task Derive_from_canvas_stays_in_session_preserves_messages_and_switches_existing_tabs()
    {
        using var fixture = new TestStore();
        var workspace = CreateWorkspace(fixture, out _);
        var source = fixture.Creations.Create(fixture.Store.CreateSession("源笔记").Id, new DraftContent("源标题", "源正文内容", ["咖啡"], []), PlatformIds.Xiaohongshu);
        fixture.Store.AppendMessage(source.SessionId, ChatRole.User, "请帮我写一篇咖啡笔记", "{}", MessageStatus.Complete);

        await workspace.OpenDraftFromHistoryAsync(source.Id);
        Dispatcher.UIThread.RunJobs();
        Assert.Single(workspace.VariantTabs);
        var messagesBefore = workspace.Messages.Count;

        await workspace.DeriveToTwitterCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(source.SessionId, workspace.CurrentSessionId);
        Assert.Equal(source.CreationId, workspace.CurrentCreationId);
        Assert.Equal(PlatformIds.Twitter, workspace.CurrentPlatformId);
        Assert.Equal(2, workspace.VariantTabs.Count);
        Assert.Equal("源正文内容", workspace.EditorBody);
        Assert.True(workspace.Messages.Count >= messagesBefore);

        // 再点小紅書派生按钮 → 切回已存在的小红书标签
        await workspace.DeriveToXiaohongshuCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(PlatformIds.Xiaohongshu, workspace.CurrentPlatformId);
        Assert.Equal(2, workspace.VariantTabs.Count);

        workspace.Dispose();
    }

    private static CreativeWorkspaceViewModel CreateWorkspace(TestStore fixture, out MainWindow window)
    {
        var publish = new PublishService(fixture.Store, new NoopRunner());
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load());
        var interactions = new FakeInteractions();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets, agent, publish, interactions);
        var main = new MainViewModel(
            workspace,
            new PublishHistoryViewModel(fixture.Store, publish, interactions),
            new SettingsViewModel(new Moko.Infrastructure.KeychainSecretStore(), new NullTransport(), interactions),
            new DiagnosticsViewModel(new SerialRunner(), new NullExecutor(), interactions));
        window = new MainWindow { DataContext = main, Width = 1280, Height = 860 };
        return workspace;
    }

    private sealed class NoopRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "", [], []));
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
