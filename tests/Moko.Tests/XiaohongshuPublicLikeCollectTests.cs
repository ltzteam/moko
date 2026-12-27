using Moko.Application;
using Moko.Domain;
using Moko.Desktop.Services;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuPublicLikeCollectTests
{
    private static readonly string N1 = "6b0fd40b000000003201d001";
    private static readonly string N2 = "6b0fd40b000000003201d002";
    private static readonly string N3 = "6b0fd40b000000003201d003";
    private const string SelfUserId = "6561add0000000000802c0cd";

    private sealed class EngageSim
    {
        public string? OpenNote = N1;
        public bool Liked;
        public bool Collected;
        public bool LikeNoEffect;
        public bool MissingUseIcons;
        public string SidebarUserId = SelfUserId;
        public List<string> ClickedKeys { get; } = [];
        public int ObserveCount { get; private set; }
        public Func<int, string>? SidebarUserIdByObserve { get; set; }

        public Observation BuildObs()
        {
            ObserveCount++;
            var activeUser = SidebarUserIdByObserve?.Invoke(ObserveCount) ?? SidebarUserId;
            var els = new List<ElementSnapshot>
            {
                El("xhs.pub_profile_self_link", 16, 508, 100, 40, attrs: new() { ["href"] = $"/user/profile/{activeUser}" }),
                El("xhs.pub_card_cover", 200, 200, 231, 280, href: $"/search_result/{OpenNote ?? N1}?xsec_token=c0"),
            };
            if (OpenNote is not null)
            {
                els.Add(El("xhs.pub_note_container", 500, 80, 900, 780));
                els.Add(El("xhs.pub_note_title", 831, 121, 391, 25, text: $"标题-{OpenNote[^4..]}"));
                els.Add(El("xhs.pub_note_like", 979, 704, 74, 24, attrs: new() { ["class"] = "like-wrapper like-active" }));
                els.Add(El("xhs.pub_note_collect", 1053, 704, 69, 24, attrs: new() { ["class"] = "collect-wrapper" }));
                els.Add(El("xhs.pub_note_like_count", 1015, 707, 30, 16, text: "1731"));
                els.Add(El("xhs.pub_note_collect_count", 1089, 707, 30, 16, text: "557"));
                if (!MissingUseIcons)
                {
                    els.Add(El("xhs.pub_note_like_use", 989, 707, 20, 18, attrs: new() { ["href"] = Liked ? "#liked" : "#like_b" }));
                    els.Add(El("xhs.pub_note_collect_use", 1063, 707, 20, 18, attrs: new() { ["href"] = $"sprite.svg#{(Collected ? "collected" : "collect")}" }));
                }
            }
            return new Observation
            {
                Url = OpenNote is null ? "https://www.xiaohongshu.com/search_result?keyword=x&type=51" : $"https://www.xiaohongshu.com/explore/{OpenNote}?xsec_token=t",
                TabId = 9,
                Window = new BrowserWindowMetrics(0, 0, 1440, 900, 1440, 810, 2),
                Elements = els,
            };
        }

        private static ElementSnapshot El(string key, double x, double y, double w, double h, string? text = null, string? href = null, Dictionary<string, string>? attrs = null) => new()
        {
            Key = key,
            Text = text,
            Value = text,
            Visible = true,
            Enabled = true,
            Safe = true,
            Bounds = new Rect(x, y, w, h),
            Attributes = href is not null ? new() { ["href"] = href } : attrs ?? new(),
        };
    }

    private static (PublicLikeCollectService Service, FakeEffectExecutor Exec, EngageSim Sim, TestStore Fixture, Action<TimeSpan> AdvanceClock) CreateService()
    {
        var fixture = new TestStore();
        var registry = PlatformCatalog.CreateRegistry();
        var sim = new EngageSim();
        var now = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        var exec = new FakeEffectExecutor();
        exec.OnObserve = _ => sim.BuildObs();
        exec.OnExecuteAsync = (action, obs) =>
        {
            if (action.Kind == ActionType.Click)
            {
                var parts = action.Target!.Split('#');
                var el = obs.Elements[int.Parse(parts[1])];
                Assert.Equal(parts[0], el.Key);
                sim.ClickedKeys.Add(el.Key);
                Assert.Contains(el.Key, new[] { "xhs.pub_card_cover", "xhs.pub_card_title", "xhs.pub_note_like", "xhs.pub_note_collect", "xhs.pub_modal_close" });

                switch (el.Key)
                {
                    case "xhs.pub_card_cover" or "xhs.pub_card_title":
                        sim.OpenNote = PublicNoteParser.ExtractNoteId(el.Attributes.GetValueOrDefault("href"));
                        break;
                    case "xhs.pub_note_like" when !sim.LikeNoEffect:
                        sim.Liked = !sim.Liked;
                        break;
                    case "xhs.pub_note_collect":
                        sim.Collected = !sim.Collected;
                        break;
                    case "xhs.pub_modal_close":
                        sim.OpenNote = null;
                        break;
                }
            }
            return Task.CompletedTask;
        };
        var gate = new SemaphoreSlim(1, 1);
        var limiter = new PublicInteractionRateLimiter(fixture.Store);
        var service = new PublicLikeCollectService(registry, exec, fixture.Store, gate, () => now, limiter, (_, _) => Task.CompletedTask);
        return (service, exec, sim, fixture, ts => now = now.Add(ts));
    }

    [Fact]
    public async Task Like_toggles_and_verifies_use_icon_and_persists_audit()
    {
        var (service, exec, sim, fixture, _) = CreateService();
        using (fixture)
        {
            var r = await service.ExecuteAsync(new PublicLikeCollectRequest
            {
                Kind = "like",
                NoteId = N1,
                Enabled = true,
                TabId = 9,
                AccountId = SelfUserId,
                ConfirmationMode = "auto_confirmed_setting",
            });
            Assert.True(r.Ok, $"{r.Status}: {r.Message}");
            Assert.Equal("changed", r.Status);
            Assert.True(r.Changed);
            Assert.True(r.AfterActive);
            Assert.Equal(new[] { "xhs.pub_note_like" }, sim.ClickedKeys); // 弹层已开且匹配 noteId 时不多点别的

            Assert.Equal(1, fixture.Store.CountPublicInteractionsSince("like", "changed", DateTimeOffset.UtcNow.AddDays(-1)));
            var audits = fixture.Store.ListRecentPublicInteractionAudits(5);
            Assert.Single(audits);
            Assert.Equal("like", audits[0].Kind);
            Assert.Equal(N1, audits[0].NoteId);
            Assert.Equal(SelfUserId, audits[0].AccountId);
            Assert.Equal("auto_confirmed_setting", audits[0].ConfirmationMode);
            Assert.Equal("unliked", audits[0].BeforeState);
            Assert.Equal("liked", audits[0].AfterState);
            _ = exec;
        }
    }

    [Fact]
    public async Task Already_in_desired_state_is_idempotent_and_missing_use_icon_aborts_without_clicks()
    {
        var (service, exec, sim, fixture, _) = CreateService();
        using (fixture)
        {
            sim.Liked = true;
            var r1 = await service.ExecuteAsync(new PublicLikeCollectRequest { Kind = "like", NoteId = N1, Enabled = true, TabId = 9 });
            Assert.True(r1.Ok);
            Assert.Equal("already_satisfied", r1.Status);
            Assert.False(r1.Changed);
            Assert.Empty(sim.ClickedKeys);

            sim.Collected = false;
            var r2 = await service.ExecuteAsync(new PublicLikeCollectRequest { Kind = "collect", NoteId = N1, Enabled = false, TabId = 9 });
            Assert.Equal("already_satisfied", r2.Status);
            Assert.Empty(sim.ClickedKeys);

            sim.MissingUseIcons = true;
            var r3 = await service.ExecuteAsync(new PublicLikeCollectRequest { Kind = "like", NoteId = N1, Enabled = true, TabId = 9 });
            Assert.False(r3.Ok);
            Assert.Equal("like_state_unknown", r3.Status);
            Assert.Empty(sim.ClickedKeys);
            _ = exec;
        }
    }

    [Fact]
    public async Task Account_mismatch_or_missing_card_refuses_without_any_click_or_url_navigation()
    {
        var (service, exec, sim, fixture, _) = CreateService();
        using (fixture)
        {
            var r1 = await service.ExecuteAsync(new PublicLikeCollectRequest { Kind = "like", NoteId = N1, Enabled = true, TabId = 9, AccountId = "111111111111111111111111" });
            Assert.False(r1.Ok);
            Assert.Equal("account_mismatch", r1.Status);
            Assert.Empty(exec.Actions);

            sim.OpenNote = null; // 弹层未开，列表里也没有目标 noteId 卡片
            var r2 = await service.ExecuteAsync(new PublicLikeCollectRequest { Kind = "like", NoteId = N3, Enabled = true, TabId = 9 });
            Assert.False(r2.Ok);
            Assert.Equal("note_card_not_found", r2.Status);
            Assert.DoesNotContain(exec.Actions, a => a.Kind == ActionType.Navigate);
            Assert.Empty(sim.ClickedKeys);
        }
    }

    [Fact]
    public async Task Rate_limits_enforce_min_interval_toggle_cooldown_and_persisted_hourly_quota()
    {
        var (service, _, sim, fixture, advance) = CreateService();
        using (fixture)
        {
            var rA = await service.ExecuteAsync(new PublicLikeCollectRequest { Kind = "like", NoteId = N1, Enabled = true, TabId = 9 });
            Assert.True(rA.Ok);

            // 1 秒后立刻赞另一篇 -> 最小间隔 3s 拦截（N2 未赞态保持不变）
            advance(TimeSpan.FromSeconds(1));
            sim.OpenNote = N2;
            sim.Liked = false;
            var rB = await service.ExecuteAsync(new PublicLikeCollectRequest { Kind = "like", NoteId = N2, Enabled = true, TabId = 9 });
            Assert.False(rB.Ok);
            Assert.Equal("rate_limited", rB.Status);
            Assert.False(sim.Liked);
            var likeClicks = sim.ClickedKeys.Count(k => k == "xhs.pub_note_like");
            Assert.Equal(1, likeClicks);

            // 超过间隔后，对同一篇先取消赞再短时间内反复切回 -> toggle_cooldown
            advance(TimeSpan.FromSeconds(4)); // t=5s
            sim.OpenNote = N1;
            sim.Liked = true; // N1 当前仍处于已赞态
            var unlike = await service.ExecuteAsync(new PublicLikeCollectRequest { Kind = "like", NoteId = N1, Enabled = false, TabId = 9 });
            Assert.True(unlike.Ok, $"{unlike.Status}: {unlike.Message}");

            // N1 当前已是取消赞；短时间内再次要改成赞（属回翻方向）触发冷却
            advance(TimeSpan.FromSeconds(4));
            var reLike = await service.ExecuteAsync(new PublicLikeCollectRequest { Kind = "like", NoteId = N1, Enabled = true, TabId = 9 });
            Assert.False(reLike.Ok);
            Assert.Equal("toggle_cooldown", reLike.Status);
        }
    }

    [Fact]
    public async Task Hourly_quota_and_unverified_click_rules_hold()
    {
        var (service, _, sim, fixture, _) = CreateService();
        using (fixture)
        {
            // 预置 30 条近一小时内的点赞 changed 审计（重启后也能从 SQLite 恢复配额）
            // 与 CreateService 内测试时钟保持同一基准时间
            var now = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
            for (var i = 0; i < 30; i++)
            {
                fixture.Store.SavePublicInteractionAudit(new PublicInteractionAudit("like", N2, null, SelfUserId, 9, "manual_ticket", "changed", "unliked", "liked", now.AddMinutes(-20), null));
            }
            var r = await service.ExecuteAsync(new PublicLikeCollectRequest { Kind = "like", NoteId = N1, Enabled = true, TabId = 9 });
            Assert.False(r.Ok);
            Assert.Equal("rate_limited", r.Status);
            Assert.Empty(sim.ClickedKeys);
        }

        var (service2, _, sim2, fixture2, _) = CreateService();
        using (fixture2)
        {
            sim2.LikeNoEffect = true; // 模拟点了按钮但 use href 没变
            var r2 = await service2.ExecuteAsync(new PublicLikeCollectRequest { Kind = "like", NoteId = N1, Enabled = true, TabId = 9 });
            Assert.False(r2.Ok);
            Assert.Equal("unverified", r2.Status);
            Assert.Equal(1, sim2.ClickedKeys.Count(k => k == "xhs.pub_note_like")); // 绝不连点第二次
        }
    }

    [Fact]
    public async Task Unverified_like_still_arms_3s_cooldown_and_account_switch_in_critical_section_is_rejected()
    {
        var (service, _, sim, fixture, advance) = CreateService();
        using (fixture)
        {
            sim.LikeNoEffect = true; // 点击物理发生了但 use href 未变 -> unverified
            var r1 = await service.ExecuteAsync(new PublicLikeCollectRequest { Kind = "like", NoteId = N1, Enabled = true, TabId = 9 });
            Assert.False(r1.Ok);
            Assert.Equal("unverified", r1.Status);

            // 立即点另一篇：必须被 3s 最小间隔拦截（并携带 retry_after_seconds）
            advance(TimeSpan.FromMilliseconds(500));
            sim.LikeNoEffect = false;
            sim.OpenNote = N2;
            sim.Liked = false;
            var r2 = await service.ExecuteAsync(new PublicLikeCollectRequest { Kind = "like", NoteId = N2, Enabled = true, TabId = 9 });
            Assert.False(r2.Ok);
            Assert.Equal("rate_limited", r2.Status);
            Assert.NotNull(r2.RetryAfterSeconds);
            Assert.True(r2.RetryAfterSeconds > 0);
            Assert.Equal(1, sim.ClickedKeys.Count(k => k == "xhs.pub_note_like"));

            // 临界区点击前账号突变 -> account_mismatch 且不点
            advance(TimeSpan.FromSeconds(5));
            sim.OpenNote = N3;
            var baseCount = sim.ObserveCount;
            sim.SidebarUserIdByObserve = n => n > baseCount + 2 ? "111111111111111111111111" : SelfUserId; // initial + open poll 后切换账号
            var r3 = await service.ExecuteAsync(new PublicLikeCollectRequest { Kind = "like", NoteId = N3, Enabled = true, TabId = 9 });
            Assert.False(r3.Ok);
            Assert.Equal("account_mismatch", r3.Status);
            Assert.DoesNotContain(N3, sim.ClickedKeys); // 验证 N3 未被点击
        }
    }
}
