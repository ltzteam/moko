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

public sealed class PublishTargetPrecheckTests
{
    [AvaloniaFact]
    public async Task Publish_card_has_no_account_precheck_ui_and_confirm_runs_directly()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("直接发布");
        var img = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(img, [1]);
        var assetId = fixture.Store.RegisterAsset(img, "a.png", "image/png", 1).Id;
        var draft = fixture.Creations.Create(session.Id, TestData.Content("有效标题", "有效正文内容") with { AssetIds = [assetId] }, PlatformIds.Xiaohongshu);
        var ran = 0;
        var publish = new PublishService(fixture.Store, new InlineRunner(t =>
        {
            Interlocked.Increment(ref ran);
            return new PublishTaskResult(t.Id, t.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "已提交", [], []);
        }));
        var node = new PublishNodeViewModel(publish, fixture.Store, draft, publish.Prepare(draft.Id, draft.Revision));
        publish.PublishCompleted += node.OnPublishCompleted;
        var window = new Window { Content = new PublishNodeView { DataContext = node }, Width = 640, Height = 800 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        Assert.True(node.CanConfirm, string.Join("|", node.Items.Select(i => $"sel={i.IsSelected},canSel={i.CanSelectItem},iss=[{string.Join(";", i.Issues)}],status={i.DraftStatus},confStatus={i.Confirmation?.Status}")));
        Assert.False(node.TargetConfirmed);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b =>
            b.IsEffectivelyVisible && b.Content?.ToString()?.Contains("核对账号") == true);

        await node.ConfirmCommand.ExecuteAsync(null);
        for (var i = 0; i < 200 && node.Busy; i++) { await Task.Delay(20); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
        Assert.Equal(1, Volatile.Read(ref ran));
        Assert.Equal(DraftStatus.Submitted, fixture.Store.GetDraft(draft.Id)!.Status);
        Assert.True(node.Submitted);
        window.Close();
    }

    [Fact]
    public void Preflight_account_check_surface_is_removed_from_publish_service()
    {
        Assert.Null(typeof(PublishService).GetMethod("SetPreflight"));
        Assert.Null(typeof(PublishService).GetMethod("CheckTargetAsync"));
        Assert.Null(typeof(PublishService).GetMethod("CheckBatchTargetsAsync"));
        Assert.Null(typeof(PublishNodeViewModel).GetMethod("CheckTargetCommand"));
        Assert.Null(typeof(PublishNodeViewModel).GetMethod("CheckAllTargetsCommand"));
    }

    private sealed class InlineRunner(Func<PublishTask, PublishTaskResult> fn) : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => Task.FromResult(fn(task));
    }
}
