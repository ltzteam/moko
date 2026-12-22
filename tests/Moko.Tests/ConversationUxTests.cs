using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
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

public sealed class ConversationUxTests
{
    [Fact]
    public async Task Failed_turn_records_reason_and_retry_reuses_original_messages_without_duplicating_user()
    {
        using var fixture = new TestStore();
        var model = new FlakyChatModel();
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load());

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await agent.SendAsync(new AgentRequest(null, "帮我起个标题", [], []), _ => Task.CompletedTask, CancellationToken.None));

        var sessionId = fixture.Store.ListSessions().Single().Id;
        var afterFailure = fixture.Store.ListMessages(sessionId);
        Assert.Equal(2, afterFailure.Count);
        Assert.Equal(MessageStatus.Failed, afterFailure[^1].Status);
        Assert.Contains("API 连接中断", afterFailure[^1].Content, StringComparison.Ordinal);
        Assert.Contains("部分输出", afterFailure[^1].Content, StringComparison.Ordinal);

        var result = await agent.RetryAsync(sessionId, _ => Task.CompletedTask, CancellationToken.None);

        Assert.Equal("完整恢复的回答", result.AssistantMessage.Content);
        var afterRetry = fixture.Store.ListMessages(sessionId);
        Assert.Equal(2, afterRetry.Count);
        Assert.Equal(1, afterRetry.Count(m => m.Role == ChatRole.User));
        Assert.Equal(MessageStatus.Complete, afterRetry[^1].Status);
    }

    [AvaloniaFact]
    public async Task Workspace_surfaces_error_banner_and_retries_failed_message_via_command()
    {
        using var fixture = new TestStore();
        var model = new FlakyChatModel();
        var workspace = CreateWorkspace(fixture, model);
        workspace.Composer = "写一句开场白";

        await workspace.SendCommand.ExecuteAsync(null);

        Assert.True(workspace.IsStatusBannerVisible);
        Assert.True(workspace.IsStatusError);
        Assert.Equal(2, workspace.Messages.Count);
        var failed = workspace.Messages[^1];
        Assert.False(failed.IsUser);
        Assert.Equal("失败", failed.Status);
        Assert.True(failed.CanRetry);
        Assert.Contains("API 连接中断", failed.Content, StringComparison.Ordinal);

        await failed.RetryCommand.ExecuteAsync(null);

        Assert.False(workspace.Busy);
        Assert.Equal(2, workspace.Messages.Count);
        Assert.Equal("完整恢复的回答", workspace.Messages[^1].Content);
        Assert.False(workspace.Messages[^1].CanRetry);
    }

    [AvaloniaFact]
    public async Task Enter_sends_shift_enter_inserts_newline_and_cmd_l_focuses_composer()
    {
        using var fixture = new TestStore();
        var workspace = CreateWorkspace(fixture, new FakeChatModel([new TextDelta("收到")]));
        var main = CreateMain(fixture, workspace);
        var window = new MainWindow { DataContext = main, Width = 1200, Height = 800 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var composer = FindVisibleView<ConversationView>(window).FindControl<TextBox>("ComposerBox")!;
        composer.Text = "第一段";
        composer.Focus();

        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
        await FlushAsync();
        Assert.Empty(fixture.Store.ListMessages(workspace.CurrentSessionId ?? Guid.Empty));
        Assert.Contains("\n", workspace.Composer);

        workspace.Composer = "你好，助手";
        composer.Focus();
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        for (var i = 0; i < 100 && workspace.Busy; i++) await Task.Delay(20);
        await FlushAsync();

        Assert.Single(fixture.Store.ListSessions());
        Assert.Equal(2, fixture.Store.ListMessages(fixture.Store.ListSessions().Single().Id).Count);
        Assert.Equal("", workspace.Composer);
        Assert.DoesNotContain("\n", fixture.Store.ListMessages(workspace.CurrentSessionId!.Value).First().Content);

        // ⌘L from another control focuses composer
        var button = window.GetVisualDescendants().OfType<Button>().First(b => b.IsEnabled && IsVisibleInTree(b));
        button.Focus();
        Assert.False(composer.IsFocused);
        window.KeyPressQwerty(PhysicalKey.L, RawInputModifiers.Meta);
        await FlushAsync();
        Assert.True(composer.IsFocused);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Message_list_auto_scrolls_when_near_bottom_and_offers_back_to_bottom_otherwise()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("长对话");
        for (var i = 0; i < 40; i++)
            fixture.Store.AppendMessage(session.Id, ChatRole.Assistant, $"第 {i} 条消息\n第二行\n第三行", "{}", MessageStatus.Complete);
        var workspace = CreateWorkspace(fixture, new FakeChatModel());
        var main = CreateMain(fixture, workspace);
        await workspace.SelectSessionCommand.ExecuteAsync(session.Id);
        var window = new MainWindow { DataContext = main, Width = 1000, Height = 700 };
        window.Show();
        window.UpdateLayout();
        await FlushAsync();
        window.UpdateLayout();
        await FlushAsync();

        var conversation = FindVisibleView<ConversationView>(window);
        var scroller = conversation.FindControl<ScrollViewer>("MessagesScroller")!;
        var backButton = conversation.FindControl<Button>("BackToBottomButton")!;
        Assert.True(scroller.Offset.Y > 0, "Long history should start scrolled to bottom");

        scroller.Offset = new Avalonia.Vector(0, 0);
        await FlushAsync();
        Assert.True(backButton.IsVisible, "Back-to-bottom should appear after scrolling up");

        workspace.Messages.Add(new MessageItemViewModel(Guid.NewGuid(), "新流式内容", false, "Moko", "生成中"));
        await FlushAsync();
        Assert.True(scroller.Offset.Y < 50, "Should not yank scroll while user is reading history");

        backButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await FlushAsync();
        window.UpdateLayout();
        await FlushAsync();
        Assert.True(scroller.Offset.Y > 0, "Clicking back-to-bottom should scroll down");
        Assert.False(backButton.IsVisible);
        window.Close();
    }

    [AvaloniaFact]
    public void Markdown_view_renders_bold_lists_and_code_without_raw_markers()
    {
        var view = new MarkdownView
        {
            Text = "## 标题\n\n这是 **加粗重点** 和 `inline_code`。\n\n- 第一点\n- 第二点\n\n```csharp\nvar x = 1;\n```",
        };
        var window = new Window { Content = view, Width = 500, Height = 400 };
        window.Show();

        var blocks = view.GetVisualDescendants().OfType<TextBlock>().ToArray();
        Assert.DoesNotContain(blocks, b => PlainText(b).Contains("**") || PlainText(b).Contains("```"));
        Assert.Contains(blocks, b => PlainText(b) == "•  第一点");
        Assert.Contains(blocks.SelectMany(b => b.Inlines is { } inlines ? inlines.OfType<Run>() : Enumerable.Empty<Run>()), r => r.FontWeight == FontWeight.Bold && r.Text == "加粗重点");
        Assert.Contains(blocks, b => PlainText(b) == "var x = 1;");
        window.Close();
    }

    private static string PlainText(TextBlock block)
    {
        var text = block.Text ?? "";
        if (block.Inlines is not null) text += string.Concat(block.Inlines.OfType<Run>().Select(r => r.Text));
        return text;
    }

    private static CreativeWorkspaceViewModel CreateWorkspace(TestStore fixture, IChatModel model) =>
        new(fixture.Store, fixture.Creations, fixture.Assets, new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load()), new PublishService(fixture.Store, new NullRunner()), new FakeInteractions());

    private static MainViewModel CreateMain(TestStore fixture, CreativeWorkspaceViewModel workspace)
    {
        var publish = new PublishService(fixture.Store, new NullRunner());
        var interactions = new FakeInteractions();
        return new MainViewModel(workspace, new PublishHistoryViewModel(fixture.Store, publish, interactions),
            new SettingsViewModel(new KeychainSecretStore(), new NullTransport(), interactions),
            new DiagnosticsViewModel(new SerialRunner(), new NullExecutor(), interactions));
    }

    private static T FindVisibleView<T>(MainWindow window) where T : Control =>
        window.GetVisualDescendants().OfType<T>().First(IsVisibleInTree);

    private static bool IsVisibleInTree(Avalonia.Visual visual)
        => visual.IsVisible && (visual.GetVisualParent() is not Avalonia.Visual parent || IsVisibleInTree(parent));

    private static async Task FlushAsync()
    {
        for (var i = 0; i < 5; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
    }

    private sealed class FlakyChatModel : IChatModel
    {
        private int _calls;
        public async IAsyncEnumerable<ChatModelEvent> StreamAsync(ChatModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (_calls++ == 0)
            {
                yield return new TextDelta("部分输出");
                throw new InvalidOperationException("API 连接中断");
            }
            yield return new TextDelta("完整恢复的回答");
            await Task.CompletedTask;
        }
    }

    private sealed class NullRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken)
            => Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "", [], []));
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
