using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Domain;
using Xunit;

namespace Moko.Tests;

public sealed class UpsertPlatformVariantTests
{
    [Fact]
    public void Upsert_tool_is_registered_with_closed_schema()
    {
        var def = Assert.Single(CreativeTools.Definitions, d => d.Name == "upsert_platform_variant");
        Assert.False(def.InputSchema["additionalProperties"]!.GetValue<bool>());
        Assert.Contains("target_platform", def.InputSchema["required"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task Upsert_creates_then_updates_target_variant_with_lineage_undo_and_issues()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("upsert");
        var longBody = string.Concat(Enumerable.Repeat("咖啡馆探店笔记正文。", 50));
        var source = fixture.Store.CreateDraft(session.Id, new DraftContent("长文标题", longBody, ["咖啡"], []), PlatformIds.Xiaohongshu);
        var tools = new CreativeTools(fixture.Store, fixture.Creations, session.Id, new HashSet<Guid>(), PlatformCatalog.CreateRegistry());

        // 省略 body → 使用未截断的基础整理底稿，并返回 validation_issues
        var baseJson = await tools.ExecuteAsync(new ModelToolCall("u1", "upsert_platform_variant", new JsonObject { ["target_platform"] = "twitter" }), CancellationToken.None);
        Guid twId;
        using (var doc = JsonDocument.Parse(baseJson))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), baseJson);
            Assert.True(doc.RootElement.GetProperty("created").GetBoolean());
            twId = doc.RootElement.GetProperty("draft_id").GetGuid();
            Assert.Equal(longBody, doc.RootElement.GetProperty("content").GetProperty("Body").GetString());
            Assert.True(doc.RootElement.GetProperty("validation_issues").GetArrayLength() > 0);
        }
        var createdTw = fixture.Store.GetDraft(twId)!;
        Assert.Equal(source.CreationId, createdTw.CreationId);
        Assert.Equal(source.Id, createdTw.DerivedFromDraftId);

        // 提供改写 body → 更新已有版本并产生可撤销 AI 修订
        var updJson = await tools.ExecuteAsync(new ModelToolCall("u2", "upsert_platform_variant", new JsonObject
        {
            ["target_platform"] = "twitter",
            ["body"] = "精简后的探店推文",
            ["topics"] = new JsonArray("咖啡"),
        }), CancellationToken.None);
        using (var doc = JsonDocument.Parse(updJson))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), updJson);
            Assert.False(doc.RootElement.GetProperty("created").GetBoolean());
            Assert.Equal("精简后的探店推文", doc.RootElement.GetProperty("content").GetProperty("Body").GetString());
            Assert.Equal(0, doc.RootElement.GetProperty("validation_issues").GetArrayLength());
        }

        fixture.Creations.UndoLatestAi(twId);
        Assert.Equal(longBody, fixture.Store.GetDraft(twId)!.Content.Body);

        // 锁定目标拒绝修改
        fixture.Store.SetDraftStatus(twId, DraftStatus.Submitted);
        var lockedJson = await tools.ExecuteAsync(new ModelToolCall("u3", "upsert_platform_variant", new JsonObject
        {
            ["target_platform"] = "twitter",
            ["body"] = "不应写入",
        }), CancellationToken.None);
        using (var doc = JsonDocument.Parse(lockedJson))
        {
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        }
        Assert.Equal(longBody, fixture.Store.GetDraft(twId)!.Content.Body);
    }

    [Fact]
    public async Task Agent_emits_DraftChanged_for_upsert_platform_variant()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("改写适配");
        var source = fixture.Store.CreateDraft(session.Id, new DraftContent("长标题", "长正文内容", ["咖啡"], []), PlatformIds.Xiaohongshu);
        var model = new FakeChatModel(
            [new ToolCallDelta(new ModelToolCall("t1", "upsert_platform_variant", new JsonObject { ["target_platform"] = "twitter", ["source_draft_id"] = source.Id.ToString(), ["body"] = "来自 AI 的推文", ["title"] = "" }))],
            [new TextDelta("已生成 Twitter 版本。")]);
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load(), PlatformCatalog.CreateRegistry());
        var draftsSeen = new List<CreationDraft>();
        var result = await agent.SendAsync(new AgentRequest(session.Id, "把主稿改写成推文", [], []), e =>
        {
            if (e.Draft is not null) draftsSeen.Add(e.Draft);
            return Task.CompletedTask;
        }, CancellationToken.None);

        var tw = Assert.Single(fixture.Store.ListDraftsBySession(result.SessionId), d => d.PlatformId == PlatformIds.Twitter);
        Assert.Equal("来自 AI 的推文", tw.Content.Body);
        Assert.Contains(draftsSeen, d => d.Id == tw.Id && d.Content.Body == "来自 AI 的推文");
    }

    [Fact]
    public void Skill_documents_upsert_platform_variant()
    {
        Assert.Contains("upsert_platform_variant", CreativeSkill.Load());
    }
}
