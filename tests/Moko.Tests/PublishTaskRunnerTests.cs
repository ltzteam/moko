using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Domain;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class PublishTaskRunnerTests
{
    [Fact]
    public async Task Retry_carries_only_the_previous_tasks_resume_evidence()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("创作");
        var draft = fixture.Creations.Create(session.Id, TestData.Content());
        var firstConfirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        var first = fixture.Store.ConfirmPublish(firstConfirmation.Id, draft.Revision, firstConfirmation.Target.Fingerprint);
        var previousState = new AdapterState("topic_hover", new JsonObject
        {
            ["upload_index"] = 1,
            ["tab_id"] = 7UL,
            ["topic_input_base"] = "测试正文\n\n",
        });
        fixture.Store.CompletePublish(new PublishCompletion(first.Id, PublishRunStatus.Failed, MokoJson.Serialize(previousState), "候选点击失败", false, []));
        var secondConfirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        var second = fixture.Store.ConfirmPublish(secondConfirmation.Id, draft.Revision, secondConfirmation.Target.Fingerprint);
        var adapter = new CapturingAdapter();
        var runner = new PublishTaskRunner(fixture.Store, new SerialRunner(), new EmptyExecutor(), new Dictionary<string, IPlatformAdapter>
        {
            [PlatformIds.Xiaohongshu] = adapter,
        });

        await runner.ExecuteAsync(second, CancellationToken.None);

        var config = adapter.Draft!.Config;
        Assert.True(config["resume_required"]!.GetValue<bool>());
        Assert.Equal("topic_hover", config["resume_step"]!.GetValue<string>());
        Assert.Equal(7UL, config["resume_state"]!["tab_id"]!.GetValue<ulong>());
        Assert.Null(config["confirm"]);
    }

    private sealed class CapturingAdapter : IPlatformAdapter
    {
        public PublishDraft? Draft { get; private set; }
        public PlatformDescriptor Descriptor { get; } = new("xiaohongshu", "小红书", "test", 1, []);
        public IReadOnlyList<ValidationIssue> Validate(PublishDraft draft) => [];
        public AdapterState InitialState(PublishDraft draft)
        {
            Draft = draft;
            return AdapterState.Create("start");
        }
        public AdapterDecision Next(AdapterState state, Observation observation) => AdapterDecision.NeedsHuman(state, "停止测试");
    }

    private sealed class EmptyExecutor : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => Task.FromResult(new Observation());
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
