using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moko.Application;
using Moko.Desktop.ViewModels;
using Moko.Desktop.Views;
using Moko.Domain;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class AttachmentSeparationTests
{
    private const string OnePixelPngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    [AvaloniaFact]
    public async Task Chat_images_and_draft_images_are_separate_channels()
    {
        using var fixture = new TestStore();
        var interactions = new FakeInteractions();
        var model = new FakeChatModel();
        var workspace = CreateWorkspace(fixture, out interactions, model);
        var draftSession = fixture.Store.CreateSession("已有草稿");
        var draft = fixture.Creations.Create(draftSession.Id, TestData.Content("标题", "正文"));
        await workspace.OpenDraftFromHistoryAsync(draft.Id);

        var chatImage = CreateTempPng("ref.png");
        interactions.Images = [chatImage];
        await workspace.AddChatImagesCommand.ExecuteAsync(null);

        Assert.Single(workspace.PendingAttachments);
        Assert.True(workspace.PendingAttachments[0].IsImage);
        Assert.True(workspace.HasPendingAttachments);
        Assert.Empty(fixture.Store.GetDraft(draft.Id)!.Content.AssetIds);

        var draftImage = CreateTempPng("publish-cover.png");
        interactions.Images = [draftImage];
        await workspace.AddDraftImagesCommand.ExecuteAsync(null);

        Assert.Single(workspace.PendingAttachments);
        Assert.Single(fixture.Store.GetDraft(draft.Id)!.Content.AssetIds);

        var refDoc = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".md");
        await File.WriteAllTextAsync(refDoc, "参考资料正文内容");
        await workspace.AttachDroppedPathsAsync([refDoc]);

        Assert.Equal(2, workspace.PendingAttachments.Count);
        workspace.Composer = "参考这张图写文案";
        await workspace.SendCommand.ExecuteAsync(null);

        Assert.Empty(workspace.PendingAttachments);
        Assert.False(workspace.HasPendingAttachments);
        var userMessage = fixture.Store.ListMessages(draftSession.Id).Last(m => m.Role == ChatRole.User);
        var modelInput = model.Requests[^1].Messages.Last(m => m.Role == "user").Text;
        Assert.Contains("<attached_images>", modelInput, StringComparison.Ordinal);
        Assert.Contains("参考资料正文内容", modelInput, StringComparison.Ordinal);
        Assert.Single(fixture.Store.GetDraft(draft.Id)!.Content.AssetIds);
    }

    [AvaloniaFact]
    public async Task Individual_chip_removal_and_limits_and_drop_routing_work()
    {
        using var fixture = new TestStore();
        var workspace = CreateWorkspace(fixture, out _);
        await workspace.AttachImageFilesAsync([CreateTempPng("one.png"), CreateTempPng("two.png")]);

        var doc = Path.Combine(Path.GetTempPath(), "notes.md");
        await File.WriteAllTextAsync(doc, "文本资料");
        await workspace.AttachDroppedPathsAsync([doc]);

        Assert.Equal(3, workspace.PendingAttachments.Count);
        var firstChip = workspace.PendingAttachments[0];
        var secondChip = workspace.PendingAttachments[1];
        secondChip.RemoveCommand.Execute(null);

        Assert.Equal(2, workspace.PendingAttachments.Count);
        Assert.DoesNotContain(workspace.PendingAttachments, chip => chip.Key == secondChip.Key);
        Assert.Same(firstChip, workspace.PendingAttachments[0]);

        workspace.PendingAttachments.ToArray().ToList().ForEach(chip => chip.RemoveCommand.Execute(null));
        Assert.Empty(workspace.PendingAttachments);
        Assert.False(workspace.HasPendingAttachments);

        // Drop an unsupported file type -> rejected with error feedback.
        var badFile = Path.Combine(Path.GetTempPath(), "bad.bin");
        await File.WriteAllBytesAsync(badFile, [1, 2, 3]);
        await workspace.AttachDroppedPathsAsync([badFile]);
        Assert.Empty(workspace.PendingAttachments);
        Assert.True(workspace.IsStatusError);
        Assert.Contains("仅支持", workspace.StatusMessage, StringComparison.Ordinal);

        // Reference doc limit of 3 enforced.
        var docs = Enumerable.Range(0, 5).Select(i => CreateTempText($"doc-{i}.md", "内容 " + i)).ToArray();
        await workspace.AttachReferenceFilesAsync(docs);
        Assert.Equal(3, workspace.PendingAttachments.Count(chip => chip.IsDocument));
        Assert.True(workspace.IsStatusError);
    }

    [AvaloniaFact]
    public async Task Clipboard_bitmap_and_chips_render_in_composer_and_remove_via_ui_command()
    {
        using var fixture = new TestStore();
        var workspace = CreateWorkspace(fixture, out _, bitmapSaver: new FakeBitmapSaver(Convert.FromBase64String(OnePixelPngBase64)));
        var bytes = Convert.FromBase64String(OnePixelPngBase64);
        using (var bitmap = new Bitmap(new MemoryStream(bytes)))
        {
            await workspace.AttachClipboardImageAsync(bitmap);
        }

        Assert.True(workspace.PendingAttachments.Count == 1, workspace.StatusMessage);
        Assert.Equal("粘贴的图片.png", workspace.PendingAttachments[0].Name);

        var refDoc = CreateTempText("ref.md", "正文资料");
        await workspace.AttachReferenceFilesAsync([refDoc]);

        var main = new MainViewModel(workspace, new PublishHistoryViewModel(fixture.Store, new PublishService(fixture.Store, new NullRunner()), new FakeInteractions()),
            new SettingsViewModel(new Moko.Infrastructure.KeychainSecretStore(), new NullTransport(), new FakeInteractions()),
            new DiagnosticsViewModel(new SerialRunner(), new NullExecutor(), new FakeInteractions()));
        var window = new Moko.Desktop.MainWindow { DataContext = main, Width = 1200, Height = 800 };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var conversation = window.GetVisualDescendants().OfType<ConversationView>().First(c => IsVisibleInTree(c));
        var chips = conversation.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("chip")).ToArray();
        Assert.Equal(2, chips.Length);
        Assert.NotNull(chips[0].GetVisualDescendants().OfType<Image>().FirstOrDefault(i => i.IsVisible));

        var removeButton = chips[1].GetVisualDescendants().OfType<Button>().First(b => b.GetVisualDescendants().OfType<Moko.Desktop.Controls.IconView>().Any(i => i.IconName == "close"));
        Assert.NotNull(removeButton.Command);
        removeButton.Command!.Execute(removeButton.CommandParameter);
        Dispatcher.UIThread.RunJobs();
        Assert.True(workspace.PendingAttachments.Count == 1, workspace.StatusMessage);
        Assert.Equal("粘贴的图片.png", workspace.PendingAttachments[0].Name);
        window.Close();
    }

    private static CreativeWorkspaceViewModel CreateWorkspace(TestStore fixture, out FakeInteractions interactions, IChatModel? model = null, Moko.Desktop.Services.IBitmapFileSaver? bitmapSaver = null)
    {
        interactions = new FakeInteractions();
        return new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, model ?? new FakeChatModel(), CreativeSkill.Load()),
            new PublishService(fixture.Store, new NullRunner()), interactions, bitmapSaver);
    }

    private sealed class FakeBitmapSaver(byte[] bytes) : Moko.Desktop.Services.IBitmapFileSaver
    {
        public void Save(Bitmap bitmap, string path) => File.WriteAllBytes(path, bytes);
    }

    private static string CreateTempPng(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + "-" + name);
        File.WriteAllBytes(path, Convert.FromBase64String(OnePixelPngBase64));
        return path;
    }

    private static string CreateTempText(string name, string content)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + "-" + name);
        File.WriteAllText(path, content);
        return path;
    }

    private static bool IsVisibleInTree(Avalonia.Visual visual)
        => visual.IsVisible && (visual.GetVisualParent() is not Avalonia.Visual parent || IsVisibleInTree(parent));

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
