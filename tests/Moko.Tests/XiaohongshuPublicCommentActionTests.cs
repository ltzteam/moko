using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Domain;
using Moko.Desktop.Services;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuPublicCommentActionTests
{
    private const string NoteId = "6b0fd40b000000003201d001";
    private const string SelfUserId = "6561add0000000000802c0cd";

    private sealed class CommentSim
    {
        public string? OpenNote = NoteId;
        public string AccountId = SelfUserId;
        public string InputValue = "";
        public string? ReplyToDomId;
        public bool IgnorePaste;
        public bool ForceGray;
        public string Mode = "verified"; // verified | no_effect | rejected_toast
        public string? ToastText;
        public List<(string DomId, string Author, string Body, double Y)> Comments { get; } = new()
        {
            ("c201", "阿柚里", "请问棕色烤漆板色号是？", 200),
            ("c202", "评论者乙", "视频里的灯在哪里买呀", 340),
        };

        public List<(string Key, double Y)> ClickLog { get; } = new();

        public Observation BuildObs(ulong tabId)
        {
            var els = new List<ElementSnapshot>
            {
                El("xhs.pub_profile_self_link", "我", new() { ["href"] = $"/user/profile/{AccountId}" }, y: 508),
            };
            if (OpenNote is not null)
            {
                els.Add(El("xhs.pub_note_container", null, null, y: 80, h: 780));
                els.Add(El("xhs.pub_note_title", "装修避坑笔记"));
                foreach (var c in Comments)
                {
                    els.Add(El("xhs.pub_comment_item", c.Body, new() { ["id"] = "comment-" + c.DomId, ["class"] = "comment-item" }, x: 600, y: c.Y, w: 407, h: 100));
                    els.Add(El("xhs.pub_comment_author", c.Author, null, x: 610, y: c.Y + 4, w: 100, h: 16));
                    els.Add(El("xhs.pub_comment_body", c.Body, null, x: 610, y: c.Y + 24, w: 380, h: 40));
                    els.Add(El("xhs.pub_comment_reply_btn", "2", new() { ["class"] = "reply icon-container" }, x: 915, y: c.Y + 72, w: 36, h: 16));
                }

                var inputY = ReplyToDomId is not null ? 648 : 696;
                els.Add(El("xhs.pub_comment_input", InputValue, new() { ["contenteditable"] = "true" }, x: 822, y: inputY, w: 407, h: 40, value: InputValue));
                var submitCls = InputValue.Length == 0 || ForceGray ? "btn submit gray" : "btn submit";
                els.Add(El("xhs.pub_comment_submit", "发送", new() { ["class"] = submitCls }, x: 1094, y: inputY, w: 64, h: 40));
                if (ReplyToDomId is not null)
                    els.Add(El("xhs.pub_reply_cancel", "取消", new() { ["class"] = "btn cancel" }, x: 1166, y: inputY, w: 64, h: 40));

                if (ToastText is not null)
                    els.Add(El("xhs.pub_toast", ToastText, null, x: 700, y: 500, w: 300, h: 40));
            }
            return new Observation
            {
                Url = OpenNote is null ? "https://www.xiaohongshu.com/search_result?keyword=x&type=51" : $"https://www.xiaohongshu.com/explore/{OpenNote}?xsec_token=s",
                TabId = tabId,
                Window = new BrowserWindowMetrics(0, 0, 1440, 900, 1440, 810, 2),
                Elements = els,
            };
        }

        private static ElementSnapshot El(string key, string? text, Dictionary<string, string>? attrs = null, double x = 200, double y = 200, double w = 100, double h = 30, string? value = null) => new()
        {
            Key = key,
            Text = text,
            Value = value ?? text ?? "",
            Visible = true,
            Enabled = true,
            Safe = true,
            Bounds = new Rect(x, y, w, h),
            Attributes = attrs ?? new(),
        };
    }

    private static (CreativeTools Tools, PublicActionTicketExecutor Executor, FakeEffectExecutor Exec, CommentSim Sim, TestStore Fixture, Func<DateTimeOffset> Clock, Action<TimeSpan> Advance) CreateHarness()
    {
        var fixture = new TestStore();
        var registry = PlatformCatalog.CreateRegistry();
        var sim = new CommentSim();
        var now = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        var gate = new SemaphoreSlim(1, 1);
        var limiter = new PublicInteractionRateLimiter(fixture.Store);

        var exec = new FakeEffectExecutor { OnObserve = q => sim.BuildObs(q.TabId ?? 9) };
        exec.OnExecuteAsync = (action, obs) =>
        {
            if (action.Kind == ActionType.PasteText)
            {
                if (!sim.IgnorePaste) sim.InputValue = action.Text ?? "";
            }
            else if (action.Kind == ActionType.Click)
            {
                var idx = int.Parse(action.Target!.Split('#')[1]);
                var el = obs.Elements[idx];
                sim.ClickLog.Add((el.Key, el.Bounds.Y));
                switch (el.Key)
                {
                    case "xhs.pub_comment_reply_btn":
                        var row = sim.Comments.First(c => el.Bounds.Y >= c.Y && el.Bounds.Y <= c.Y + 100);
                        sim.ReplyToDomId = "comment-" + row.DomId;
                        break;
                    case "xhs.pub_comment_submit":
                        Assert.NotEqual("btn submit gray", el.Attributes["class"]);
                        switch (sim.Mode)
                        {
                            case "verified":
                                sim.Comments.Add(("new" + sim.Comments.Count, "我", sim.InputValue, 900 + sim.Comments.Count * 120));
                                sim.InputValue = "";
                                sim.ReplyToDomId = null;
                                break;
                            case "rejected_toast":
                                sim.ToastText = "发布失败，包含违规信息";
                                break;
                        }
                        break;
                }
            }
            return Task.CompletedTask;
        };

        var tools = new CreativeTools(fixture.Store, fixture.Creations, fixture.Store.CreateSession("公域评论").Id, new HashSet<Guid>(), registry, null,
            executor: exec, publicBrowserGate: gate, delayAsync: (_, _) => Task.CompletedTask, clock: () => now);
        var executor = new PublicActionTicketExecutor(fixture.Store, registry, exec, gate, limiter, () => now, (_, _) => Task.CompletedTask);
        return (tools, executor, exec, sim, fixture, () => now, ts => now = now.Add(ts));
    }

    private static async Task<string> CreateTicket(CreativeTools tools, string name, JsonObject args) =>
        await tools.ExecuteAsync(new ModelToolCall(Guid.NewGuid().ToString("N"), name, args), CancellationToken.None);

    private static string TokenOf(string json) => JsonDocument.Parse(json).RootElement.GetProperty("confirmation_token").GetString()!;

    [Fact]
    public async Task Prepare_tools_only_create_tickets_validate_and_emit_agent_card_event()
    {
        var (tools, _, exec, _, fixture, _, _) = CreateHarness();
        using (fixture)
        {
            Assert.Contains(tools.ToolDefinitions, d => d.Name == "prepare_note_comment");
            Assert.Contains(tools.ToolDefinitions, d => d.Name == "prepare_public_comment_reply");

            var top = JsonDocument.Parse(await CreateTicket(tools, "prepare_note_comment", new JsonObject
            {
                ["note_id"] = NoteId,
                ["comment_text"] = "  装修避坑太实用了！ ",
                ["account_id"] = SelfUserId,
            })).RootElement;
            Assert.True(top.GetProperty("ok").GetBoolean());
            Assert.Equal("pending_confirmation", top.GetProperty("status").GetString());
            Assert.Equal("public_comment", top.GetProperty("confirmation_kind").GetString());
            Assert.True(top.GetProperty("editable_text").GetBoolean());
            Assert.Equal("装修避坑太实用了！", top.GetProperty("preview_text").GetString());
            Assert.StartsWith("pc_", top.GetProperty("confirmation_token").GetString());

            var reply = JsonDocument.Parse(await CreateTicket(tools, "prepare_public_comment_reply", new JsonObject
            {
                ["note_id"] = NoteId,
                ["comment_id"] = "c201",
                ["comment_author"] = "阿柚里",
                ["reply_text"] = "同问板材色号",
                ["account_id"] = SelfUserId,
            })).RootElement;
            Assert.True(reply.GetProperty("ok").GetBoolean());
            Assert.True(reply.GetProperty("editable_text").GetBoolean());

            foreach (var bad in new (string Name, JsonObject Args)[]
            {
                ("prepare_note_comment", new JsonObject { ["note_id"] = NoteId, ["comment_text"] = "   ", ["account_id"] = SelfUserId }),
                ("prepare_note_comment", new JsonObject { ["note_id"] = NoteId, ["comment_text"] = new string('字', 501), ["account_id"] = SelfUserId }),
                ("prepare_note_comment", new JsonObject { ["note_id"] = NoteId, ["comment_text"] = "正常评论", ["account_id"] = " " }),
                ("prepare_public_comment_reply", new JsonObject { ["note_id"] = NoteId, ["comment_id"] = "", ["reply_text"] = "回复", ["account_id"] = SelfUserId }),
                ("prepare_note_comment", new JsonObject { ["note_id"] = "bad", ["comment_text"] = "正常评论", ["account_id"] = SelfUserId }),
            })
            {
                var res = JsonDocument.Parse(await CreateTicket(tools, bad.Name, bad.Args)).RootElement;
                Assert.False(res.GetProperty("ok").GetBoolean(), $"{bad.Name} 应当拒绝非法参数");
            }

            Assert.Empty(exec.Actions);
            Assert.Empty(exec.Observations);

            var model = new FakeChatModel(
                [new ToolCallDelta(new ModelToolCall("mc", "prepare_note_comment", new JsonObject { ["note_id"] = NoteId, ["comment_text"] = "来自模型的草稿评论", ["account_id"] = SelfUserId }))],
                [new TextDelta("已准备评论确认卡")]);
            var registry = PlatformCatalog.CreateRegistry();
            var agent = new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load(), registry, null, exec, new SemaphoreSlim(1, 1));
            var events = new List<AgentEvent>();
            await agent.SendAsync(new AgentRequest(null, "写条评论草稿", [], []), e => { events.Add(e); return Task.CompletedTask; }, CancellationToken.None);
            var cardEvent = Assert.Single(events, e => e.Type == AgentEventType.PublicActionPrepared);
            Assert.True(cardEvent.PublicCard!.EditableText);
            Assert.Equal("来自模型的草稿评论", cardEvent.PublicCard.InitialText);
            Assert.Empty(exec.Actions);
        }
    }

    [Fact]
    public async Task Confirm_comment_card_clicked_in_moko_reactivates_chrome_and_target_tab_instead_of_focus_error()
    {
        var (tools, executor, exec, sim, fixture, _, _) = CreateHarness();
        using (fixture)
        {
            // 模拟用户点击 Moko 里的确认卡：此时 Moko 在前台，Chrome 不在前台；只有执行器主动激活后才回到 Chrome
            var mokoFrontmost = true;
            exec.OnPrepareAsync = _ => { mokoFrontmost = false; return Task.CompletedTask; };
            var original = exec.OnExecuteAsync!;
            exec.OnExecuteAsync = async (action, obs) =>
            {
                if (action.Kind is ActionType.Click or ActionType.PasteText or ActionType.KeyPress && mokoFrontmost)
                    throw new ExecutorException("Chrome 已失去前台焦点，请人工接管", true);
                await original(action, obs);
            };

            var token = TokenOf(await CreateTicket(tools, "prepare_note_comment", new JsonObject
            {
                ["note_id"] = NoteId,
                ["comment_text"] = "评论来自 Moko 确认卡",
                ["account_id"] = SelfUserId,
                ["tab_id"] = 9,
            }));

            var r = await executor.ExecuteTicketAsync(token, "用户在 Moko 确认卡里最终确认的评论");
            Assert.True(r.Ok, $"用户在 Moko 点确认卡不应报前台焦点错误：{r.Code}: {r.Message}");
            Assert.Contains("用户在 Moko 确认卡里最终确认的评论", sim.Comments.Select(c => c.Body));
            Assert.Contains(exec.PreparedTabs, t => t == 9UL);
        }
    }

    [Fact]
    public async Task Top_comment_uses_user_edited_text_and_rejects_double_consume()
    {
        var (tools, executor, _, sim, fixture, _, _) = CreateHarness();
        using (fixture)
        {
            var token = TokenOf(await CreateTicket(tools, "prepare_note_comment", new JsonObject { ["note_id"] = NoteId, ["comment_text"] = "原始草稿", ["account_id"] = SelfUserId, ["tab_id"] = 9 }));

            var tooLong = await executor.ExecuteTicketAsync(token, new string('超', 600));
            Assert.False(tooLong.Ok);
            Assert.Equal("invalid_text", tooLong.Code);
            Assert.Empty(sim.ClickLog); // 超长未消费票据且零点击

            var r = await executor.ExecuteTicketAsync(token, "用户在确认卡里修改后的最终文案");
            Assert.True(r.Ok, $"{r.Code}: {r.Message}");
            Assert.Equal("verified_sent", r.Code);
            Assert.Contains(sim.Comments, c => c.Body == "用户在确认卡里修改后的最终文案");
            Assert.Equal("", sim.InputValue);
            Assert.Equal(1, sim.ClickLog.Count(c => c.Key == "xhs.pub_comment_submit"));

            var r2 = await executor.ExecuteTicketAsync(token, "第二次");
            Assert.False(r2.Ok);
            Assert.Equal("token_invalid", r2.Code);
            Assert.Equal(1, sim.ClickLog.Count(c => c.Key == "xhs.pub_comment_submit"));

            var audit = fixture.Store.ListRecentPublicInteractionAudits(1)[0];
            Assert.Equal("comment", audit.Kind);
            Assert.Equal("changed", audit.ResultStatus);
            Assert.Equal("manual_ticket", audit.ConfirmationMode);
        }
    }

    [Fact]
    public async Task Reply_targets_exact_row_and_safety_gates_never_misclick_or_double_send()
    {
        var (tools, executor, _, sim, fixture, now, advance) = CreateHarness();
        using (fixture)
        {
            // 1. 楼中楼精确定位 c202 行
            var replyToken = TokenOf(await CreateTicket(tools, "prepare_public_comment_reply", new JsonObject
            {
                ["note_id"] = NoteId,
                ["comment_id"] = "c202",
                ["comment_author"] = "评论者乙",
                ["reply_text"] = "蹲一个链接",
                ["account_id"] = SelfUserId,
            }));
            var rr = await executor.ExecuteTicketAsync(replyToken);
            Assert.True(rr.Ok, $"{rr.Code}: {rr.Message}");
            Assert.Equal("xhs.pub_comment_reply_btn", sim.ClickLog[0].Key);
            Assert.True(sim.ClickLog[0].Y >= 340 && sim.ClickLog[0].Y < 440);
            Assert.Contains(sim.Comments, c => c.Body == "蹲一个链接");

            // 2. 账号不一致：零点击拒绝
            sim.AccountId = "999999999999999999999999";
            sim.ClickLog.Clear();
            var tAcc = TokenOf(await CreateTicket(tools, "prepare_note_comment", new JsonObject { ["note_id"] = NoteId, ["comment_text"] = "测试", ["account_id"] = SelfUserId }));
            var rAcc = await executor.ExecuteTicketAsync(tAcc);
            Assert.False(rAcc.Ok);
            Assert.Equal("account_mismatch", rAcc.Code);
            Assert.Empty(sim.ClickLog);
            sim.AccountId = SelfUserId;

            // 3. 目标楼中楼不在 DOM -> comment_not_visible，绝不盲回
            advance(TimeSpan.FromSeconds(4));
            sim.ClickLog.Clear();
            var tMiss = TokenOf(await CreateTicket(tools, "prepare_public_comment_reply", new JsonObject { ["note_id"] = NoteId, ["comment_id"] = "missing999", ["reply_text"] = "回复", ["account_id"] = SelfUserId }));
            var rMiss = await executor.ExecuteTicketAsync(tMiss);
            Assert.False(rMiss.Ok);
            Assert.Equal("comment_not_visible", rMiss.Code);
            Assert.Empty(sim.ClickLog);

            // 4. 输入未被接受 -> input_mismatch；按钮仍为 gray -> submit_not_ready（均不点发送）
            advance(TimeSpan.FromSeconds(4));
            sim.IgnorePaste = true;
            var tPaste = TokenOf(await CreateTicket(tools, "prepare_note_comment", new JsonObject { ["note_id"] = NoteId, ["comment_text"] = "测试输入", ["account_id"] = SelfUserId }));
            var rPaste = await executor.ExecuteTicketAsync(tPaste);
            Assert.False(rPaste.Ok);
            Assert.Equal("input_mismatch", rPaste.Code);
            Assert.DoesNotContain(sim.ClickLog, c => c.Key == "xhs.pub_comment_submit");

            sim.IgnorePaste = false;
            sim.ForceGray = true;
            var tGray = TokenOf(await CreateTicket(tools, "prepare_note_comment", new JsonObject { ["note_id"] = NoteId, ["comment_text"] = "测试灰按钮", ["account_id"] = SelfUserId }));
            var rGray = await executor.ExecuteTicketAsync(tGray);
            Assert.False(rGray.Ok);
            Assert.Equal("submit_not_ready", rGray.Code);
            Assert.DoesNotContain(sim.ClickLog, c => c.Key == "xhs.pub_comment_submit");
            sim.ForceGray = false;

            // 5. 提交后未回读到新评论 -> unverified 且绝不自动重发（恰好 1 次 submit 点击）
            advance(TimeSpan.FromSeconds(4));
            sim.ClickLog.Clear();
            sim.Mode = "no_effect";
            var tUn = TokenOf(await CreateTicket(tools, "prepare_note_comment", new JsonObject { ["note_id"] = NoteId, ["comment_text"] = "验证发送一次", ["account_id"] = SelfUserId }));
            var rUn = await executor.ExecuteTicketAsync(tUn);
            Assert.False(rUn.Ok);
            Assert.Equal("unverified", rUn.Code);
            Assert.Single(sim.ClickLog, c => c.Key == "xhs.pub_comment_submit");

            // 6. 平台明确失败 toast -> 失败返回且不重发
            advance(TimeSpan.FromSeconds(4));
            sim.ClickLog.Clear();
            sim.Mode = "rejected_toast";
            sim.InputValue = "";
            var tToast = TokenOf(await CreateTicket(tools, "prepare_note_comment", new JsonObject { ["note_id"] = NoteId, ["comment_text"] = "触发平台拦截提示", ["account_id"] = SelfUserId }));
            var rToast = await executor.ExecuteTicketAsync(tToast);
            Assert.False(rToast.Ok);
            Assert.Single(sim.ClickLog, c => c.Key == "xhs.pub_comment_submit");

            // 7. 小时评论配额（10 条/h，SQLite 持久化计数）
            var seedNow = now();
            for (var i = 0; i < PublicInteractionLimits.MaxCommentsPerHour; i++)
                fixture.Store.SavePublicInteractionAudit(new PublicInteractionAudit("comment", NoteId, null, SelfUserId, 9, "manual_ticket", "changed", null, null, seedNow.AddMinutes(-30), null));
            advance(TimeSpan.FromSeconds(4));
            sim.ToastText = null;
            sim.Mode = "verified";
            sim.InputValue = "";
            sim.ClickLog.Clear();
            var tQuota = TokenOf(await CreateTicket(tools, "prepare_note_comment", new JsonObject { ["note_id"] = NoteId, ["comment_text"] = "超额评论", ["account_id"] = SelfUserId }));
            var rQuota = await executor.ExecuteTicketAsync(tQuota);
            Assert.False(rQuota.Ok);
            Assert.Equal("rate_limited", rQuota.Code);
            Assert.Empty(sim.ClickLog);
        }
    }
}
