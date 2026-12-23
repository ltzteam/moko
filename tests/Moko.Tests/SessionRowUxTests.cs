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
using Moko.Infrastructure;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class SessionRowUxTests
{
    [AvaloniaFact]
    public async Task Row_padding_click_opens_session_and_selection_does_not_shift_text()
    {
        using var fixture = new TestStore();
        var first = fixture.Store.CreateSession("第一篇笔记");
        fixture.Store.AppendMessage(first.Id, Moko.Domain.ChatRole.User, "第一条内容", "{}", Moko.Domain.MessageStatus.Complete);
        var second = fixture.Store.CreateSession("第二篇笔记");
        fixture.Store.AppendMessage(second.Id, Moko.Domain.ChatRole.User, "第二条内容", "{}", Moko.Domain.MessageStatus.Complete);

        var publish = new PublishService(fixture.Store, new StubRunner());
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, new FakeInteractions());
        var main = new MainViewModel(workspace, new PublishHistoryViewModel(fixture.Store, publish, new FakeInteractions()),
            new SettingsViewModel(new KeychainSecretStore(), new NoopTransport(), new FakeInteractions()),
            new DiagnosticsViewModel(new SerialRunner(), new StubExecutor(), new FakeInteractions()));
        var window = new MainWindow { DataContext = main, Width = 1440, Height = 900 };
        window.Show();
        await workspace.OpenDraftFromHistoryAsync(fixture.Store.CreateDraft(first.Id, TestData.Content("第一篇", "正文"), Moko.Domain.PlatformIds.Xiaohongshu).Id);
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        Border FindRow(Guid id) => window.GetVisualDescendants().OfType<Border>()
            .First(b => b.Classes.Contains("session-row") && b.DataContext is SessionItemViewModel item && item.Id == id);

        var firstRow = FindRow(first.Id);
        var secondRow = FindRow(second.Id);

        // 在未选中行左侧/底部内边距空白处点击（远离文本按钮内部）应能打开该会话
        var blankPoint = secondRow.TranslatePoint(new Point(5, secondRow.Bounds.Height - 3), window)!.Value;
        window.MouseDown(blankPoint, MouseButton.Left);
        window.MouseUp(blankPoint, MouseButton.Left);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(second.Id, workspace.CurrentSessionId);

        // 选中前后标题文字坐标完全一致（内边距/边框厚度零跳动）
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var firstTitleSelected = FindText(workspace.Sessions.First(i => i.Id == first.Id), firstRow);
        await workspace.SelectSessionCommand.ExecuteAsync(first.Id);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var firstTitleAfter = FindText(workspace.Sessions.First(i => i.Id == first.Id), FindRow(first.Id));
        Assert.Equal(firstTitleSelected.X, firstTitleAfter.X, 1);
        Assert.Equal(firstTitleSelected.Y, firstTitleAfter.Y, 1);

        // 点击「⋯」按钮不切换会话
        var moreBtn = FindRow(second.Id).GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("session-more"));
        var moreCenter = moreBtn.TranslatePoint(new Point(moreBtn.Bounds.Width / 2, moreBtn.Bounds.Height / 2), window)!.Value;
        window.MouseDown(moreCenter, MouseButton.Left);
        window.MouseUp(moreCenter, MouseButton.Left);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(first.Id, workspace.CurrentSessionId);

        window.Close();
    }

    private static Point FindText(SessionItemViewModel item, Border row)
    {
        var window = TopLevel.GetTopLevel(row)!;
        var textPt = row.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == item.Title).TranslatePoint(new Point(0, 0), window)!.Value;
        var rowPt = row.TranslatePoint(new Point(0, 0), window)!.Value;
        return textPt - rowPt;
    }

    private sealed class StubRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(Moko.Domain.PublishTask task, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NoopTransport : IObservationTransport
    {
        public bool IsConnected => false;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class StubExecutor : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
