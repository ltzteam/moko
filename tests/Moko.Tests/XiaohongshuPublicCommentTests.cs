using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuPublicCommentTests
{
    private const string NoteId = "6b0fd40b000000003201d55d";

    private static ElementSnapshot Item(string domId, bool sub = false) => new()
    {
        Key = "xhs.pub_comment_item",
        Value = "",
        Visible = true,
        Enabled = true,
        Safe = true,
        Role = "div",
        Bounds = new Rect(600, 200, 360, 80),
        Attributes = new Dictionary<string, string> { ["id"] = domId, ["class"] = sub ? "comment-item comment-item-sub" : "comment-item" },
    };

    private static ElementSnapshot Leaf(string key, string value) => new()
    {
        Key = key,
        Value = value,
        Text = value.Length <= 200 ? value : value[..200],
        Visible = true,
        Enabled = true,
        Safe = true,
        Role = "span",
        Bounds = new Rect(600, 210, 300, 30),
    };

    private static Observation CommentObs(int limitLeafMismatch = 0)
    {
        var items = new List<ElementSnapshot>
        {
            Item("comment-c001"),
            Item("comment-s001", sub: true),
            Item("comment-c002"),
            Item("comment-s002", sub: true),
        };
        var bodies = new List<string>
        {
            "第一条正文-" + new string('长', 300),
            "子回复一",
            "第二条正文",
            "子回复二",
        };
        var authors = new List<string> { "图图\n作者", "momo", "momo", "小红薯" };
        var dates = new List<string> { "12-02河南", "昨天 10:00广东", "12-07广东", "12-07北京" };
        var likes = new List<string> { "1", "赞", "58", "3" };

        var leaves = new List<ElementSnapshot>();
        void AddLeaves(string key, List<string> values)
        {
            var take = values.Count;
            if (key == "xhs.pub_comment_body" && limitLeafMismatch > 0) take -= limitLeafMismatch;
            for (var i = 0; i < take; i++) leaves.Add(Leaf(key, values[i]));
        }
        AddLeaves("xhs.pub_comment_body", bodies);
        AddLeaves("xhs.pub_comment_author", authors);
        AddLeaves("xhs.pub_comment_date", dates);
        AddLeaves("xhs.pub_comment_like", likes);

        return new Observation
        {
            Url = $"https://www.xiaohongshu.com/explore/{NoteId}?xsec_token=abc",
            TabId = 88,
            Window = new BrowserWindowMetrics(0, 0, 1440, 900, 1440, 810, 2),
            Elements = new List<ElementSnapshot>
            {
                new ElementSnapshot { Key = "xhs.pub_note_container", Safe = true, Visible = true },
                ElSelf(),
                ElExpand(),
            }.Concat(items).Concat(leaves).ToList(),
        };
    }

    private static ElementSnapshot ElSelf() => new()
    {
        Key = "xhs.pub_profile_self_link",
        Safe = true,
        Visible = true,
        Attributes = new Dictionary<string, string> { ["href"] = "/user/profile/6561add0000000000802c0cd" },
    };

    private static ElementSnapshot ElExpand() => new() { Key = "xhs.pub_comment_expand", Safe = true, Visible = false, Text = "展开 8 条回复" };

    private static (CreativeTools Tools, PlatformSensingServiceTests.FakeTransportBridge Transport, TestStore Fixture) CreateTools()
    {
        var fixture = new TestStore();
        var registry = PlatformCatalog.CreateRegistry();
        var transport = new PlatformSensingServiceTests.FakeTransportBridge { NextObservation = CommentObs() };
        var service = new PlatformSensingService(registry, transport, new SemaphoreSlim(1, 1));
        var tools = new CreativeTools(fixture.Store, fixture.Creations, fixture.Store.CreateSession("公域评论").Id, new HashSet<Guid>(), registry, service);
        return (tools, transport, fixture);
    }

    [Fact]
    public async Task Read_public_comments_builds_threads_with_full_bodies_and_isolated_snapshot()
    {
        var (tools, transport, fixture) = CreateTools();
        using (fixture)
        {
            Assert.Contains(tools.ToolDefinitions, d => d.Name == "read_public_note_comments");

            var json = await tools.ExecuteAsync(new ModelToolCall("c1", "read_public_note_comments", new JsonObject { ["tab_id"] = 88 }), CancellationToken.None);
            var root = JsonDocument.Parse(json).RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean(), json);
            Assert.Equal(NoteId, root.GetProperty("note_id").GetString());
            Assert.Equal("6561add0000000000802c0cd", root.GetProperty("account_id").GetString());
            Assert.Equal(4, root.GetProperty("loaded_comment_count").GetInt32());
            Assert.Equal(4, root.GetProperty("total_returned_comments").GetInt32());
            Assert.True(root.GetProperty("has_more_expandable_replies").GetBoolean());
            Assert.False(root.GetProperty("partial_parse").GetBoolean());

            var threads = root.GetProperty("comments").EnumerateArray().ToArray();
            Assert.Equal(2, threads.Length);
            Assert.Equal("c001", threads[0].GetProperty("comment_id").GetString());
            Assert.Equal(306, threads[0].GetProperty("body").GetString()!.Length); // 不被 200 字 label 截断
            Assert.Equal("图图", threads[0].GetProperty("author").GetString());
            Assert.True(threads[0].GetProperty("is_author").GetBoolean());
            Assert.Equal(1L, threads[0].GetProperty("like_count").GetInt64());
            var replies0 = threads[0].GetProperty("replies").EnumerateArray().ToArray();
            Assert.Single(replies0);
            Assert.Equal("s001", replies0[0].GetProperty("comment_id").GetString());
            Assert.Equal("c001", replies0[0].GetProperty("parent_comment_id").GetString());
            Assert.Equal("赞", replies0[0].GetProperty("like_text").GetString());
            Assert.Equal("第二条正文", threads[1].GetProperty("body").GetString());
            Assert.Equal("c002", threads[1].GetProperty("replies")[0].GetProperty("parent_comment_id").GetString());

            // 独立快照存储：与 creator 评论管理快照互不混用
            var publicSnap = fixture.Store.GetLatestPublicNoteCommentSnapshot("xiaohongshu", NoteId);
            Assert.NotNull(publicSnap);
            Assert.Empty(fixture.Store.GetLatestNoteComments("xiaohongshu", NoteId));

            Assert.All(transport.CommandLog, c => Assert.Equal("observe", c));
            Assert.Empty(transport.Invocations);

            // limit=1 只取 1 条主评论线程（含其子回复）
            var limited = JsonDocument.Parse(await tools.ExecuteAsync(new ModelToolCall("c2", "read_public_note_comments", new JsonObject { ["limit"] = 1 }), CancellationToken.None)).RootElement;
            Assert.Single(limited.GetProperty("comments").EnumerateArray());
            Assert.Equal(2, limited.GetProperty("total_returned_comments").GetInt32());
            Assert.Equal(4, limited.GetProperty("loaded_comment_count").GetInt32());
        }
    }

    [Fact]
    public async Task Public_page_cannot_be_read_as_creator_comment_manager_or_leak_snapshots()
    {
        var (tools, transport, fixture) = CreateTools();
        using (fixture)
        {
            // 构造公域详情里同时存在会被 creator xhs.comment_row 命中的行
            var obs = CommentObs();
            obs.Elements.Add(new ElementSnapshot
            {
                Key = "xhs.comment_row",
                Safe = true,
                Visible = true,
                Attributes = new Dictionary<string, string> { ["data-comment-id"] = "c001" },
                Value = "公域评论",
            });
            transport.NextObservation = obs;

            var creatorRead = JsonDocument.Parse(await tools.ExecuteAsync(new ModelToolCall("c3", "read_note_comments", new JsonObject { ["note_id"] = NoteId }), CancellationToken.None)).RootElement;
            Assert.False(creatorRead.GetProperty("ok").GetBoolean());
            Assert.Equal("wrong_page_context", creatorRead.GetProperty("error").GetProperty("code").GetString());
            Assert.Empty(fixture.Store.GetLatestNoteComments("xiaohongshu", NoteId));
        }
    }

    [Fact]
    public async Task Mismatched_leaf_counts_never_misattach_bodies_and_limit_is_clamped_to_100()
    {
        var parserResult = PublicNoteCommentParser.Parse(CommentObs(limitLeafMismatch: 1), 30);
        Assert.True(parserResult.PartialParse);
        // 数量不一致时宁可缺失正文也不把 A 的正文错挂到 B 的 comment_id 上
        Assert.All(parserResult.Threads.SelectMany(t => new[] { t }.Concat(t.Replies)), c => Assert.Equal("", c.Body));

        // limit 硬上限 100
        var manyItems = new List<ElementSnapshot>();
        var manyBodies = new List<ElementSnapshot>();
        for (var i = 0; i < 120; i++)
        {
            manyItems.Add(Item($"comment-c{i:D3}"));
            manyBodies.Add(Leaf("xhs.pub_comment_body", "b" + i));
        }
        var bigObs = new Observation
        {
            Url = $"https://www.xiaohongshu.com/explore/{NoteId}",
            Elements = new List<ElementSnapshot> { new() { Key = "xhs.pub_note_container", Safe = true } }.Concat(manyItems).Concat(manyBodies).ToList(),
        };
        var clamped = PublicNoteCommentParser.Parse(bigObs, 999);
        Assert.Equal(100, clamped.Threads.Count);
    }
}
