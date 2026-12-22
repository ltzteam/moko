using System.Text.Json;
using Moko.Publishing;
using Moko.Publishing.Twitter;
using Xunit;

namespace Moko.Tests;

public sealed class TwitterRecordedReplayTests
{
    private static Observation LoadRecorded(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
        return JsonSerializer.Deserialize<Observation>(File.ReadAllText(path), MokoJson.Options)!;
    }

    [Fact]
    public void Recorded_failure_observation_with_stale_dialog_text_proceeds_instead_of_blocking()
    {
        var seq9 = LoadRecorded("recorded-fail-seq9.json");
        // 前置确认这份用户真实失败快照确实带有旧 content.js 算出的撰写弹窗 dialog_text 污染
        Assert.Contains("What’s happening?", seq9.PageState["dialog_text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains(seq9.Elements, e => e.Key == "twitter.body" && e.Visible);

        var adapter = new TwitterAdapter();
        var draft = new PublishDraft("d", "twitter", 1, 1, null, "真实快照重放正文", [], ["Moko"],
            new System.Text.Json.Nodes.JsonObject { ["editor_url"] = TwitterAdapter.HomeUrl });
        var state = adapter.InitialState(draft) with { Step = "await_editor" };

        // 连续多次驱动下一步：绝不能因为旧 dialog_text 报「非撰写弹窗」
        var decision = adapter.Next(state, seq9);
        for (var i = 0; i < 3 && decision.Type == DecisionType.Act && decision.State.Step == "await_editor"; i++)
        {
            decision = adapter.Next(decision.State, seq9);
        }
        Assert.NotEqual(DecisionType.NeedsHuman, decision.Type);
        Assert.Equal("preflight", decision.State.Step);
    }

    [Fact]
    public async Task Full_replay_of_recorded_opening_and_ready_observations_completes_post()
    {
        var seq6 = LoadRecorded("recorded-fail-seq6.json");
        var seq9 = LoadRecorded("recorded-fail-seq9.json");
        var adapter = new TwitterAdapter();
        var executor = new ReplayExecutor(seq6, seq9);
        var draft = new PublishDraft("d", "twitter", 1, 1, null, "重放测试推文", [], [],
            new System.Text.Json.Nodes.JsonObject { ["editor_url"] = TwitterAdapter.HomeUrl });

        var result = await new SerialRunner().RunAsync(adapter, executor, draft, CancellationToken.None);

        Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
        Assert.Equal("重放测试推文", executor.CurrentBody);
        Assert.Single(executor.Actions, a => a.Committing);
    }

    [Fact]
    public void Real_modal_prompts_via_guard_elements_still_stop()
    {
        var adapter = new TwitterAdapter();
        var state = adapter.InitialState(new PublishDraft("d", "twitter", 1, 1, null, "正文", [], [], new System.Text.Json.Nodes.JsonObject())) with { Step = "open_composer" };

        // 即使有非空 guard_dialog 或可见非 toast 错误节点（不依赖 page_state），仍然拦截
        var modalPrompt = new Observation
        {
            Url = "https://x.com/home",
            TabId = 1,
            Elements =
            [
                new ElementSnapshot { Key = "twitter.profile_link", Visible = true, Enabled = true, Bounds = new Rect(0, 0, 100, 30), Attributes = new Dictionary<string, string> { ["href"] = "/moko_local" } },
                new ElementSnapshot { Key = "twitter.guard_dialog", Role = "dialog", Text = "Discard post? 要放弃吗", Visible = true, Enabled = true, Bounds = new Rect(100, 100, 300, 200) },
            ],
        };
        var d1 = adapter.Next(state, modalPrompt);
        Assert.Equal(DecisionType.NeedsHuman, d1.Type);
        Assert.Contains("Discard post?", d1.Message, StringComparison.Ordinal);

        var errorAlert = new Observation
        {
            Url = "https://x.com/home",
            TabId = 1,
            Elements =
            [
                new ElementSnapshot { Key = "twitter.profile_link", Visible = true, Enabled = true, Bounds = new Rect(0, 0, 100, 30), Attributes = new Dictionary<string, string> { ["href"] = "/moko_local" } },
                new ElementSnapshot { Key = "twitter.guard_error", Role = "alert", Text = "Something went wrong", Visible = true, Enabled = true, Bounds = new Rect(100, 10, 300, 40), Safe = true },
            ],
        };
        var d2 = adapter.Next(state, errorAlert);
        Assert.Equal(DecisionType.NeedsHuman, d2.Type);
        Assert.Contains("Something went wrong", d2.Message, StringComparison.Ordinal);
    }

    private sealed class ReplayExecutor(Observation seq6, Observation seq9) : IEffectExecutor
    {
        public string CurrentBody { get; private set; } = "";
        private readonly List<Observation> _scripted = [seq6.DeepCopy(), seq9.DeepCopy()];
        public List<BrowserAction> Actions { get; } = [];

        public Task BeforeTaskAsync(string? entryUrl, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            if (_scripted.Count > 0)
            {
                var next = _scripted[0];
                _scripted.RemoveAt(0);
                return Task.FromResult(next);
            }
            // 后续基于 seq9 生成填写后 / 成功 toast 后的快照
            var current = seq9.DeepCopy();
            current = current with { Elements = current.Elements.Where(e => e.Key != "twitter.toast").ToList(), Url = "https://x.com/compose/post" };
            var body = current.Elements.First(e => e.Key == "twitter.body");
            body.Value = CurrentBody;
            body.Enabled = true;
            var post = current.Elements.First(e => e.Key == "twitter.post");
            post.Enabled = CurrentBody.Length > 0;
            post.Safe = post.Enabled;
            post.Attributes["aria-disabled"] = CurrentBody.Length > 0 ? "false" : "true";
            if (post.Enabled) post.Attributes.Remove("disabled");
            if (CurrentBody.Length > 0 && _posted)
            {
                current.Elements.Add(new ElementSnapshot { Key = "twitter.toast", Text = "Your post was sent. View", Visible = true, Enabled = true, Bounds = new Rect(200, 10, 260, 40) });
            }
            return Task.FromResult(current);
        }

        private bool _posted;
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            if (action.Kind == ActionType.PasteText) CurrentBody = action.Text ?? "";
            if (action.Committing) _posted = true;
            return Task.CompletedTask;
        }
    }
}
