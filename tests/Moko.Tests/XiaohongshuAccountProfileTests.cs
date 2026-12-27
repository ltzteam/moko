using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Moko.Desktop;
using Moko.Desktop.ViewModels;
using Moko.Desktop.Views;
using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuAccountProfileTests
{
    [Fact]
    public void Account_profile_crud_persists_without_schedule_defaults_and_refuses_delete_while_bound()
    {
        using var fixture = new TestStore();
        var now = DateTimeOffset.UtcNow;
        var profileA = new PlatformAccountProfile("user-a", "red-a", "账号A昵称", "矩阵A", new PlatformDraftOptions
        {
            Visibility = "private",
            OriginalDeclaration = true,
            CollectionName = "A合集",
            ScheduleEnabled = true,
            ScheduleTime = now.AddHours(2),
        }, now, now);
        fixture.Store.SaveAccountProfile(profileA);
        var savedA = fixture.Reopen().GetAccountProfile("xiaohongshu", "user-a")!;
        Assert.Equal("矩阵A", savedA.Remark);
        Assert.Equal("private", savedA.DefaultOptions?.Visibility);
        Assert.False(savedA.DefaultOptions?.ScheduleEnabled ?? true, "账号默认偏好不应保存具体定时时间");

        var profileB = new PlatformAccountProfile("user-b", "red-b", "账号B昵称", null, null, now, now);
        fixture.Store.SaveAccountProfile(profileB);
        Assert.Equal(2, fixture.Store.ListAccountProfiles("xiaohongshu").Count);

        // 绑定草稿后拒绝删除该档案
        var session = fixture.Store.CreateSession("绑定账号");
        var draft = fixture.Store.CreateDraft(session.Id, new DraftContent("标题", "正文", [], [], new PlatformDraftOptions { TargetAccountId = "user-a" }), PlatformIds.Xiaohongshu);
        Assert.Equal("user-a", fixture.Store.GetDraft(draft.Id)!.Content.Options?.TargetAccountId);
        Assert.Throws<InvalidOperationException>(() => fixture.Store.DeleteAccountProfile("xiaohongshu", "user-a"));

        // 解绑后可删除
        fixture.Store.UpdateDraft(draft.Id, draft.Revision, draft.Content with { Options = draft.Content.Options! with { TargetAccountId = null } }, DraftChangeKind.Manual, "解绑", false);
        fixture.Store.DeleteAccountProfile("xiaohongshu", "user-a");
        Assert.Null(fixture.Store.GetAccountProfile("xiaohongshu", "user-a"));
    }

    [Fact]
    public void Applying_account_defaults_preserves_user_customized_fields_and_schedule()
    {
        var current = new PlatformDraftOptions
        {
            ScheduleEnabled = true,
            ScheduleTime = DateTimeOffset.UtcNow.AddHours(3),
            Visibility = null,
            Location = "用户手改的地点",
            CoverAssetId = Guid.NewGuid(),
        };
        var defaults = new PlatformDraftOptions { Visibility = "private", OriginalDeclaration = true, CollectionName = "默认合集", ScheduleEnabled = true, ScheduleTime = DateTimeOffset.UtcNow.AddHours(1) };
        var merged = AccountBindingRules.ApplyDefaults(current, defaults, "user-b");

        Assert.Equal("user-b", merged.TargetAccountId);
        Assert.Equal("private", merged.Visibility);
        Assert.True(merged.OriginalDeclaration);
        Assert.Equal("默认合集", merged.CollectionName);
        Assert.Equal(current.Location, merged.Location);
        Assert.Equal(current.CoverAssetId, merged.CoverAssetId);
        Assert.True(merged.ScheduleEnabled);
        Assert.Equal(current.ScheduleTime, merged.ScheduleTime);

        // 档案未配置默认可见范围时不覆盖草稿已有选择
        var keepVis = AccountBindingRules.ApplyDefaults(current with { Visibility = "friends" }, new PlatformDraftOptions { OriginalDeclaration = true }, "user-c");
        Assert.Equal("friends", keepVis.Visibility);
        Assert.True(keepVis.OriginalDeclaration);
    }

    [Theory]
    [InlineData("preflight")]
    [InlineData("review")]
    [InlineData("confirm")]
    public void Account_switch_logout_or_storage_key_conflict_stops_immediately_in_all_three_phases(string step)
    {
        var adapter = new XiaohongshuAdapter();
        var draft = new PublishDraft("da", "xiaohongshu", 1, 1, "测试标题", "测试正文", ["/tmp/a.png"], [], new JsonObject
        {
            ["account_id"] = "user-a",
            ["red_id"] = "red-a",
        });
        var state = adapter.InitialState(draft) with { Step = step };

        // 1. 直接切换到另一个账号
        var wrongUser = BasePage();
        wrongUser.Storage["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-b\",\"redId\":\"red-b\"}";
        var d1 = adapter.Next(state, wrongUser);
        Assert.Equal(DecisionType.NeedsHuman, d1.Type);
        Assert.Null(d1.Action);

        // 2. 退出登录（storage 完全缺失）：Review 与 preflight 也必须立即停
        var loggedOut = BasePage();
        loggedOut.Storage.Clear();
        var d2 = adapter.Next(state, loggedOut);
        Assert.Equal(DecisionType.NeedsHuman, d2.Type);
        Assert.Null(d2.Action);

        // 3. storage 多 key userId 不一致（ReadAccount 返回 null）
        var conflict = BasePage();
        conflict.Storage["USER_INFO"] = "{\"user\":{\"value\":{\"userId\":\"user-other\"}}}";
        var d3 = adapter.Next(state, conflict);
        Assert.Equal(DecisionType.NeedsHuman, d3.Type);
        Assert.Null(d3.Action);

        // 确认没有任何动作携带 Committing
        foreach (var d in new[] { d1, d2, d3 }) Assert.False(d.Action?.Committing ?? false);
    }

    [Fact]
    public async Task Publish_task_runner_binds_target_account_and_preflight_passes_when_matching()
    {
        using var fixture = new TestStore();
        var now = DateTimeOffset.UtcNow;
        fixture.Store.SaveAccountProfile(new PlatformAccountProfile("user-bound", "red-bound", "绑定账号", "主号", new PlatformDraftOptions { Visibility = "public" }, now, now));
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        var asset = fixture.Store.RegisterAsset(path, "a.png", "image/png", 3);
        var session = fixture.Store.CreateSession("目标账号执行");
        var draft = fixture.Store.CreateDraft(session.Id, new DraftContent("标题", "正文", [], [asset.Id],
            new PlatformDraftOptions { TargetAccountId = "user-bound", Visibility = "public" }), PlatformIds.Xiaohongshu);
        var batch = fixture.Store.PrepareBatch(draft.CreationId, [draft.Id]);
        var task = fixture.Store.ConfirmBatchPublish(batch.Batch.Id, [batch.Confirmations.Single().Id]).Single();

        // 页面登录的是另一个账号 -> 状态机应在 preflight 阶段 NeedsHuman，绝不点击发布
        var exec = new WrongAccountPageExecutor("user-someone-else", "red-other");
        var runner = new PublishTaskRunner(fixture.Store, new SerialRunner(), exec, new Dictionary<string, IPlatformAdapter> { ["xiaohongshu"] = new XiaohongshuAdapter() });
        var result = await runner.ExecuteAsync(task, CancellationToken.None);
        Assert.Equal(PublishTaskStatus.NeedsHuman, result.Status);
        Assert.DoesNotContain(exec.Actions, a => a.Committing || a.Kind == ActionType.UploadFiles);

        // 换为页面登录目标绑定账号 -> 可通过 preflight 进入上传并发布成功
        var matchingExec = new WrongAccountPageExecutor("user-bound", "red-bound");
        var runner2 = new PublishTaskRunner(fixture.Store, new SerialRunner(), matchingExec, new Dictionary<string, IPlatformAdapter> { ["xiaohongshu"] = new XiaohongshuAdapter() });
        var result2 = await runner2.ExecuteAsync(task, CancellationToken.None);
        Assert.True(result2.Status == PublishTaskStatus.Succeeded, $"{result2.Status}: {result2.Message}");
        Assert.Equal(1, matchingExec.UploadCount);
        File.Delete(path);
    }

    [Fact]
    public async Task Creative_tools_bind_target_account_with_profile_defaults()
    {
        using var fixture = new TestStore();
        var now = DateTimeOffset.UtcNow;
        fixture.Store.SaveAccountProfile(new PlatformAccountProfile("user-k", "red-k", "K号", null, new PlatformDraftOptions { Visibility = "friends", OriginalDeclaration = true }, now, now));
        var session = fixture.Store.CreateSession("AI绑号");
        var tools = new CreativeTools(fixture.Store, fixture.Creations, session.Id, new HashSet<Guid>(), Moko.Desktop.Services.PlatformCatalog.CreateRegistry());
        var json = await tools.ExecuteAsync(new ModelToolCall("1", "create_draft", new JsonObject
        {
            ["platform"] = "xiaohongshu",
            ["title"] = "账号草稿",
            ["body"] = "正文",
            ["target_account_id"] = "user-k",
        }), CancellationToken.None);
        var id = Guid.Parse(JsonDocument.Parse(json).RootElement.GetProperty("draft_id").GetString()!);
        var opts = fixture.Store.GetDraft(id)!.Content.Options!;
        Assert.Equal("user-k", opts.TargetAccountId);
        Assert.Equal("friends", opts.Visibility);
        Assert.True(opts.OriginalDeclaration);
    }

    [AvaloniaFact]
    public async Task Canvas_account_binding_applies_defaults_saves_and_shows_manual_switch_hint()
    {
        using var fixture = new TestStore();
        var now = DateTimeOffset.UtcNow;
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()),
            new PublishService(fixture.Store, new NullTaskRunner62()), new FakeInteractions());
        var session = fixture.Store.CreateSession("画布账号绑定");
        var draft = fixture.Store.CreateDraft(session.Id, new DraftContent("标题", "正文", [], []), PlatformIds.Xiaohongshu);
        var main = new MainViewModel(workspace, new PublishHistoryViewModel(fixture.Store, new PublishService(fixture.Store, new NullTaskRunner62()), new FakeInteractions()),
            new SettingsViewModel(new Moko.Infrastructure.KeychainSecretStore(), new NullObsTransport62(), new FakeInteractions()),
            new DiagnosticsViewModel(new SerialRunner(), new NullEffectExec62(), new FakeInteractions()));
        var window = new MainWindow { DataContext = main, Width = 1280, Height = 860 };
        window.Show();
        try
        {
            workspace.SaveAccountProfile(new PlatformAccountProfile("user-ui", "red-ui", "UI测试号", "主号备注", new PlatformDraftOptions { Visibility = "private", OriginalDeclaration = true }, now, now));
            await workspace.OpenDraftFromHistoryAsync(draft.Id);
            Dispatcher.UIThread.RunJobs();
            Assert.True(workspace.ShowAccountBindingField);
            Assert.Contains("未绑定", workspace.TargetAccountHint);

            workspace.SelectedTargetAccount = workspace.AccountProfiles.Single(p => p.AccountId == "user-ui");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("private", workspace.SelectedVisibility.Value);
            Assert.True(workspace.EditorOriginalDeclaration);
            Assert.Contains("主号备注", workspace.TargetAccountHint);
            Assert.Contains("手动切换", workspace.TargetAccountHint);

            Assert.True(await workspace.FlushPendingSaveAsync());
            Assert.Equal("user-ui", fixture.Store.GetDraft(draft.Id)!.Content.Options?.TargetAccountId);
        }
        finally
        {
            window.Close();
            workspace.Dispose();
        }
    }

    private sealed class NullTaskRunner62 : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) =>
            Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "", [], []));
    }

    private sealed class NullObsTransport62 : IObservationTransport
    {
        public bool IsConnected => false;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NullEffectExec62 : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static Observation BasePage() => new()
    {
        Url = XiaohongshuAdapter.EditorUrl,
        TabId = 77,
        Storage = new Dictionary<string, string> { ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-a\",\"redId\":\"red-a\"}" },
        Elements =
        [
            new ElementSnapshot { Key = "xhs.title", Role = "textbox", Value = "测试标题", Text = "测试标题", Visible = true, Enabled = true, Safe = true },
            new ElementSnapshot { Key = "xhs.body", Role = "textbox", Value = "测试正文", Text = "测试正文", Visible = true, Enabled = true, Safe = true },
            new ElementSnapshot { Key = "xhs.preview", Text = "blob:1", Attributes = { ["src"] = "blob:1" }, Visible = true, Enabled = true, Safe = true },
            new ElementSnapshot { Key = "xhs.publish", Role = "button", Text = "发布", Visible = true, Enabled = true, Safe = true },
        ],
    };

    private sealed class WrongAccountPageExecutor(string userId, string redId) : IEffectExecutor
    {
        private int _previews;
        private string _title = "";
        private string _body = "";
        private bool _committed;
        public List<BrowserAction> Actions { get; } = [];
        public int UploadCount { get; private set; }

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            if (_committed)
            {
                var done = BasePage() with { Url = "https://creator.xiaohongshu.com/publish/success" };
                done.Storage["USER_INFO_FOR_BIZ"] = $"{{\"userId\":\"{userId}\",\"redId\":\"{redId}\"}}";
                done.Elements.Add(new ElementSnapshot { Key = "xhs.success", Text = "发布成功", Visible = true, Enabled = true, Safe = true });
                return Task.FromResult(done);
            }
            var page = BasePage() with { Storage = new Dictionary<string, string> { ["USER_INFO_FOR_BIZ"] = $"{{\"userId\":\"{userId}\",\"redId\":\"{redId}\"}}" } };
            page.Elements.Add(new ElementSnapshot { Key = "xhs.file", Visible = true, Enabled = true, Safe = true, Attributes = { ["accept"] = "image/*", ["multiple"] = "true" } });
            page.Elements.Single(e => e.Key == "xhs.title").Value = _title;
            page.Elements.Single(e => e.Key == "xhs.body").Value = _body;
            page.Elements.Remove(page.Elements.Single(e => e.Key == "xhs.preview"));
            for (var i = 0; i < _previews; i++) page.Elements.Add(new ElementSnapshot { Key = "xhs.preview", Text = $"blob:{i}", Attributes = { ["src"] = $"blob:{i}" }, Visible = true, Enabled = true, Safe = true });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.visibility_trigger", Text = "公开", Visible = true, Enabled = true, Safe = true });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.visibility_option", Text = "公开 · 所有人可见", Visible = true, Enabled = true, Safe = true, Attributes = { ["aria-checked"] = "true", ["class"] = "visibility-option selected" } });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.schedule_switch", Role = "switch", Visible = true, Enabled = true, Safe = true, Attributes = { ["class"] = "d-switch", ["aria-checked"] = "false" } });
            return Task.FromResult(page);
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            if (action.Kind == ActionType.UploadFiles) { UploadCount++; _previews++; }
            if (action.Kind == ActionType.PasteText && action.Target == "xhs.title") _title = action.Text ?? "";
            if (action.Kind == ActionType.PasteText && action.Target == "xhs.body") _body = action.Text ?? "";
            if (action.Committing) _committed = true;
            return Task.CompletedTask;
        }
    }
}
