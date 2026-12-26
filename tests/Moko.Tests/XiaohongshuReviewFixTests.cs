using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuReviewFixTests
{
    [Fact]
    public void Option_pipeline_visits_all_six_stages_in_order_without_skipping()
    {
        var adapter = new XiaohongshuAdapter();
        var when = DateTimeOffset.UtcNow.AddHours(5);
        var display = PlatformScheduleTime.FormatShanghai(when);
        var options = new PlatformDraftOptions
        {
            CoverAssetId = Guid.NewGuid(),
            CollectionName = "系列合集",
            Location = "西湖风景区",
            Visibility = "private",
            OriginalDeclaration = true,
            ScheduleEnabled = true,
            ScheduleTime = when,
        };
        var config = new JsonObject { ["cover_asset_index"] = 0, ["platform_options"] = JsonSerializer.SerializeToNode(options, MokoJson.Options) };
        var page = FullySatisfiedOptionPage();
        page.Elements.Single(e => e.Key == "xhs.publish").Text = "定时发布";
        page.Elements.Add(new ElementSnapshot
        {
            Key = "xhs.schedule_switch",
            Role = "switch",
            Visible = true,
            Enabled = true,
            Safe = true,
            Attributes = { ["class"] = "d-switch checked", ["aria-checked"] = "true" },
        });
        page.Elements.Add(new ElementSnapshot { Key = "xhs.schedule_input", Value = display, Text = display, Visible = true, Enabled = true, Safe = true });

        var state = adapter.InitialState(new PublishDraft("d", "xiaohongshu", 1, 1, "标题", "正文", ["/tmp/a.png"], [], config)) with { Step = "cover" };
        var visited = new List<string> { state.Step };
        for (var i = 0; i < 20 && state.Step != "review"; i++)
        {
            var decision = adapter.Next(state, page);
            Assert.NotEqual(DecisionType.NeedsHuman, decision.Type);
            state = decision.State;
            visited.Add(state.Step);
        }
        Assert.Equal(new[] { "cover", "location", "collection", "visibility", "declarations", "schedule", "review" }, visited);
    }

    [Fact]
    public void Video_validate_still_enforces_option_validations()
    {
        var adapter = new XiaohongshuAdapter();
        var mp4 = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp4");
        File.WriteAllBytes(mp4, [0, 0, 0, 8, (byte)'m', (byte)'o', (byte)'o', (byte)'v']);
        try
        {
            var options = new PlatformDraftOptions
            {
                ScheduleEnabled = true,
                ScheduleTime = DateTimeOffset.UtcNow.AddMinutes(-10),
                OriginalDeclaration = true,
                RepostSource = "某来源",
                CoverCropRatio = "16:9",
            };
            var draft = new PublishDraft("dv", "xiaohongshu", 1, 1, "标题", "正文", [mp4], [], new JsonObject
            {
                ["platform_options"] = JsonSerializer.SerializeToNode(options, MokoJson.Options),
                ["cover_asset_path"] = mp4,
            });
            var issues = adapter.Validate(draft);
            Assert.Contains(issues, i => i.Code == "schedule_time_invalid");
            Assert.Contains(issues, i => i.Code == "declaration_conflict");
        }
        finally { File.Delete(mp4); }
    }

    [Fact]
    public void Video_preflight_does_not_claim_unrelated_existing_video()
    {
        var adapter = new XiaohongshuAdapter();
        var draft = new PublishDraft("dv", "xiaohongshu", 1, 1, "我的标题", "我的正文", ["/tmp/mine.mp4"], [],
            new JsonObject { ["account_id"] = "user-1", ["red_id"] = "red-1" });
        var state = adapter.InitialState(draft) with { Step = "preflight" };
        var otherVideo = new Observation
        {
            Url = XiaohongshuAdapter.VideoEditorUrl,
            Storage = new Dictionary<string, string> { ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-1\",\"redId\":\"red-1\"}" },
            Elements =
            [
                new ElementSnapshot { Key = "xhs.title", Value = "别人的视频标题", Visible = true, Enabled = true, Safe = true },
                new ElementSnapshot { Key = "xhs.body", Value = "别人的正文", Visible = true, Enabled = true, Safe = true },
                new ElementSnapshot { Key = "xhs.video_file", Visible = true, Enabled = true, Safe = true, Attributes = { ["accept"] = "video/mp4" } },
                new ElementSnapshot { Key = "xhs.video_preview", Text = "other", Visible = true, Enabled = true, Safe = true },
            ],
        };
        // 页面上标题是别人的标题（preflight 本身已拦标题不一致）；再测标题为空但已有陌生视频预览且未开定时/续跑依据时不得直接发布
        otherVideo.Elements.Single(e => e.Key == "xhs.title").Value = "";
        otherVideo.Elements.Single(e => e.Key == "xhs.body").Value = "";
        var decision = adapter.Next(state, otherVideo);
        Assert.True(decision.Type == DecisionType.NeedsHuman || decision.Action?.Kind != ActionType.Wait, $"意外决策：{decision.Type} -> {decision.State.Step}");
    }

    [Fact]
    public void Resume_with_mentions_completed_restores_mention_index_and_does_not_reinsert()
    {
        var adapter = new XiaohongshuAdapter();
        var options = new PlatformDraftOptions { Mentions = ["小明"], Location = "西湖风景区" };
        var config = new JsonObject
        {
            ["account_id"] = "user-1",
            ["red_id"] = "red-1",
            ["platform_options"] = JsonSerializer.SerializeToNode(options, MokoJson.Options),
            ["resume_required"] = true,
            ["resume_step"] = "location",
            ["resume_state"] = new JsonObject
            {
                ["upload_index"] = 1,
                ["tab_id"] = 5,
                ["tag_index"] = 0,
                ["topic_count"] = 0,
                ["mention_index"] = 1,
                ["filled_body"] = "正文 @小明",
            },
        };
        var page = new Observation
        {
            Url = XiaohongshuAdapter.EditorUrl,
            TabId = 5,
            Storage = new Dictionary<string, string> { ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-1\",\"redId\":\"red-1\"}" },
            Elements =
            [
                new ElementSnapshot { Key = "xhs.file", Visible = true, Enabled = true, Safe = true, Attributes = { ["accept"] = "image/*" } },
                new ElementSnapshot { Key = "xhs.title", Value = "标题", Visible = true, Enabled = true, Safe = true },
                new ElementSnapshot { Key = "xhs.body", Value = "正文 @小明", Visible = true, Enabled = true, Safe = true, Focused = true, CaretAtEnd = true },
                new ElementSnapshot { Key = "xhs.preview", Text = "src1", Attributes = { ["src"] = "src1" }, Safe = true, Enabled = true },
                new ElementSnapshot { Key = "xhs.mention_node", Text = "@小明", Safe = true, Enabled = true },
            ],
        };
        var draft = new PublishDraft("d", "xiaohongshu", 1, 1, "标题", "正文", ["/tmp/a.png"], [], config);
        var initial = adapter.InitialState(draft) with { Step = "await_editor" };
        var ready = adapter.Next(initial, page);
        Assert.Equal("preflight", ready.State.Step);
        var resumed = adapter.Next(ready.State, page);
        Assert.NotEqual("mentions", resumed.State.Step);
        Assert.Equal("1", resumed.State.Data["mention_index"]?.ToJsonString());
    }

    [Fact]
    public async Task Cancel_schedule_checks_time_and_vanished_row_is_not_reported_as_success()
    {
        var selectors = ((IPlatformSelectorSource)new XiaohongshuAdapter()).Selectors;
        var manager = new ScheduledNoteManager(selectors);
        var tWrongTime = manager.CreateCancelTicket(new CancelScheduleSnapshot("noteX", "目标笔记", "user-1", "2026-12-30 20:00"));
        var execWrongTime = new VanishingCancelSim(rowTime: "2026-12-31 09:00");
        var r1 = await manager.CancelScheduledNoteAsync(tWrongTime.Token, execWrongTime, CancellationToken.None);
        Assert.False(r1.Ok);
        Assert.Equal(0, execWrongTime.CancelClicks);

        var tVanish = manager.CreateCancelTicket(new CancelScheduleSnapshot("noteX", "目标笔记", "user-1", "2026-12-30 20:00"));
        var vanishExec = new VanishingCancelSim(rowTime: "2026-12-30 20:00", vanishOnConfirm: true);
        var r2 = await manager.CancelScheduledNoteAsync(tVanish.Token, vanishExec, CancellationToken.None);
        Assert.False(r2.Ok, "目标行消失时没有正向确认证据，不得谎报取消成功");
    }

    [Fact]
    public async Task Reply_never_overwrites_existing_input_text()
    {
        var selectors = ((IPlatformSelectorSource)new XiaohongshuAdapter()).Selectors;
        var manager = new NoteCommentManager(selectors);
        var ticket = manager.CreateReplyTicket(new ReplyCommentSnapshot("note-1", "c1", "读者", "我的回复", "user-1"));
        var exec = new DirtyReplyInputSim();
        var result = await manager.ReplyToCommentAsync(ticket.Token, exec, CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Equal(0, exec.PasteCount);
        Assert.Equal(0, exec.SubmitClicks);
    }

    [Fact]
    public async Task Comment_reply_tickets_persist_across_instances_and_execute_under_publish_service_gate()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("回复持久化");
        var selectors = ((IPlatformSelectorSource)new XiaohongshuAdapter()).Selectors;
        var tools1 = new CreativeTools(fixture.Store, fixture.Creations, session.Id, new HashSet<Guid>(), Moko.Desktop.Services.PlatformCatalog.CreateRegistry());
        var prep = await tools1.ExecuteAsync(new ModelToolCall("p1", "prepare_comment_reply", new JsonObject
        {
            ["note_id"] = "note-1",
            ["comment_id"] = "c2",
            ["comment_author"] = "读者",
            ["reply_text"] = "你好呀",
            ["account_id"] = "user-1",
        }), CancellationToken.None);
        var token = JsonDocument.Parse(prep).RootElement.GetProperty("confirmation_token").GetString()!;

        // 另一个全新的 Manager/Store 实例凭 token 仍能执行一次（通过 IMokoStore 持久化票据）
        var manager2 = new NoteCommentManager(selectors, fixture.Store);
        var exec1 = new ReplyExecSim();
        var r1 = await manager2.ReplyToCommentAsync(token, exec1, CancellationToken.None);
        Assert.True(r1.Ok, $"{r1.Code}: {r1.Message}");
        Assert.Equal(1, exec1.SubmitClicks);

        var manager3 = new NoteCommentManager(selectors, new Moko.Infrastructure.SqliteMokoStore(fixture.DatabasePath));
        var exec2 = new ReplyExecSim();
        var r2 = await manager3.ReplyToCommentAsync(token, exec2, CancellationToken.None);
        Assert.False(r2.Ok);
        Assert.Equal(0, exec2.SubmitClicks);
    }

    [Fact]
    public async Task New_sensing_reads_refuse_when_browser_gate_busy_without_touching_transport()
    {
        var registry = new PlatformRegistry([new XiaohongshuAdapter()]);
        var transport = new PlatformSensingServiceTests.FakeTransportBridge();
        var gate = new SemaphoreSlim(1, 1);
        await gate.WaitAsync();
        try
        {
            var service = new PlatformSensingService(registry, transport, gate);
            Assert.False((await service.ReadTopicInsightsAsync(new TopicInsightsRequest())).Ok);
            Assert.False((await service.ReadManagedNotesAsync(new ManagedNotesRequest())).Ok);
            Assert.False((await service.ReadNoteMetricsAsync(new NoteMetricsRequest())).Ok);
            Assert.False((await service.ReadNoteCommentsAsync(new NoteCommentsRequest())).Ok);
            Assert.Empty(transport.Observations);
        }
        finally { gate.Release(); }
    }

    [Fact]
    public void Guard_allows_feature_dialog_only_in_matching_step_and_never_security_dialog()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(new PublishDraft("d", "xiaohongshu", 1, 1, "标题", "正文", ["/tmp/a.png"], [], new JsonObject { ["cover_asset_index"] = 0 })) with { Step = "cover" };
        var coverDialog = new Observation
        {
            Url = XiaohongshuAdapter.EditorUrl,
            PageState = new Dictionary<string, JsonNode?> { ["dialog_text"] = "选择封面 裁剪比例 确认" },
            Elements = [new ElementSnapshot { Key = "xhs.cover_edit_trigger", Text = "编辑封面", Role = "button", Visible = true, Enabled = true, Safe = true }],
        };
        var allowed = adapter.Next(state, coverDialog);
        Assert.False(allowed.Type == DecisionType.NeedsHuman && (allowed.Message ?? "").Contains("登录或验证", StringComparison.Ordinal));

        var securityDialog = coverDialog.DeepCopy();
        securityDialog.PageState["dialog_text"] = "安全验证：请完成滑块验证";
        Assert.Equal(DecisionType.NeedsHuman, adapter.Next(state, securityDialog).Type);

        var reviewState = state with { Step = "review" };
        Assert.Equal(DecisionType.NeedsHuman, adapter.Next(reviewState, coverDialog).Type);
    }

    private static Observation FullySatisfiedOptionPage()
    {
        return new Observation
        {
            Url = XiaohongshuAdapter.EditorUrl,
            Storage = new Dictionary<string, string> { ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-1\",\"redId\":\"red-1\"}" },
            Elements =
            [
                new ElementSnapshot { Key = "xhs.title", Value = "标题", Text = "标题", Visible = true, Enabled = true, Safe = true },
                new ElementSnapshot { Key = "xhs.body", Value = "正文", Text = "正文", Visible = true, Enabled = true, Safe = true },
                new ElementSnapshot { Key = "xhs.preview", Text = "src1", Attributes = { ["src"] = "src1" }, Visible = true, Enabled = true, Safe = true },
                new ElementSnapshot { Key = "xhs.cover_current", Text = "封面1", Attributes = { ["data-cover-index"] = "0" }, Visible = true, Enabled = true, Safe = true },
                new ElementSnapshot { Key = "xhs.location_chip", Text = "西湖风景区", Visible = true, Enabled = true, Safe = true },
                new ElementSnapshot { Key = "xhs.collection_selected", Text = "系列合集", Visible = true, Enabled = true, Safe = true },
                new ElementSnapshot { Key = "xhs.visibility_option", Text = "仅自己可见", Attributes = { ["class"] = "visibility-option selected", ["aria-checked"] = "true" }, Visible = true, Enabled = true, Safe = true },
                new ElementSnapshot { Key = "xhs.original_switch", Text = "", Attributes = { ["class"] = "d-switch checked", ["aria-checked"] = "true" }, Visible = true, Enabled = true, Safe = true },
                new ElementSnapshot { Key = "xhs.publish", Role = "button", Text = "发布", Visible = true, Enabled = true, Safe = true },
            ],
        };
    }

    private sealed class VanishingCancelSim(string rowTime, bool vanishOnConfirm = false) : IEffectExecutor
    {
        private bool _navigated;
        private bool _dialog;
        private bool _done;
        public int CancelClicks { get; private set; }

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            var page = new Observation { Url = _navigated ? XiaohongshuNoteLookup.NoteManagementUrl : "https://creator.xiaohongshu.com/", TabId = 5, Storage = new Dictionary<string, string> { ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-1\",\"redId\":\"r\"}" } };
            if (_navigated && (!_done || !vanishOnConfirm))
            {
                page.Elements.Add(new ElementSnapshot { Key = "xhs.note_row", Text = $"目标笔记\n定时发布 {rowTime}\n定时中", Bounds = new Rect(0, 100, 600, 60), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-note-id"] = "noteX" } });
                if (!_done) page.Elements.Add(new ElementSnapshot { Key = "xhs.cancel_schedule_button", Text = "取消定时", Bounds = new Rect(500, 110, 80, 30), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-note-id"] = "noteX" } });
            }
            if (_dialog && !_done)
            {
                page.Elements.Add(new ElementSnapshot { Key = "xhs.confirm_dialog", Text = "确认取消「目标笔记」的定时发布吗？", Visible = true, Enabled = true, Safe = true });
                page.Elements.Add(new ElementSnapshot { Key = "xhs.confirm_dialog_button", Role = "button", Text = "确认", Visible = true, Enabled = true, Safe = true });
            }
            return Task.FromResult(page);
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            if (action.Kind == ActionType.Navigate) { _navigated = true; return Task.CompletedTask; }
            if (action.Kind == ActionType.Click)
            {
                if (action.Target is { } t && t.Contains("cancel_schedule_button")) { CancelClicks++; _dialog = true; }
                else if (action.Target is { } t2 && t2.Contains("confirm_dialog_button")) { _dialog = false; _done = true; }
            }
            return Task.CompletedTask;
        }
    }

    private sealed class DirtyReplyInputSim : IEffectExecutor
    {
        private bool _boxOpen;
        public int PasteCount { get; private set; }
        public int SubmitClicks { get; private set; }

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            var page = new Observation { Url = "https://creator.xiaohongshu.com/comment-manage", TabId = 3, Storage = new Dictionary<string, string> { ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-1\"}" } };
            page.Elements.Add(new ElementSnapshot { Key = "xhs.comment_row", Text = "读者\n评论内容", Bounds = new Rect(0, 100, 600, 60), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-comment-id"] = "c1", ["data-author"] = "读者" } });
            if (!_boxOpen)
                page.Elements.Add(new ElementSnapshot { Key = "xhs.comment_reply_trigger", Text = "回复", Bounds = new Rect(500, 110, 60, 20), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-comment-id"] = "c1" } });
            else
            {
                page.Elements.Add(new ElementSnapshot { Key = "xhs.comment_reply_input", Value = "用户手输的半截草稿", Bounds = new Rect(50, 170, 300, 40), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-comment-id"] = "c1" } });
                page.Elements.Add(new ElementSnapshot { Key = "xhs.comment_reply_submit", Text = "发送", Bounds = new Rect(400, 170, 60, 30), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-comment-id"] = "c1" } });
            }
            return Task.FromResult(page);
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            if (action.Kind == ActionType.Click) _boxOpen = true;
            if (action.Kind == ActionType.PasteText) PasteCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class ReplyExecSim : IEffectExecutor
    {
        private bool _open;
        private string _input = "";
        private bool _posted;
        public int SubmitClicks { get; private set; }

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            var page = new Observation
            {
                Url = "https://creator.xiaohongshu.com/comment-manage",
                TabId = 12,
                Storage = new Dictionary<string, string> { ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-1\"}" },
                Elements =
                [
                    new ElementSnapshot { Key = "xhs.comment_row", Text = _posted ? "读者\n评论\n你好呀" : "读者\n评论", Bounds = new Rect(0, 100, 600, 60), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-comment-id"] = "c2", ["data-author"] = "读者" } },
                    new ElementSnapshot { Key = "xhs.comment_reply_trigger", Text = "回复", Bounds = new Rect(500, 110, 60, 20), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-comment-id"] = "c2" } },
                ],
            };
            if (_open)
            {
                page.Elements.Add(new ElementSnapshot { Key = "xhs.comment_reply_input", Value = _input, Bounds = new Rect(50, 170, 300, 40), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-comment-id"] = "c2" } });
                page.Elements.Add(new ElementSnapshot { Key = "xhs.comment_reply_submit", Text = "发送", Bounds = new Rect(400, 170, 60, 30), Visible = true, Enabled = true, Safe = true, Attributes = { ["data-comment-id"] = "c2" } });
            }
            return Task.FromResult(page);
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            if (action.Kind == ActionType.Click)
            {
                if (action.Target is { } t && t.Contains("comment_reply_trigger")) _open = true;
                if (action.Target is { } t2 && t2.Contains("comment_reply_submit")) { SubmitClicks++; _posted = true; }
            }
            if (action.Kind == ActionType.PasteText && action.Target is not null && action.Target.Contains("comment_reply_input")) _input = action.Text ?? "";
            return Task.CompletedTask;
        }
    }
}
