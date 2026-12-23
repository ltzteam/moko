using Avalonia;
using Avalonia.Controls;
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
        var card = view.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("card") && b.IsEffectivelyVisible);
        var rightOfScroll = scroll.TranslatePoint(new Point(scroll.Bounds.Width, 0), window)!.Value.X;
        var rightOfCardInner = card.TranslatePoint(new Point(card.Bounds.Width - card.BorderThickness.Right, 0), window)!.Value.X;
        Assert.True(Math.Abs(rightOfScroll - rightOfCardInner) <= 2, $"滚动容器右边缘应贴住卡片右内边：scrollRight={rightOfScroll}, cardInnerRight={rightOfCardInner}");

        var innerContent = scroll.GetVisualDescendants().OfType<StackPanel>().First(p => p.IsEffectivelyVisible);
        var rightOfContent = innerContent.TranslatePoint(new Point(innerContent.Bounds.Width, 0), window)!.Value.X;
        Assert.InRange(rightOfContent, rightOfScroll - 40, rightOfScroll - 10); // 内容与滚动区右侧留白在 10-40px 之间
        window.Close();
    }

    private sealed class StubRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
