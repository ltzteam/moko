using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moko.Application;
using Moko.Desktop.ViewModels;
using Moko.Desktop.Views;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class VideoUploadUiTests
{
    private const string PngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    private static string NewMp4()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp4");
        File.WriteAllBytes(path, XiaohongshuVideoPublishTests.BuildMp4(12.0, 1000));
        return path;
    }

    private static string NewPng()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        File.WriteAllBytes(path, Convert.FromBase64String(PngBase64));
        return path;
    }

    private static (CreativeWorkspaceViewModel Ws, FakeInteractions Interactions, TestStore Fixture) CreateWs()
    {
        var fixture = new TestStore();
        var interactions = new FakeInteractions();
        var ws = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()),
            new PublishService(fixture.Store, new NullRunner()), interactions);
        return (ws, interactions, fixture);
    }

    [AvaloniaFact]
    public async Task Xiaohongshu_video_entry_imports_single_video_shows_placeholder_and_passes_video_validation()
    {
        var (ws, interactions, fixture) = CreateWs();
        await ws.CreateBlankCommand.ExecuteAsync(null);
        Assert.True(ws.CanAddVideo);

        var mp4 = NewMp4();
        try
        {
            interactions.Images = [mp4];
            await ws.AddDraftVideosCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();

            Assert.Single(ws.Assets);
            Assert.True(ws.Assets[0].IsVideo);
            Assert.Null(ws.Assets[0].Image);
            Assert.Equal("视频", ws.Assets[0].PositionText);
            Assert.Empty(ws.CoverAssetChoices);
            Assert.False(ws.IsStatusError, ws.StatusMessage);

            // 草稿应能通过发布前视频校验，且 InitialState 指向视频编辑器
            var draft = fixture.Store.GetDraftBySession(ws.CurrentSessionId!.Value)!;
            var paths = fixture.Store.GetAssets(draft.Content.AssetIds).Select(a => a.Path).ToArray();
            var adapter = new XiaohongshuAdapter();
            var publishDraft = new PublishDraft("dv", "xiaohongshu", 1, draft.Revision, "测试视频标题", "测试视频正文", paths, [], new JsonObject());
            Assert.DoesNotContain(adapter.Validate(publishDraft), i => i.Field == "asset_ids");
            var state = adapter.InitialState(publishDraft);
            Assert.Equal("video", state.Data["note_kind"]?.GetValue<string>());
            Assert.Equal(XiaohongshuAdapter.VideoEditorUrl, state.Data["editor_url"]?.GetValue<string>());
        }
        finally { File.Delete(mp4); }
    }

    [AvaloniaFact]
    public async Task Adding_video_to_image_draft_is_blocked_upfront_with_clear_warning()
    {
        var (ws, interactions, _) = CreateWs();
        await ws.CreateBlankCommand.ExecuteAsync(null);
        var png = NewPng();
        var mp4 = NewMp4();
        try
        {
            interactions.Images = [png];
            await ws.AddDraftImagesCommand.ExecuteAsync(null);
            Assert.Single(ws.Assets);

            interactions.Images = [mp4];
            await ws.AddDraftVideosCommand.ExecuteAsync(null);
            Assert.Single(ws.Assets); // 未导入视频
            Assert.False(ws.Assets[0].IsVideo);
            Assert.True(ws.IsStatusWarning, ws.StatusMessage);
            Assert.True(ws.StatusMessage.Contains("混传") || ws.StatusMessage.Contains("图片"), ws.StatusMessage);
        }
        finally { File.Delete(png); File.Delete(mp4); }
    }

    [AvaloniaFact]
    public async Task Video_draft_blocks_second_video_and_image_and_twitter_disables_video_entry()
    {
        var (ws, interactions, _) = CreateWs();
        await ws.CreateBlankCommand.ExecuteAsync(null);
        var mp4a = NewMp4();
        var mp4b = NewMp4();
        var png = NewPng();
        try
        {
            interactions.Images = [mp4a];
            await ws.AddDraftVideosCommand.ExecuteAsync(null);
            Assert.Single(ws.Assets);
            Assert.True(ws.Assets[0].IsVideo);
            // 视频草稿不应被 MaxMediaCount 图片逻辑误伤或图片规则误报
            Assert.Contains("视频", ws.AssetHintText + ws.AssetCoverHint);

            interactions.Images = [mp4b];
            await ws.AddDraftVideosCommand.ExecuteAsync(null);
            Assert.Single(ws.Assets);
            Assert.True(ws.IsStatusWarning, ws.StatusMessage);

            interactions.Images = [png];
            await ws.AddDraftImagesCommand.ExecuteAsync(null);
            Assert.Single(ws.Assets);
            Assert.True(ws.IsStatusWarning, ws.StatusMessage);

            // 封面下拉不包含视频（上面已断言 CoverAssetChoices 为空，再显式确认）
            Assert.DoesNotContain(ws.CoverAssetChoices, c => c.Label.Contains(".mp4", StringComparison.OrdinalIgnoreCase));
        }
        finally { File.Delete(mp4a); File.Delete(mp4b); File.Delete(png); }

        using var fx = new TestStore();
        var ws2 = new CreativeWorkspaceViewModel(fx.Store, fx.Creations, fx.Assets,
            new CreativeAgent(fx.Store, fx.Creations, new FakeChatModel(), CreativeSkill.Load()),
            new PublishService(fx.Store, new NullRunner()), new FakeInteractions());
        var s = fx.Store.CreateSession("推文");
        fx.Creations.CreateBlank(s.Id, PlatformIds.Twitter);
        await ws2.SelectSessionCommand.ExecuteAsync(s.Id);
        Assert.False(ws2.CanAddVideo);
        Assert.Contains("不支持", ws2.VideoEntryTooltip);
    }

    [AvaloniaFact]
    public async Task Chat_video_attachment_chip_shows_video_badge_and_ui_exposes_video_buttons()
    {
        var (ws, _, _) = CreateWs();
        await ws.CreateBlankCommand.ExecuteAsync(null);
        var mp4 = NewMp4();
        try
        {
            await ws.AttachDroppedPathsAsync([mp4]);
            Assert.Single(ws.PendingAttachments);
            Assert.True(ws.PendingAttachments[0].IsVideo);
            Assert.False(ws.PendingAttachments[0].IsImage);
            Assert.False(ws.PendingAttachments[0].IsDocument);

            var win = new Window { Width = 1400, Height = 900 };
            var root = new StackPanel();
            root.Children.Add(new NoteCanvasView { DataContext = ws });
            var conv = new ConversationView { DataContext = ws };
            root.Children.Add(conv);
            win.Content = root;
            win.Show();
            win.UpdateLayout();

            var noteView = root.Children.OfType<NoteCanvasView>().First();
            var addVideoBtn = noteView.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Content as string == "添加视频");
            Assert.NotNull(addVideoBtn);
            Assert.True(addVideoBtn!.IsEffectivelyVisible);
            Assert.True(addVideoBtn.IsEnabled);

            var mediaBtn = conv.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => (b.Content as string ?? "").Contains("图片") && (b.Command == ws.AddChatImagesCommand));
            Assert.NotNull(mediaBtn);
            Assert.Contains("视频", mediaBtn!.Content as string);
            Assert.Contains("视频", conv.FindControl<TextBox>("ComposerBox")!.Watermark);
            win.Close();
        }
        finally { File.Delete(mp4); }
    }

    private sealed class NullRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken)
            => Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "", [], []));
    }

    [AvaloniaFact]
    public async Task Chat_media_button_actually_allows_picking_video_files()
    {
        var (ws, interactions, _) = CreateWs();
        var mp4 = NewMp4();
        try
        {
            interactions.Images = []; // 图片选择器返回空：证明走的是支持视频的选择器而非纯图片
            interactions.ChatMedia = [mp4];
            await ws.AddChatImagesCommand.ExecuteAsync(null);
            Assert.Equal(1, interactions.PickChatMediaCalls);
            Assert.Single(ws.PendingAttachments);
            Assert.True(ws.PendingAttachments[0].IsVideo);
        }
        finally { File.Delete(mp4); }
    }

    [AvaloniaFact]
    public async Task Over_duration_video_is_rejected_before_import()
    {
        var (ws, interactions, _) = CreateWs();
        await ws.CreateBlankCommand.ExecuteAsync(null);
        var cap = new XiaohongshuAdapter().Capability;
        var longPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp4");
        File.WriteAllBytes(longPath, XiaohongshuVideoPublishTests.BuildMp4(cap.MaxVideoDurationSeconds + 60, 1000));
        try
        {
            interactions.Images = [longPath];
            await ws.AddDraftVideosCommand.ExecuteAsync(null);
            Assert.Empty(ws.Assets);
            Assert.Contains("时长", ws.StatusMessage);
        }
        finally { File.Delete(longPath); }
    }
}
