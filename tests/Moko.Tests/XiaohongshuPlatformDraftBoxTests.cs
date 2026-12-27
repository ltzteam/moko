using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuPlatformDraftBoxTests
{
    [Fact]
    public async Task Save_only_mode_clicks_save_draft_and_never_touches_publish_button()
    {
        var adapter = new XiaohongshuAdapter();
        var sim = new DraftBoxSimulator();
        var image = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(image, [1, 2, 3]);
        try
        {
            var draft = MakeDraft(image, "save_only");
            var result = await new SerialRunner().RunAsync(adapter, sim, draft, CancellationToken.None);

            Assert.Equal(PublishTaskStatus.Succeeded, result.Status);
            Assert.Contains("草稿", result.Message, StringComparison.Ordinal);
            Assert.Contains("未发布", result.Message, StringComparison.Ordinal);
            Assert.Equal(1, sim.SaveClicks);
            Assert.Equal(0, sim.PublishClicks);
            Assert.DoesNotContain(result.Events, e => e.Kind == "action_started" && e.Detail["committing"]?.GetValue<bool>() == true);
        }
        finally { File.Delete(image); }
    }

    [Fact]
    public async Task Save_draft_landing_on_publish_success_is_flagged_for_human()
    {
        var adapter = new XiaohongshuAdapter();
        var sim = new DraftBoxSimulator(saveCausesPublishSuccess: true);
        var image = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(image, [1, 2, 3]);
        try
        {
            var result = await new SerialRunner().RunAsync(adapter, sim, MakeDraft(image, "save_only"), CancellationToken.None);
            Assert.Equal(PublishTaskStatus.NeedsHuman, result.Status);
            Assert.Equal(0, sim.PublishClicks);
        }
        finally { File.Delete(image); }
    }

    [Fact]
    public async Task Restore_draft_matches_unique_item_verifies_fingerprint_and_stops_before_publish()
    {
        var adapter = new XiaohongshuAdapter();
        var sim = new DraftBoxSimulator();
        var draft = MakeDraft("/tmp/unused.png", "restore_draft", title: "平台草稿标题", body: "平台草稿正文", images: 1, extraConfig: new JsonObject
        {
            ["restore_draft_title"] = "平台草稿标题",
            ["restore_draft_body"] = "平台草稿正文",
            ["restore_draft_image_count"] = 1,
            ["stop_at_review"] = true,
        });
        draft = draft with { AssetIds = [] };
        var result = await new SerialRunner().RunAsync(adapter, sim, draft, CancellationToken.None);

        Assert.Equal(PublishTaskStatus.NeedsHuman, result.Status);
        Assert.Contains("草稿", result.Message, StringComparison.Ordinal);
        Assert.Equal(0, sim.PublishClicks);
        Assert.Equal(1, sim.DraftItemClicks);
        Assert.False(sim.Committed);
    }

    [Fact]
    public async Task Restore_draft_ambiguous_match_or_account_change_requires_human_without_loading()
    {
        var adapter = new XiaohongshuAdapter();
        var ambiguous = new DraftBoxSimulator(duplicateDraftItems: true);
        var baseDraft = MakeDraft("", "restore_draft", extraConfig: new JsonObject
        {
            ["restore_draft_title"] = "平台草稿标题",
            ["restore_draft_body"] = "平台草稿正文",
            ["restore_draft_image_count"] = 1,
        }) with
        { AssetIds = [] };
        var r1 = await new SerialRunner().RunAsync(adapter, ambiguous, baseDraft, CancellationToken.None);
        Assert.Equal(PublishTaskStatus.NeedsHuman, r1.Status);
        Assert.Equal(0, ambiguous.DraftItemClicks);
        Assert.Equal(0, ambiguous.PublishClicks);

        var accountChange = new DraftBoxSimulator(changeAccountInBox: true);
        var r2 = await new SerialRunner().RunAsync(adapter, accountChange, baseDraft, CancellationToken.None);
        Assert.Equal(PublishTaskStatus.NeedsHuman, r2.Status);
        Assert.Equal(0, accountChange.DraftItemClicks);
        Assert.Equal(0, accountChange.PublishClicks);
    }

    [Fact]
    public async Task Publish_task_runner_save_draft_async_keeps_local_draft_status_draft()
    {
        using var fixture = new TestStore();
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        var asset = fixture.Store.RegisterAsset(path, "a.png", "image/png", 3);
        var session = fixture.Store.CreateSession("运行器保存草稿");
        var draft = fixture.Store.CreateDraft(session.Id, new DraftContent("保存草稿标题", "保存草稿正文", [], [asset.Id]), PlatformIds.Xiaohongshu);

        var runner = new PublishTaskRunner(fixture.Store, new SerialRunner(), new DraftBoxSimulator(), new Dictionary<string, IPlatformAdapter> { ["xiaohongshu"] = new XiaohongshuAdapter() });
        var result = await runner.SaveDraftToPlatformAsync(draft.Id, draft.Revision, CancellationToken.None);

        Assert.Equal(PublishTaskStatus.Succeeded, result.Status);
        Assert.Contains("草稿", result.Message, StringComparison.Ordinal);
        var after = fixture.Store.GetDraft(draft.Id)!;
        Assert.Equal(DraftStatus.Draft, after.Status);
        Assert.Null(after.PublishedUrl);
        File.Delete(path);
    }

    [Fact]
    public void Selectors_and_sensing_cover_save_draft_and_draft_box_with_commit_protection()
    {
        var adapter = new XiaohongshuAdapter();
        var profile = ((IPlatformSensingProvider)adapter).SensingProfile;
        var keys = ((IPlatformSelectorSource)adapter).Selectors.Select(s => s.Key).ToHashSet();
        foreach (var key in new[] { "xhs.save_draft", "xhs.draft_saved", "xhs.draft_box_trigger", "xhs.draft_box_item" }) Assert.Contains(key, keys);
        Assert.DoesNotContain("xhs.save_draft", profile.ProtectedCommitSelectorKeys);
        Assert.NotEmpty(profile.ProtectedCommitSelectors);
        Assert.DoesNotContain(profile.Features.Where(f => f.FinalSubmitSelectorKeys.Contains("xhs.save_draft")), f => true);
        Assert.Contains(profile.Features, f => f.Id == "compose.save_draft");
    }

    [Fact]
    public async Task Publish_service_save_draft_guards_status_and_revision_and_invokes_runner_only_for_save()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("服务门禁");
        var draft = fixture.Store.CreateDraft(session.Id, new DraftContent("标题", "正文", [], []), PlatformIds.Xiaohongshu);
        var fake = new SaveOnlyTaskRunner();
        var service = new PublishService(fixture.Store, fake);

        await Assert.ThrowsAsync<RevisionConflictException>(() => service.SaveDraftToPlatformAsync(draft.Id, draft.Revision + 5, CancellationToken.None));
        var result = await service.SaveDraftToPlatformAsync(draft.Id, draft.Revision, CancellationToken.None);
        Assert.Equal(PublishTaskStatus.Succeeded, result.Status);
        Assert.Equal(1, fake.SaveCalls);
        Assert.Equal(0, fake.ExecuteCalls);
        Assert.Equal(DraftStatus.Draft, fixture.Store.GetDraft(draft.Id)!.Status);
    }

    private sealed class SaveOnlyTaskRunner : IPublishTaskRunner
    {
        public int SaveCalls { get; private set; }
        public int ExecuteCalls { get; private set; }

        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken)
        {
            ExecuteCalls++;
            return Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "", [], []));
        }

        public Task<PublishTaskResult> SaveDraftToPlatformAsync(Guid draftId, long expectedRevision, CancellationToken cancellationToken)
        {
            SaveCalls++;
            return Task.FromResult(new PublishTaskResult(Guid.NewGuid(), "xiaohongshu", PublishTaskStatus.Succeeded, AdapterState.Create("save_draft_confirm"), "已保存到小红书平台草稿箱（未发布）", [], []));
        }
    }

    [Fact]
    public async Task Runner_restore_method_wires_restore_mode_from_local_draft_and_keeps_status_draft()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("运行器恢复草稿");
        var draft = fixture.Store.CreateDraft(session.Id, new DraftContent("平台草稿标题", "平台草稿正文", [], []), PlatformIds.Xiaohongshu);
        var sim = new DraftBoxSimulator();
        var runner = new PublishTaskRunner(fixture.Store, new SerialRunner(), sim, new Dictionary<string, IPlatformAdapter> { ["xiaohongshu"] = new XiaohongshuAdapter() });

        var result = await runner.RestoreDraftFromPlatformAsync(draft.Id, draft.Revision, publishAfterRestore: false, CancellationToken.None);
        Assert.Equal(PublishTaskStatus.NeedsHuman, result.Status);
        Assert.Equal(1, sim.DraftItemClicks);
        Assert.Equal(0, sim.PublishClicks);
        Assert.Equal(DraftStatus.Draft, fixture.Store.GetDraft(draft.Id)!.Status);
    }

    private static PublishDraft MakeDraft(string imagePath, string mode, string title = "测试标题", string body = "测试正文", int images = 1, JsonObject? extraConfig = null)
    {
        var config = extraConfig?.DeepClone().AsObject() ?? new JsonObject();
        config["platform_draft_mode"] = mode;
        config["account_id"] = "user-1";
        config["red_id"] = "red-1";
        return new PublishDraft("d1", "xiaohongshu", 1, 1, title, body, imagePath.Length > 0 ? [imagePath] : [], [], config);
    }

    private sealed class DraftBoxSimulator(bool saveCausesPublishSuccess = false, bool duplicateDraftItems = false, bool changeAccountInBox = false) : IEffectExecutor
    {
        private bool _boxOpen;
        private bool _draftLoaded;
        private bool _saveToast;
        private bool _publishSuccess;
        private bool _userIdChanged;
        private bool _uploaded;
        private string _title = "";
        private string _body = "";

        public int SaveClicks { get; private set; }
        public int PublishClicks { get; private set; }
        public int DraftItemClicks { get; private set; }
        public bool Committed { get; private set; }

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            var targetUrl = _publishSuccess ? "https://creator.xiaohongshu.com/publish/success" : null;
            var basePage = JsonSerializer.Deserialize<Observation>(
                File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-editor.json")), MokoJson.Options)!;
            var page = targetUrl is null ? basePage with { TabId = 9 } : basePage with { TabId = 9, Url = targetUrl };
            var uid = _userIdChanged ? "changed-user" : "user-1";
            page.Storage["USER_INFO_FOR_BIZ"] = $"{{\"userId\":\"{uid}\",\"redId\":\"red-1\"}}";

            if (_publishSuccess)
            {
                page.Elements.Add(new ElementSnapshot { Key = "xhs.success", Text = "发布成功", Visible = true, Enabled = true, Safe = true });
                return Task.FromResult(page);
            }

            page.Elements.Single(e => e.Key == "xhs.title").Value = _draftLoaded ? "平台草稿标题" : _title;
            page.Elements.Single(e => e.Key == "xhs.body").Value = _draftLoaded ? "平台草稿正文" : _body;
            if (_uploaded || _draftLoaded)
                page.Elements.Add(new ElementSnapshot { Key = "xhs.preview", Text = "blob:1", Attributes = { ["src"] = "blob:1" }, Visible = true, Enabled = true, Safe = true });

            page.Elements.Add(new ElementSnapshot { Key = "xhs.save_draft", Role = "button", Text = "暂存离开", Visible = true, Enabled = true, Safe = true });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.draft_box_trigger", Role = "button", Text = _boxOpen ? "草稿箱（已打开）" : "草稿箱", Visible = true, Enabled = true, Safe = true });
            if (_boxOpen)
            {
                page.Elements.Add(new ElementSnapshot { Key = "xhs.draft_box_item", Text = "完全无关的其他草稿", Visible = true, Enabled = true, Safe = true, Attributes = { ["data-draft-id"] = "other" } });
                page.Elements.Add(new ElementSnapshot { Key = "xhs.draft_box_item", Text = "平台草稿标题 摘要预览", Visible = true, Enabled = true, Safe = true, Attributes = { ["data-draft-id"] = "d1" } });
                if (duplicateDraftItems)
                    page.Elements.Add(new ElementSnapshot { Key = "xhs.draft_box_item", Text = "平台草稿标题 第二份同名", Visible = true, Enabled = true, Safe = true, Attributes = { ["data-draft-id"] = "d2" } });
            }
            if (_saveToast)
                page.Elements.Add(new ElementSnapshot { Key = "xhs.draft_saved", Text = "草稿保存成功", Visible = true, Enabled = true, Safe = true });
            return Task.FromResult(page);
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            if (action.Kind == ActionType.UploadFiles) _uploaded = true;
            if (action.Kind == ActionType.PasteText && action.Target == "xhs.title") _title = action.Text ?? "";
            if (action.Kind == ActionType.PasteText && action.Target == "xhs.body") _body = action.Text ?? "";
            if (action.Kind == ActionType.Click)
            {
                var target = action.Target ?? "";
                if (target.StartsWith("xhs.save_draft", StringComparison.Ordinal))
                {
                    SaveClicks++;
                    if (saveCausesPublishSuccess) _publishSuccess = true; else _saveToast = true;
                }
                else if (target == "xhs.draft_box_trigger")
                {
                    _boxOpen = true;
                    if (changeAccountInBox) _userIdChanged = true;
                }
                else if (target.StartsWith("xhs.draft_box_item", StringComparison.Ordinal))
                {
                    DraftItemClicks++;
                    _boxOpen = false;
                    _draftLoaded = true;
                }
                else if (target == "xhs.publish" || target == "xhs.publish_host")
                {
                    PublishClicks++;
                    if (action.Committing) Committed = true;
                }
            }
            if (action.Committing && action.Kind != ActionType.Click) Committed = true;
            return Task.CompletedTask;
        }
    }
}
