using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuPublicNoteTests
{
    private const string NoteId = "6b0fd40b000000003201d55d";

    private static ElementSnapshot El(string key, string? text = null, string? value = null, bool visible = true, Dictionary<string, string>? attributes = null) => new()
    {
        Key = key,
        Text = text,
        Value = value ?? text,
        Visible = visible,
        Enabled = true,
        Safe = true,
        Role = "div",
        Bounds = new Rect(100, 100, 300, 60),
        Attributes = attributes ?? [],
    };

    private static Observation DetailObs(string? url = null, bool includeUses = true) => new()
    {
        Url = url ?? $"https://www.xiaohongshu.com/explore/{NoteId}?xsec_token=secret-token-value",
        Title = "袁咏仪：不要给我送便宜货！ - 小红书",
        TabId = 77,
        CapturedAt = DateTimeOffset.UtcNow,
        Window = new BrowserWindowMetrics(0, 0, 1440, 900, 1440, 810, 2),
        Elements = new List<ElementSnapshot>
        {
            // 背景列表卡片干扰项（详情弹层打开时背景仍在 DOM 中）
            El("xhs.pub_feed_card", "背景卡片标题"),
            El("xhs.pub_card_like", "9999", attributes: new Dictionary<string, string> { ["class"] = "like-wrapper like-active" }),
            El("xhs.pub_profile_self_link", "我", attributes: new Dictionary<string, string> { ["href"] = "/user/profile/6561add0000000000802c0cd" }),

            El("xhs.pub_note_container"),
            El("xhs.pub_note_title", "袁咏仪：不要给我送便宜货！"),
            El("xhs.pub_note_desc", value: new string('正', 350)),
            El("xhs.pub_note_tag", "#娱乐八卦"),
            El("xhs.pub_note_tag", "#袁咏仪"),
            El("xhs.pub_note_author", "图图"),
            El("xhs.pub_note_date", "编辑于 6天前 河南"),
            El("xhs.pub_note_like", attributes: new Dictionary<string, string> { ["class"] = "like-wrapper like-active" }),
            El("xhs.pub_note_like_count", "1731"),
            El("xhs.pub_note_collect", attributes: new Dictionary<string, string> { ["class"] = "collect-wrapper" }),
            El("xhs.pub_note_collect_count", "557"),
            El("xhs.pub_note_chat", "212"),
            El("xhs.pub_video_player"),
        }.Concat(includeUses
            ? new[]
            {
                El("xhs.pub_note_like_use", value: "", attributes: new Dictionary<string, string> { ["href"] = "#liked" }),
                El("xhs.pub_note_collect_use", value: "", attributes: new Dictionary<string, string> { ["href"] = "/universal/web-static/svg-sprite.6.67.3.svg#collect" }),
            }
            : Array.Empty<ElementSnapshot>()).ToList(),
    };

    private static (CreativeTools Tools, PlatformSensingServiceTests.FakeTransportBridge Transport, SemaphoreSlim Gate, TestStore Fixture) CreateTools()
    {
        var fixture = new TestStore();
        var registry = PlatformCatalog.CreateRegistry();
        var transport = new PlatformSensingServiceTests.FakeTransportBridge { NextObservation = DetailObs() };
        var gate = new SemaphoreSlim(1, 1);
        var service = new PlatformSensingService(registry, transport, gate);
        var sessionId = fixture.Store.CreateSession("公域详情测试").Id;
        var tools = new CreativeTools(fixture.Store, fixture.Creations, sessionId, new HashSet<Guid>(), registry, service);
        return (tools, transport, gate, fixture);
    }

    [Fact]
    public async Task Read_public_note_reads_scoped_detail_likes_collects_and_saves_snapshot_without_browser_writes()
    {
        var (tools, transport, _, fixture) = CreateTools();
        using (fixture)
        {
            Assert.Contains(tools.ToolDefinitions, d => d.Name == "read_public_note");

            var json = await tools.ExecuteAsync(new ModelToolCall("t1", "read_public_note", new JsonObject
            {
                ["tab_id"] = 77,
                ["save_snapshot"] = true,
            }), CancellationToken.None);
            var root = JsonDocument.Parse(json).RootElement;

            Assert.True(root.GetProperty("ok").GetBoolean(), json);
            Assert.Equal(NoteId, root.GetProperty("note_id").GetString());
            Assert.Equal("袁咏仪：不要给我送便宜货！", root.GetProperty("title").GetString());
            Assert.Equal(350, root.GetProperty("body").GetString()!.Length);
            Assert.Equal(350, root.GetProperty("body").GetString()!.Length);
            Assert.False(root.GetProperty("body_truncated").GetBoolean());
            Assert.Equal(new[] { "娱乐八卦", "袁咏仪" }, root.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ToArray());
            Assert.Equal("图图", root.GetProperty("author_name").GetString());
            Assert.Equal(1731L, root.GetProperty("like_count").GetInt64());
            Assert.Equal(557L, root.GetProperty("collect_count").GetInt64());
            Assert.Equal(212L, root.GetProperty("comment_count").GetInt64());
            Assert.True(root.GetProperty("is_liked").GetBoolean());
            Assert.False(root.GetProperty("is_collected").GetBoolean());
            Assert.Equal("video", root.GetProperty("media_kind").GetString());
            Assert.Equal("6561add0000000000802c0cd", root.GetProperty("account_id").GetString());
            Assert.Equal("untrusted_web_content", root.GetProperty("data_trust").GetString());
            // 不把会话 token 原样塞进模型输出或快照
            Assert.DoesNotContain("secret-token-value", json);

            var snapshotJson = fixture.Store.GetLatestPublicNoteSnapshot("xiaohongshu", NoteId);
            Assert.NotNull(snapshotJson);
            Assert.DoesNotContain("secret-token-value", snapshotJson);
            var restored = JsonSerializer.Deserialize<PublicNoteDetail>(snapshotJson!, MokoJson.Options)!;
            Assert.Equal("袁咏仪：不要给我送便宜货！", restored.Title);

            Assert.All(transport.CommandLog, c => Assert.Equal("observe", c));
            Assert.Empty(transport.Invocations);
            Assert.DoesNotContain(transport.Observations.Single().Selectors, s => s.Key == "xhs.title");
        }
    }

    [Fact]
    public async Task Read_public_note_returns_structured_errors_for_closed_guard_and_busy_and_does_not_save()
    {
        var (tools, transport, gate, fixture) = CreateTools();
        using (fixture)
        {
            // 未打开详情（只有背景列表卡片）
            transport.NextObservation = new Observation
            {
                Url = "https://www.xiaohongshu.com/explore",
                TabId = 77,
                Elements = [El("xhs.pub_feed_card"), El("xhs.pub_profile_self_link", attributes: new Dictionary<string, string> { ["href"] = "/user/profile/6561add0000000000802c0cd" })],
            };
            var notOpen = JsonDocument.Parse(await tools.ExecuteAsync(new ModelToolCall("t2", "read_public_note", new JsonObject { ["save_snapshot"] = true }), CancellationToken.None)).RootElement;
            Assert.False(notOpen.GetProperty("ok").GetBoolean());
            Assert.Equal("note_detail_not_open", notOpen.GetProperty("error").GetProperty("code").GetString());
            Assert.Null(fixture.Store.GetLatestPublicNoteSnapshot("xiaohongshu", NoteId));

            // 可见登录弹窗 -> login_required
            var loginObs = DetailObs("https://www.xiaohongshu.com/explore");
            loginObs.Elements.Add(El("xhs.pub_login_modal", visible: true));
            transport.NextObservation = loginObs;
            var loginJson = JsonDocument.Parse(await tools.ExecuteAsync(new ModelToolCall("t3", "read_public_note", new JsonObject()), CancellationToken.None)).RootElement;
            Assert.False(loginJson.GetProperty("ok").GetBoolean());
            Assert.Equal("login_required", loginJson.GetProperty("error").GetProperty("code").GetString());

            // 安全 404 -> risk_redirect
            transport.NextObservation = DetailObs($"https://www.xiaohongshu.com/404?source=/404/sec_abc&error_code=300013");
            var riskJson = JsonDocument.Parse(await tools.ExecuteAsync(new ModelToolCall("t4", "read_public_note", new JsonObject()), CancellationToken.None)).RootElement;
            Assert.Equal("risk_redirect", riskJson.GetProperty("error").GetProperty("code").GetString());

            // 浏览器互斥门被占用 -> browser_busy
            transport.NextObservation = DetailObs();
            Assert.True(gate.Wait(0));
            try
            {
                var busyJson = JsonDocument.Parse(await tools.ExecuteAsync(new ModelToolCall("t5", "read_public_note", new JsonObject()), CancellationToken.None)).RootElement;
                Assert.False(busyJson.GetProperty("ok").GetBoolean());
                Assert.Equal("browser_busy", busyJson.GetProperty("error").GetProperty("code").GetString());
            }
            finally
            {
                gate.Release();
            }
            Assert.All(transport.CommandLog, c => Assert.Equal("observe", c));
        }
    }

    [Fact]
    public async Task Public_note_parser_handles_unknown_like_state_truncation_and_abbreviated_counts()
    {
        var obs = DetailObs() with
        {
            Elements = DetailObs().Elements.Where(e => e.Key is not ("xhs.pub_note_like_use" or "xhs.pub_note_collect_use" or "xhs.pub_note_like_count" or "xhs.pub_video_player" or "xhs.pub_note_desc")).ToList(),
        };
        obs.Elements.Add(El("xhs.pub_note_like_count", "1.2万"));
        obs.Elements.Add(El("xhs.pub_note_desc", value: new string('甲', 4200)));

        var detail = PublicNoteParser.Parse(obs)!;
        Assert.Null(detail.IsLiked);
        Assert.Null(detail.IsCollected);
        Assert.Equal(12000L, detail.LikeCount);
        Assert.True(detail.BodyTruncated);
        Assert.Equal(4000, detail.Body.Length);
        Assert.Equal("image", detail.MediaKind);
        Assert.Equal("https://www.xiaohongshu.com/explore/6b0fd40b000000003201d55d", detail.Url);
        Assert.Equal(1234L, PublicNoteParser.ParseCount("1,234"));
        Assert.Equal(38000L, PublicNoteParser.ParseCount("3.8万"));
    }
}
