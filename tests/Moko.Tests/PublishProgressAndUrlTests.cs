using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Desktop.Services;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Twitter;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class PublishProgressAndUrlTests
{
    [Fact]
    public async Task SerialRunner_reports_committing_progress_before_running_commit_action()
    {
        var adapter = new TwoStepUrlAdapter();
        var sawCommittingProgress = false;
        var commitProgressSeenBeforeAction = false;
        var executor = new CallbackExecutor(action =>
        {
            if (action.Committing) commitProgressSeenBeforeAction = sawCommittingProgress;
        });
        var progress = new SyncProgress<SerialRunnerProgress>(p =>
        {
            if (p.Step == "committing") sawCommittingProgress = true;
        });

        var result = await new SerialRunner().RunAsync(adapter, executor, new PublishDraft("1", "twitter", 1, 1, "", "正文", [], [], []), CancellationToken.None, progress);

        Assert.Equal(PublishTaskStatus.Succeeded, result.Status);
        Assert.True(commitProgressSeenBeforeAction);
    }

    [Fact]
    public void Twitter_confirm_extracts_status_url_but_never_requires_it()
    {
        var adapter = new TwitterAdapter();
        var withLink = new TwitterAdapterTests.SimulatedTwitterBrowser { Toast = "Your post was sent. View", ToastLinkHref = "/moko_local/status/1782345678901234567" };
        var state = adapter.InitialState(DraftForTwitter(withLink)) with { Step = "confirm" };
        state.Data["account_handle"] = withLink.Account;

        var decision = adapter.Next(state, withLink.Observe());
        Assert.Equal(DecisionType.Succeeded, decision.Type);
        Assert.Equal("https://x.com/moko_local/status/1782345678901234567", decision.State.Data["published_url"]!.GetValue<string>());
        Assert.Equal("1782345678901234567", decision.State.Data["published_id"]!.GetValue<string>());

        var noLink = new TwitterAdapterTests.SimulatedTwitterBrowser { Toast = "Your post was sent. View" };
        var state2 = adapter.InitialState(DraftForTwitter(noLink)) with { Step = "confirm" };
        state2.Data["account_handle"] = noLink.Account;
        var decision2 = adapter.Next(state2, noLink.Observe());
        Assert.Equal(DecisionType.Succeeded, decision2.Type);
        Assert.False(decision2.State.Data.ContainsKey("published_url"));
    }

    [Fact]
    public void Xiaohongshu_confirm_extracts_note_url_and_succeeds_without_it()
    {
        var adapter = new XiaohongshuAdapter();
        var noteUrl = "https://www.xiaohongshu.com/explore/65f0000000000000000000aa";

        foreach (var href in new string?[] { noteUrl, null })
        {
            var page = JsonSerializer.Deserialize<Observation>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-editor.json")), MokoJson.Options)!;
            page = page with { Url = "https://creator.xiaohongshu.com/publish/success" };
            var account = ((IPlatformTargetReader)adapter).ReadAccount(page);
            Assert.NotNull(account);

            var config = new JsonObject { ["account_id"] = account!.AccountId, ["red_id"] = account.DisplayName };
            var state = adapter.InitialState(new PublishDraft("1", "xiaohongshu", 1, 1, "测试标题", "测试正文", [], [], config)) with { Step = "confirm" };

            if (href is not null)
            {
                page.Elements.Add(new ElementSnapshot { Key = "xhs.note_link", Role = "link", Bounds = new Rect(10, 10, 60, 20), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["href"] = href } });
            }

            var decision = adapter.Next(state, page);
            Assert.Equal(DecisionType.Succeeded, decision.Type);
            if (href is not null)
            {
                Assert.Equal(noteUrl, decision.State.Data["published_url"]!.GetValue<string>());
                Assert.Equal("65f0000000000000000000aa", decision.State.Data["published_id"]!.GetValue<string>());
            }
            else
            {
                Assert.False(decision.State.Data.ContainsKey("published_url"));
            }
        }
    }

    private static PublishDraft DraftForTwitter(TwitterAdapterTests.SimulatedTwitterBrowser browser) =>
        new("1", "twitter", 1, 1, "", "正文", [], [], new JsonObject { ["editor_url"] = browser.Url, ["account_id"] = browser.Account });

    [Fact]
    public async Task Full_pipeline_persists_running_commit_flag_and_published_url_atomically_on_success()
    {
        using var fixture = new TestStore();
        var draft = fixture.Store.CreateDraft(fixture.Store.CreateSession("真管线").Id, TestData.Content("", "纯文本测试"), PlatformIds.Twitter);
        var adapter = new TwoStepUrlAdapter();
        var sawRunningCommitBeforeClick = false;
        var executor = new CallbackExecutor(action =>
        {
            if (action.Committing)
            {
                var t = fixture.Store.GetLatestPublishTaskForDraft(draft.Id);
                sawRunningCommitBeforeClick = t is { Status: PublishRunStatus.Running, CommitAttempted: true };
            }
        });
        var adapters = new Dictionary<string, IPlatformAdapter> { [PlatformIds.Twitter] = adapter };
        var taskRunner = new PublishTaskRunner(fixture.Store, new SerialRunner(), executor, adapters);
        var service = new PublishService(fixture.Store, taskRunner);
        var progressEvents = new List<PublishTask>();
        service.TaskProgressed += t => progressEvents.Add(t);
        var preflight = new InlinePreflight();
        service.SetPreflight(preflight);

        var prepared = service.PrepareBatch(draft.CreationId, [draft.Id]);
        await service.CheckTargetAsync(prepared.Confirmations[0].Id, CancellationToken.None);
        await service.ConfirmBatchAsync(prepared.Batch.Id, prepared.Confirmations.Select(c => c.Id).ToArray());

        for (var i = 0; i < 200; i++)
        {
            if (fixture.Store.GetPublishBatch(prepared.Batch.Id)!.Status is PublishBatchStatus.Completed or PublishBatchStatus.Failed) break;
            await Task.Delay(20);
        }

        Assert.True(sawRunningCommitBeforeClick, "点击 committing 动作时数据库中已是 running 且 commit_attempted=1");
        Assert.True(progressEvents.Count > 0, "运行中应通过 TaskProgressed 发出实时进度");
        var task = fixture.Store.ListPublishTasksByBatch(prepared.Batch.Id).Single();
        Assert.Equal("https://x.com/creator/status/555566667777888899", task.PublishedUrl);
        var savedDraft = fixture.Store.GetDraft(draft.Id)!;
        Assert.Equal(DraftStatus.Submitted, savedDraft.Status);
        Assert.Equal("https://x.com/creator/status/555566667777888899", savedDraft.PublishedUrl);
        Assert.Equal("555566667777888899", savedDraft.PlatformContentId);
        Assert.NotNull(savedDraft.PublishedAt);
        Assert.True(fixture.Store.GetPublishTaskDetail(task.Id)!.Events.Count > 0);
    }

    private sealed class InlinePreflight : IPublishTargetPreflight
    {
        public Task<PublishTarget> CheckAsync(CreationDraft draft, CancellationToken cancellationToken) =>
            Task.FromResult(new PublishTarget("fp", "creator", "creator"));
    }

    private sealed class SyncProgress<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }

    private sealed class SpyExecutor(IEffectExecutor inner, Action onCommitStart) : IEffectExecutor
    {
        public Task BeforeTaskAsync(string? entryUrl, CancellationToken cancellationToken) => inner.BeforeTaskAsync(entryUrl, cancellationToken);
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => inner.ObserveAsync(query, cancellationToken);
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            if (action.Committing) onCommitStart();
            return inner.ExecuteAsync(action, observation, cancellationToken);
        }
    }

    private sealed class CallbackExecutor(Action<BrowserAction> beforeAction) : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) =>
            Task.FromResult(new Observation { Url = "https://x.com/home" });
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            beforeAction(action);
            return Task.CompletedTask;
        }
    }

    private sealed class TwoStepUrlAdapter : IPlatformAdapter
    {
        public PlatformDescriptor Descriptor { get; } = new("twitter", "Twitter", "test", 1, []);
        public IReadOnlyList<ValidationIssue> Validate(PublishDraft draft) => [];
        public AdapterState InitialState(PublishDraft draft) => AdapterState.Create("act");
        public AdapterDecision Next(AdapterState state, Observation observation)
        {
            if (state.Step == "act")
                return AdapterDecision.Act(state with { Step = "confirm" }, new BrowserAction { Kind = ActionType.Click, Target = "publish", Committing = true });
            state.Data["published_url"] = "https://x.com/creator/status/555566667777888899";
            state.Data["published_id"] = "555566667777888899";
            return AdapterDecision.Succeeded(state, "已明确确认");
        }
    }
}
