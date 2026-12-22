using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moko.Application;
using Moko.Desktop.ViewModels;
using Moko.Desktop.Views;
using Moko.Domain;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class PublishHistoryUxTests
{
    [AvaloniaFact]
    public async Task Filters_partition_counts_with_clear_labels_and_compact_detail_header()
    {
        using var fixture = new TestStore();
        var statuses = new[]
        {
            (PublishRunStatus.Submitted, "小红书已明确确认提交"),
            (PublishRunStatus.NeedsHuman, "页面出现异常弹窗，需要人工确认"),
            (PublishRunStatus.RecordFailed, "平台已确认发布，但本地归档失败"),
            (PublishRunStatus.Failed, "适配器执行失败"),
            (PublishRunStatus.Cancelled, "用户取消了任务"),
        };
        for (var i = 0; i < statuses.Length; i++)
        {
            var session = fixture.Store.CreateSession("创作 " + i);
            var draft = fixture.Creations.Create(session.Id, TestData.Content("标题 " + i, "正文 " + i));
            var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
            var task = fixture.Store.ConfirmPublish(confirmation.Id, draft.Revision, confirmation.Target.Fingerprint);
            fixture.Store.CompletePublish(new PublishCompletion(task.Id, statuses[i].Item1, "{}", statuses[i].Item2, false, []));
            await Task.Delay(2);
        }

        var publish = new PublishService(fixture.Store, new NullRunner());
        using var history = new PublishHistoryViewModel(fixture.Store, publish, new FakeInteractions());

        Assert.Equal(5, history.TotalCount);
        Assert.Equal(history.TotalCount, history.AttentionCount + history.SubmittedCount + history.IncompleteCount);
        Assert.Equal(2, history.AttentionCount);
        Assert.Equal(1, history.SubmittedCount);
        Assert.Equal(2, history.IncompleteCount);
        Assert.Contains("需跟进", history.Status, StringComparison.Ordinal);

        var view = new PublishHistoryView { DataContext = history };
        var window = new Window { Content = view, Width = 1440, Height = 900 };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var buttons = window.GetVisualDescendants().OfType<Button>().ToArray();
        Assert.Contains(buttons, b => (b.Content as string)?.Contains("需跟进") == true);
        Assert.Contains(buttons, b => (b.Content as string)?.Contains("失败或取消") == true);
        Assert.DoesNotContain(buttons, b => (b.Content as string)?.Contains("未完成") == true);

        var contentTab = buttons.Single(b => Equals(b.Content, "发布内容"));
        var openDraftButton = buttons.Single(b => Equals(b.Content, "查看原创作"));
        var tabY = contentTab.TranslatePoint(new Point(0, 0), window)!.Value.Y;
        var actionY = openDraftButton.TranslatePoint(new Point(0, 0), window)!.Value.Y;
        Assert.True(Math.Abs(tabY - actionY) <= 2, $"Tab and action buttons should align on one toolbar row: {tabY} vs {actionY}");

        var detailCard = window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "DetailCard");
        var repeatedStatusLabels = detailCard.GetVisualDescendants().OfType<TextBlock>().Count(t => t.Text == "已提交");
        Assert.True(repeatedStatusLabels <= 1, "Submitted status should have one badge instead of repeated status cards");
        Assert.NotNull(detailCard.FindControl<TextBlock>("DetailMessageText"));

        // Selected list badge has a visible outline inside the green selected background.
        var selectedBadge = window.GetVisualDescendants().OfType<ListBoxItem>().First(i => i.IsSelected)
            .GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("badge"));
        Assert.True(selectedBadge.BorderThickness.Top >= 1);

        // Narrow 960 width adapts left column to 300px and items fit horizontally.
        window.Width = 820;
        window.UpdateLayout();
        await Task.Delay(50);
        window.UpdateLayout();
        var rootGrid = window.GetVisualDescendants().OfType<Grid>().First(g => g.Name == "RootGrid");
        Assert.Equal(240, rootGrid.ColumnDefinitions[0].Width.Value);
        var leftViewportRight = rootGrid.TranslatePoint(new Point(0, 0), window)!.Value.X + 300;
        var list = window.GetVisualDescendants().OfType<ListBox>().First();
        var listRight = list.TranslatePoint(new Point(list.Bounds.Width, 0), window)!.Value.X;
        Assert.True(listRight <= leftViewportRight + 1);
        window.Close();
    }

    private sealed class NullRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken)
            => Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "", [], []));
    }
}
