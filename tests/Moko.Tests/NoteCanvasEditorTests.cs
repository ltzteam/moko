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
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class NoteCanvasEditorTests
{
    private const string OnePixelPngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    [AvaloniaFact]
    public async Task Editor_inputs_stay_inside_viewport_without_nested_vertical_scrollbars()
    {
        foreach (var (width, height, collapseAssistant) in new[] { (1440, 900, false), (960, 640, false), (960, 640, true) })
        {
            using var fixture = new TestStore();
            var (workspace, window) = CreateWorkspace(fixture);
            var draft = SeedDraftWithImages(fixture, 6, string.Join("\n", Enumerable.Range(1, 40).Select(i => $"第 {i} 行：这一行正文用于验证自动增高和单层滚动容器的表现。")));
            await workspace.OpenDraftFromHistoryAsync(draft.Id);
            if (collapseAssistant) workspace.ToggleAssistantCommand.Execute(null);

            window.Width = width;
            window.Height = height;
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var canvas = window.GetVisualDescendants().OfType<NoteCanvasView>().Single(c => IsInVisibleTree(c));
            var title = canvas.FindControl<TextBox>("TitleEditor")!;
            var body = canvas.FindControl<TextBox>("BodyEditor")!;
            var topics = canvas.FindControl<TextBox>("TopicsEditor")!;
            var outerScroll = canvas.FindControl<ScrollViewer>("EditScrollViewer")!;
            var viewportRight = outerScroll.TranslatePoint(new Avalonia.Point(outerScroll.Bounds.Width, 0), window)!.Value.X;

            foreach (var box in new[] { title, body, topics })
            {
                var right = box.TranslatePoint(new Avalonia.Point(box.Bounds.Width, 0), window)!.Value.X;
                Assert.True(right <= viewportRight + 1, $"{width}x{height} box right {right} exceeded viewport {viewportRight}");
            }

            Assert.Equal(ScrollBarVisibility.Disabled, body.GetValue(ScrollViewer.VerticalScrollBarVisibilityProperty));
            Assert.True(body.Bounds.Height >= 35 * 22, $"Expected auto-grown body height, got {body.Bounds.Height}");
            window.Close();
            workspace.Dispose();
        }
    }

    [AvaloniaFact]
    public void Readonly_draft_labels_tab_as_view_and_disables_editing()
    {
        using var fixture = new TestStore();
        var workspace = CreateWorkspace(fixture).Workspace;
        var draft = SeedDraftWithImages(fixture, 1, "正文");
        fixture.Store.SetDraftStatus(draft.Id, DraftStatus.Submitted);

        workspace.OpenDraftFromHistoryAsync(draft.Id).GetAwaiter().GetResult();

        Assert.True(workspace.ReadOnly);
        Assert.False(workspace.IsEditorEditable);
        Assert.Equal("查看", workspace.EditTabLabel);
        Assert.False(workspace.CanUndo);
        workspace.Dispose();
    }

    [AvaloniaFact]
    public void Editor_locks_during_busy_and_preserves_unsaved_local_input_from_remote_updates()
    {
        using var fixture = new TestStore();
        var workspace = CreateWorkspace(fixture).Workspace;
        var draft = SeedDraftWithImages(fixture, 2, "原始正文");

        workspace.OpenDraftFromHistoryAsync(draft.Id).GetAwaiter().GetResult();
        Assert.True(workspace.IsEditorEditable);
        Assert.False(workspace.CanUndo);

        workspace.Busy = true;
        Assert.False(workspace.IsEditorEditable);

        workspace.EditorBody = "用户刚刚敲入但尚未自动保存的正文";
        Assert.True(workspace.HasUnsavedLocalEdits);

        var remoteDraft = fixture.Creations.UpdateByAi(draft.Id, draft.Revision, draft.Content with { Body = "AI 生成的新正文", Title = "AI 标题" }, "AI 修改");
        workspace.ApplyRemoteDraft(remoteDraft);

        Assert.Equal("用户刚刚敲入但尚未自动保存的正文", workspace.EditorBody);
        Assert.Equal("用户刚刚敲入但尚未自动保存的正文", workspace.EditorBody);

        var firstAssetVm = workspace.Assets[0];
        var firstBitmap = firstAssetVm.Image;
        workspace.Busy = false;
        workspace.ApplyRemoteDraft(remoteDraft);

        Assert.True(workspace.CanUndo);
        Assert.Same(firstAssetVm, workspace.Assets[0]);
        Assert.Same(firstBitmap, workspace.Assets[0].Image);
        Assert.Equal(0, workspace.Assets[0].Position);
        Assert.Equal(1, workspace.Assets[1].Position);
        workspace.Dispose();
    }

    private static bool IsInVisibleTree(Avalonia.Visual visual)
        => visual.IsVisible && (visual.GetVisualParent() is not Avalonia.Visual parent || IsInVisibleTree(parent));

    private static CreationDraft SeedDraftWithImages(TestStore fixture, int count, string body)
    {
        var bytes = Convert.FromBase64String(OnePixelPngBase64);
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
            File.WriteAllBytes(path, bytes);
            ids.Add(fixture.Store.RegisterAsset(path, $"image-{i}.png", "image/png", bytes.Length).Id);
        }
        var session = fixture.Store.CreateSession("图文创作");
        return fixture.Creations.Create(session.Id, TestData.Content("图文标题", body) with { AssetIds = ids });
    }

    private static (CreativeWorkspaceViewModel Workspace, Moko.Desktop.MainWindow Window) CreateWorkspace(TestStore fixture)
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
        return (workspace, new Moko.Desktop.MainWindow { DataContext = main });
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
