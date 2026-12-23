using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Domain;
using Xunit;

namespace Moko.Tests;

public sealed class BatchPublishAgentTests
{
    [Fact]
    public async Task Prepare_publish_with_platforms_creates_pending_batch_card_without_publishing()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("AI 批次准备");
        var xhs = fixture.Store.CreateDraft(session.Id, TestData.Content("标题", "正文"), PlatformIds.Xiaohongshu);
        var tw = fixture.Store.CreateVariant(xhs.CreationId, TestData.Content("", "推文"), PlatformIds.Twitter);
        var tools = new CreativeTools(fixture.Store, fixture.Creations, session.Id, new HashSet<Guid>());

        var json = await tools.ExecuteAsync(new ModelToolCall("p1", "prepare_publish", new JsonObject
        {
            ["platforms"] = new JsonArray("xiaohongshu", "twitter"),
        }), CancellationToken.None);

        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), json);
        Assert.True(doc.RootElement.GetProperty("requires_user_confirmation").GetBoolean());
        var batchId = doc.RootElement.GetProperty("batch_id").GetGuid();
        Assert.Equal(2, doc.RootElement.GetProperty("confirmation_ids").GetArrayLength());
        Assert.Equal(2, fixture.Store.ListPublishConfirmationsByBatch(batchId).Count);
        Assert.Empty(fixture.Store.ListPublishTasksByBatch(batchId));
        Assert.Equal(DraftStatus.Draft, fixture.Store.GetDraft(xhs.Id)!.Status);
        Assert.Equal(DraftStatus.Draft, fixture.Store.GetDraft(tw.Id)!.Status);
    }

    [Fact]
    public async Task Agent_prepare_publish_emits_PublishPrepared_with_batch_and_excludes_submitted_variant()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("AI 批次卡");
        var xhs = fixture.Store.CreateDraft(session.Id, TestData.Content("标题", "正文"), PlatformIds.Xiaohongshu);
        var tw = fixture.Store.CreateVariant(xhs.CreationId, TestData.Content("", "推文"), PlatformIds.Twitter);
        fixture.Store.SetDraftStatus(tw.Id, DraftStatus.Submitted);

        var model = new FakeChatModel(
            [new ToolCallDelta(new ModelToolCall("t1", "prepare_publish", new JsonObject { ["platforms"] = new JsonArray("xiaohongshu", "twitter") }))],
            [new TextDelta("已生成发布核对卡，请核对后确认。")]);
        var agent = new CreativeAgent(fixture.Store, fixture.Creations, model, CreativeSkill.Load());
        PublishConfirmation? prepared = null;
        await agent.SendAsync(new AgentRequest(session.Id, "准备同时发布这两个平台", [], []), e =>
        {
            if (e.Type == AgentEventType.PublishPrepared) prepared = e.Confirmation;
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.NotNull(prepared);
        Assert.NotNull(prepared!.BatchId);
        Assert.Single(fixture.Store.ListPublishConfirmationsByBatch(prepared.BatchId!.Value));
        Assert.Equal(DraftStatus.Submitted, fixture.Store.GetDraft(tw.Id)!.Status);
        Assert.Empty(fixture.Store.ListPublishTasksByBatch(prepared.BatchId.Value));
    }
}
