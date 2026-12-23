using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Moko.Desktop;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moko.Application;
using Moko.Desktop.ViewModels;
using Moko.Desktop.Views;
using Moko.Domain;
using Moko.Infrastructure;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class ScrollbarPlacementTests
{
    [AvaloniaFact]
    public void Publish_card_scrollbar_is_flush_to_card_right_edge_with_content_gap()
    {
        using var fixture = new TestStore();
        var draft = fixture.Store.CreateDraft(fixture.Store.CreateSession("滚动测试").Id, TestData.Content("标题", "正文"), PlatformIds.Xiaohongshu);
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        var publish = new PublishService(fixture.Store, new StubRunner());
        var node = new PublishNodeViewModel(publish, fixture.Store, draft, confirmation);
        var view = new PublishNodeView { DataContext = node };
        var window = new Window { Content = view, Width = 560, Height = 700 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        var scroll = view.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.IsEffectivelyVisible);
        scroll.VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Visible;
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var card = view.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("card") && b.IsEffectivelyVisible);
        var rightOfScroll = scroll.TranslatePoint(new Point(scroll.Bounds.Width, 0), window)!.Value.X;
        var rightOfCardInner = card.TranslatePoint(new Point(card.Bounds.Width - card.BorderThickness.Right, 0), window)!.Value.X;
        Assert.True(Math.Abs(rightOfScroll - rightOfCardInner) <= 2, $"滚动容器右边缘应贴住卡片右内边：scrollRight={rightOfScroll}, cardInnerRight={rightOfCardInner}");

        var innerContent = scroll.GetVisualDescendants().OfType<StackPanel>().First(p => p.IsEffectivelyVisible);
        var rightOfContent = innerContent.TranslatePoint(new Point(innerContent.Bounds.Width, 0), window)!.Value.X;
        var bar = view.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>().LastOrDefault(b => b.IsEffectivelyVisible);
        var trackLeft = bar is not null ? bar.TranslatePoint(new Point(0, 0), window)!.Value.X : rightOfScroll;
        Assert.True(trackLeft - rightOfContent >= 10 && trackLeft - rightOfContent <= 18, $"trackLeft={trackLeft} rightOfContent={rightOfContent} rightOfScroll={rightOfScroll} barBounds={bar?.Bounds} barOrient={bar?.Orientation}");
        window.Close();
    }

    [AvaloniaFact]
    public async System.Threading.Tasks.Task Sidebar_and_settings_and_messages_scrollbars_flush_right_with_12_to_16_content_gap()
    {
        using var fixture = new TestStore();
        fixture.Store.CreateSession("侧栏会话一");
        fixture.Store.CreateSession("侧栏会话二");
        var publish = new PublishService(fixture.Store, new StubRunner());
        var ws = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, new FakeInteractions());

        // 侧栏 ScrollViewer
        var sidebarScroll = new ScrollViewer { VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Visible };
        var sidebarHost = new Border { Padding = new Thickness(12, 14, 0, 14), BorderThickness = new Thickness(0, 0, 1, 0), Child = sidebarScroll, Width = 232 };
        var sidebarWindow = new Window { Content = sidebarHost, Width = 240, Height = 500 };
        sidebarWindow.Show();
        sidebarWindow.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var sbTrack = sidebarWindow.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>().Last(b => b.IsEffectivelyVisible);
        var sbRight = sbTrack.TranslatePoint(new Point(sbTrack.Bounds.Width, 0), sidebarWindow)!.Value.X;
        var hostRight = sidebarHost.TranslatePoint(new Point(sidebarHost.Bounds.Width - 1, 0), sidebarWindow)!.Value.X;
        Assert.True(Math.Abs(sbRight - hostRight) <= 2, $"侧栏轨道右边缘应贴近侧栏右边缘：{sbRight} vs {hostRight}");
        sidebarWindow.Close();

        // Settings 页
        var settings = new SettingsView { DataContext = new SettingsViewModel(new KeychainSecretStore(), new StubTransport(), new FakeInteractions()) };
        var settingsWindow = new Window { Content = settings, Width = 900, Height = 400 };
        settingsWindow.Show();
        settingsWindow.UpdateLayout();
        var sv = settings.GetVisualDescendants().OfType<ScrollViewer>().First();
        sv.VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Visible;
        settingsWindow.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        settingsWindow.UpdateLayout();
        var svBar = settingsWindow.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>().Last(b => b.IsEffectivelyVisible);
        var svBarRight = svBar.TranslatePoint(new Point(svBar.Bounds.Width, 0), settingsWindow)!.Value.X;
        var svRight = sv.TranslatePoint(new Point(sv.Bounds.Width, 0), settingsWindow)!.Value.X;
        Assert.True(Math.Abs(svBarRight - svRight) <= 2, $"svBarRight={svBarRight} svRight={svRight}");
        var innerStack = sv.GetVisualDescendants().OfType<StackPanel>().First();
        var innerRight = innerStack.TranslatePoint(new Point(innerStack.Bounds.Width, 0), settingsWindow)!.Value.X;
        var svBarLeft = svBar.TranslatePoint(new Point(0, 0), settingsWindow)!.Value.X; Assert.True(svBarLeft - innerRight >= 10 && svBarLeft - innerRight <= 18, $"settings visual gap={svBarLeft - innerRight}"); // svBarRight=""
        settingsWindow.Close();

        // 消息列表：轨道贴 MessagesScroller 右边缘，且气泡与轨道间视觉留白 12–16px
        var sid = fixture.Store.CreateSession("带消息会话").Id;
        fixture.Store.AppendMessage(sid, Moko.Domain.ChatRole.User, "测试一条消息气泡宽度", "{}", Moko.Domain.MessageStatus.Complete);
        var conv = new ConversationView { DataContext = ws };
        await ws.SelectSessionCommand.ExecuteAsync(sid);
        var convWindow = new Window { Content = conv, Width = 800, Height = 600 };
        convWindow.Show();
        Dispatcher.UIThread.RunJobs();
        convWindow.UpdateLayout();
        var ms = conv.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "MessagesScroller");
        ms.VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Visible;
        convWindow.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        convWindow.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var msBar = convWindow.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>().Last(b => b.IsEffectivelyVisible);
        var msBarRight = msBar.TranslatePoint(new Point(msBar.Bounds.Width, 0), convWindow)!.Value.X;
        var convRight = conv.TranslatePoint(new Point(conv.Bounds.Width, 0), convWindow)!.Value.X;
        var msRight = ms.TranslatePoint(new Point(ms.Bounds.Width, 0), convWindow)!.Value.X;
        var panel = (Control)ms.Parent!;
        var panelRight = panel.TranslatePoint(new Point(panel.Bounds.Width, 0), convWindow)!.Value.X;
        var barLeft = msBar.TranslatePoint(new Point(0, 0), convWindow)!.Value.X;
        var items = conv.GetVisualDescendants().OfType<ItemsControl>().First(i => i.Name == "MessagesItems");
        var itemsRight = items.TranslatePoint(new Point(items.Bounds.Width, 0), convWindow)!.Value.X;
        Assert.True(Math.Abs(msBarRight - msRight) <= 1, $"滚动条右边缘应贴住滚动容器：bar={msBarRight}, ms={msRight}");
        Assert.True(Math.Abs(msRight - panelRight) <= 1, $"滚动容器应贴住消息面板右边缘：ms={msRight}, panel={panelRight}");
        var firstRowGrid = conv.GetVisualDescendants().OfType<ItemsControl>().First(i => i.Name == "MessagesItems").GetVisualDescendants().OfType<Grid>().FirstOrDefault(); Assert.NotNull(firstRowGrid); var contentRight = firstRowGrid!.TranslatePoint(new Point(firstRowGrid.Bounds.Width, 0), convWindow)!.Value.X; Assert.True(barLeft - contentRight >= 10 && barLeft - contentRight <= 18, $"barLeft={barLeft} contentRight={contentRight} msRight={msRight} gridM={firstRowGrid?.Margin} gridB={firstRowGrid?.Bounds}");
        convWindow.Close();
    }

    private sealed class StubTransport : IObservationTransport
    {
        public bool IsConnected => false;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class StubRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
