using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moko.Application;
using Moko.Desktop;
using Moko.Desktop.Services;
using Moko.Desktop.ViewModels;
using Moko.Desktop.Views;
using System.Text.Json.Nodes;
using Moko.Domain;
using Moko.Infrastructure;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class PublicActionCardUiTests
{
    [Fact]
    public void UiPreferences_persists_public_like_collect_no_confirm_and_preserves_other_keys()
    {
        var path = Path.Combine(Path.GetTempPath(), $"moko-pref-{Guid.NewGuid():N}.json");
        try
        {
            UiPreferences.SaveThemeMode("Dark", path);
            Assert.False(UiPreferences.LoadPublicLikeCollectNoConfirm(path)); // 默认 false

            UiPreferences.SavePublicLikeCollectNoConfirm(true, path);
            Assert.True(UiPreferences.LoadPublicLikeCollectNoConfirm(path));
            Assert.Equal("Dark", UiPreferences.LoadThemeMode(path)); // 不覆盖其他键
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void SettingsViewModel_loads_and_saves_public_no_confirm_toggle()
    {
        var saved = new List<bool>();
        var vm = new SettingsViewModel(new FakeKeyStore(), new NullTransport(), new FakeInteractions(),
            loadPublicLikeCollectNoConfirm: () => false,
            savePublicLikeCollectNoConfirm: v => saved.Add(v));
        Assert.False(vm.IsPublicLikeCollectNoConfirm);
        Assert.Empty(saved); // 初始化不应触发写入回调

        vm.IsPublicLikeCollectNoConfirm = true;
        Assert.Equal(new[] { true }, saved);
    }

    [AvaloniaFact]
    public void SettingsView_renders_public_no_confirm_checkbox()
    {
        var vm = new SettingsViewModel(new FakeKeyStore(), new NullTransport(), new FakeInteractions(),
            loadPublicLikeCollectNoConfirm: () => true,
            savePublicLikeCollectNoConfirm: _ => { });
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Content = view };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var box = window.GetVisualDescendants().OfType<CheckBox>().FirstOrDefault(c => c.Name == "PublicLikeCollectNoConfirmCheckBox");
        Assert.NotNull(box);
        Assert.True(box!.IsChecked == true);

        box.IsChecked = false;
        Assert.False(vm.IsPublicLikeCollectNoConfirm);
        window.Close();
    }

    [Fact]
    public async Task PublicActionCardViewModel_confirm_and_cancel_behave_safely()
    {
        var executed = new List<(string Token, string? Text)>();
        var cancelled = new List<string>();
        var info = new PublicActionCardInfo("pe_test", "public_like_collect", "确认点赞这篇公域笔记？", "笔记 abc", "", false, "acc1", DateTimeOffset.UtcNow.AddMinutes(10));
        var vm = new PublicActionCardViewModel(info,
            (token, text, _) =>
            {
                executed.Add((token, text));
                return Task.FromResult(new CommentActionResult(true, "changed", "已完成点赞并回读确认。"));
            },
            token => cancelled.Add(token));

        Assert.True(vm.CanConfirm);
        Assert.Contains("确认票据有效至", vm.ExpiresText);
        await vm.ConfirmCommand.ExecuteAsync(null);
        Assert.Single(executed);
        Assert.True(vm.IsTerminal);
        Assert.False(vm.CanConfirm);
        Assert.Contains("已完成点赞", vm.StatusText);

        // 已进入终态后再点取消只关闭卡片，不重复消费票据
        var closedCount = 0;
        vm.Closed += (_, _) => closedCount++;
        vm.CancelCommand.Execute(null);
        Assert.Equal(1, closedCount);
        Assert.Empty(cancelled);

        // 新卡片取消时调用后端作废票据
        var vm2 = new PublicActionCardViewModel(info with { Token = "pe_test2" },
            (_, _, _) => Task.FromResult(new CommentActionResult(true, "ok", "ok")),
            token => cancelled.Add(token));
        vm2.CancelCommand.Execute(null);
        Assert.Equal(new[] { "pe_test2" }, cancelled);
    }

    [AvaloniaFact]
    public async Task Workspace_agent_turn_renders_public_confirmation_card_in_conversation_view()
    {
        var noteId = "6b0fd40b000000003201d001";
        using var fixture = new TestStore();
        var registry = PlatformCatalog.CreateRegistry();
        var exec = new FakeEffectExecutor();
        var executedTokens = new List<string>();
        var model = new FakeChatModel(
            [new ToolCallDelta(new ModelToolCall("c1", "set_note_like", new JsonObject { ["note_id"] = noteId }))],
            [new TextDelta("已为你准备点赞确认卡，请点击确认。")]);
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load(), registry, null, exec, new SemaphoreSlim(1, 1));
        var publish = new PublishService(fixture.Store, new NoopPublishRunner());
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets, agent, publish, new FakeInteractions(),
            platforms: registry,
            executePublicActionTicket: (token, text, _) =>
            {
                executedTokens.Add(token);
                return Task.FromResult(new CommentActionResult(true, "changed", "已确认执行点赞。"));
            },
            cancelPublicActionTicket: _ => { });

        workspace.Composer = "帮我给这篇笔记点赞";
        await workspace.SendCommand.ExecuteAsync(null);
        for (var i = 0; i < 40 && workspace.PublicActionCards.Count == 0; i++)
        {
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();
        }
        Dispatcher.UIThread.RunJobs();

        Assert.Single(workspace.PublicActionCards);
        Assert.True(workspace.HasPublicActionCards);
        Assert.Empty(exec.Actions); // 模型跑完也还没点浏览器

        var main = new MainViewModel(workspace, new PublishHistoryViewModel(fixture.Store, publish, new FakeInteractions()),
            new SettingsViewModel(new FakeKeyStore(), new NullTransport(), new FakeInteractions()),
            new DiagnosticsViewModel(new SerialRunner(), exec, new FakeInteractions()));
        var window = new MainWindow { DataContext = main, Width = 1440, Height = 900 };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        Assert.Contains(window.GetVisualDescendants().OfType<PublicActionCardView>(), v => v.IsEffectivelyVisible);

        var cardVm = workspace.PublicActionCards[0];
        await cardVm.ConfirmCommand.ExecuteAsync(null);
        Assert.Single(executedTokens);
        Assert.True(cardVm.IsTerminal);

        cardVm.CancelCommand.Execute(null);
        Assert.Empty(workspace.PublicActionCards);
        window.Close();
    }

    [Fact]
    public async Task Editable_comment_card_passes_user_edited_text_to_executor()
    {
        string? receivedText = null;
        var info = new PublicActionCardInfo("pc_edit", "public_comment", "确认发布公域评论？", "笔记 abc", "模型初稿", true, "acc1", DateTimeOffset.UtcNow.AddMinutes(10));
        var vm = new PublicActionCardViewModel(info,
            (_, text, _) =>
            {
                receivedText = text;
                return Task.FromResult(new CommentActionResult(true, "verified_sent", "已发送"));
            }, _ => { });

        Assert.True(vm.EditableText);
        vm.InputText = "用户在确认卡改写的文案";
        await vm.ConfirmCommand.ExecuteAsync(null);
        Assert.Equal("用户在确认卡改写的文案", receivedText);
        Assert.True(vm.IsTerminal);

        // 空白文本在前端直接拦截，不进入执行器消费票据
        var vmBlank = new PublicActionCardViewModel(info with { Token = "pc_blank" }, (_, _, _) => Task.FromResult(new CommentActionResult(true, "ok", "ok")), _ => { });
        vmBlank.InputText = "   ";
        await vmBlank.ConfirmCommand.ExecuteAsync(null);
        Assert.False(vmBlank.IsTerminal);
        Assert.True(vmBlank.CanConfirm);
    }

    private sealed class NoopPublishRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) =>
            Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Failed, AdapterState.Create("x"), "noop", [], []));
    }

    private sealed class FakeKeyStore : IApiKeyStore
    {
        public bool IsConfigured() => false;
        public void SaveApiKey(string apiKey) { }
        public void Clear() { }
    }

    private sealed class NullTransport : IObservationTransport
    {
        public bool IsConnected => false;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
