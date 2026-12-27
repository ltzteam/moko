using Avalonia.Controls;
using Avalonia.Controls.Presenters;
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
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class ComposerLayoutTests
{
    private static (Window Win, ConversationView View, CreativeWorkspaceViewModel Workspace, TextBox Box) CreateShown()
    {
        var fixture = new TestStore();
        var model = new FakeChatModel([new TextDelta("收到")]);
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load()),
            new PublishService(fixture.Store, new NullRunner()), new FakeInteractions());
        var win = new Window { Width = 1000, Height = 900 };
        var view = new ConversationView { DataContext = workspace, Width = 720 };
        win.Content = view;
        win.Show();
        win.UpdateLayout();
        var box = view.FindControl<TextBox>("ComposerBox")!;
        return (win, view, workspace, box);
    }

    [AvaloniaFact]
    public void Presenter_fills_available_width_and_wraps_only_at_box_right_edge()
    {
        var (win, _, _, box) = CreateShown();
        var presenter = box.GetVisualDescendants().OfType<TextPresenter>().First()!;
        foreach (var len in new[] { 10, 20, 25, 32, 34, 50, 80 })
        {
            box.Text = string.Concat(Enumerable.Repeat("装修设计收纳技巧心得分享", 8))[..len];
            win.UpdateLayout();
            Assert.True(presenter.Bounds.Width >= box.Bounds.Width - 4,
                $"len={len}: presenter 宽度 {presenter.Bounds.Width} 未占满输入框宽度 {box.Bounds.Width}");
            Assert.All(presenter.TextLayout.TextLines, l =>
                Assert.True(l.Width <= presenter.Bounds.Width + 2, $"len={len}: 文本行宽 {l.Width} 超出 presenter 宽度 {presenter.Bounds.Width}"));
        }
        win.Close();
    }

    [AvaloniaFact]
    public void Typing_text_does_not_insert_newlines_and_initial_height_is_compact()
    {
        var (win, _, workspace, box) = CreateShown();
        box.Focus();
        win.UpdateLayout();
        Assert.True(box.Bounds.Height <= 44, $"输入框初始高度应紧凑，实际 {box.Bounds.Height}");

        win.KeyTextInput("今天想整理一篇关于小户型收纳的装修心得");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("今天想整理一篇关于小户型收纳的装修心得", workspace.Composer);
        Assert.DoesNotContain("\n", workspace.Composer);
        win.Close();
    }

    private sealed class NullRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken)
            => Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "", [], []));
    }

    [AvaloniaFact]
    public async Task Enter_sends_shift_enter_newlines_and_ime_processed_enter_does_not_send()
    {
        var (win, _, workspace, box) = CreateShown();
        box.Focus();

        // Shift+Enter 插入换行，不发送
        workspace.Composer = "第一行";
        win.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("\n", workspace.Composer);
        Assert.False(workspace.Busy);

        // IME 选字阶段 Key.ImeProcessed 的 Enter 不发送
        workspace.Composer = "zhongwen";
        box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Source = box, Key = Key.ImeProcessed, KeyModifiers = KeyModifiers.None });
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        Assert.False(workspace.Busy);
        Assert.Equal("zhongwen", workspace.Composer);

        // 正常 Enter 发送并清空输入框
        box.Focus();
        win.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        for (var i = 0; i < 100 && workspace.Busy; i++)
        {
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }
        await Task.Delay(100);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("", workspace.Composer);
        Assert.False(workspace.IsStatusError, workspace.StatusMessage);
        Assert.Contains("zhongwen", (await System.Threading.Tasks.Task.FromResult(workspace.Messages.ToList()))[0].Content);
        win.Close();
    }
}
