using System.Text.Json;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuScheduleGuardTests
{
    [Fact]
    public void Scheduled_button_without_operable_switch_never_commits()
    {
        var adapter = new XiaohongshuAdapter();
        var state = ReadyForReview(adapter);

        var page = ReviewPage("定时发布");
        var decision = adapter.Next(state, page);

        Assert.Equal(DecisionType.NeedsHuman, decision.Type);
        Assert.Contains("定时", decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Scheduled_publish_host_submit_text_never_commits()
    {
        var adapter = new XiaohongshuAdapter();
        var state = ReadyForReview(adapter);
        var page = ReviewPage("发布");
        page.Elements.Remove(page.Elements.Single(element => element.Key == "xhs.publish"));
        page.Elements.Add(new ElementSnapshot
        {
            Key = "xhs.publish_host",
            Role = "button",
            Text = "定时发布",
            Visible = true,
            Enabled = true,
            Safe = true,
            Attributes = { ["submit-text"] = "定时发布" },
        });

        var decision = adapter.Next(state, page);

        Assert.Equal(DecisionType.NeedsHuman, decision.Type);
        Assert.False(decision.Action?.Committing ?? false);
    }

    [Fact]
    public void Switch_on_is_turned_off_before_normal_publish_commit()
    {
        var adapter = new XiaohongshuAdapter();
        var state = ReadyForReview(adapter);

        var scheduled = ReviewPage("定时发布");
        AddSwitch(scheduled, on: true);
        var close = adapter.Next(state, scheduled);

        Assert.Equal(DecisionType.Act, close.Type);
        Assert.Equal(ActionType.Click, close.Action!.Kind);
        Assert.Equal("xhs.schedule_switch", close.Action.Target);
        Assert.False(close.Action.Committing);

        var normal = ReviewPage("发布");
        AddSwitch(normal, on: false);
        var commit = adapter.Next(close.State, normal);

        Assert.Equal(DecisionType.Act, commit.Type);
        Assert.Equal(ActionType.Click, commit.Action!.Kind);
        Assert.Equal("xhs.publish", commit.Action.Target);
        Assert.True(commit.Action.Committing);
    }

    [Fact]
    public void Stuck_schedule_switch_stops_with_human_after_bounded_retries()
    {
        var adapter = new XiaohongshuAdapter();
        var state = ReadyForReview(adapter);
        var page = ReviewPage("定时发布");
        AddSwitch(page, on: true);

        var actions = new List<BrowserAction>();
        var current = state;
        AdapterDecision? last = null;
        for (var i = 0; i < 10; i++)
        {
            last = adapter.Next(current, page);
            if (last.Action is { } action) actions.Add(action);
            if (last.Type != DecisionType.Act) break;
            current = last.State;
        }

        Assert.NotNull(last);
        Assert.Equal(DecisionType.NeedsHuman, last!.Type);
        Assert.Contains("定时", last.Message, StringComparison.Ordinal);
        Assert.NotEmpty(actions);
        Assert.All(actions, action =>
        {
            Assert.False(action.Committing);
            Assert.Equal("xhs.schedule_switch", action.Target);
        });
    }

    [Fact]
    public void Unknown_schedule_switch_state_never_commits_or_clicks_switch()
    {
        var adapter = new XiaohongshuAdapter();
        var state = ReadyForReview(adapter);
        var page = ReviewPage("发布");
        page.Elements.Add(new ElementSnapshot
        {
            Key = "xhs.schedule_switch",
            Role = "switch",
            Visible = true,
            Enabled = true,
            Safe = true,
            Attributes = { ["class"] = "custom-control" },
        });

        var decision = adapter.Next(state, page);

        Assert.Equal(DecisionType.NeedsHuman, decision.Type);
        Assert.Contains("定时", decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Runner_closes_accidental_schedule_mode_then_publishes_normally()
    {
        var adapter = new XiaohongshuAdapter();
        var executor = new SimulatedScheduleExecutor(scheduleInitiallyOn: true);
        var image = Path.Combine(Path.GetTempPath(), $"moko-xhs-{Guid.NewGuid()}.png");
        await File.WriteAllBytesAsync(image, [1, 2, 3]);
        try
        {
            var draft = Draft() with
            {
                AssetIds = [image],
                Config = new System.Text.Json.Nodes.JsonObject { ["account_id"] = "user-1", ["red_id"] = "red-1" },
            };
            var result = await new SerialRunner().RunAsync(adapter, executor, draft, CancellationToken.None);

            Assert.Equal(PublishTaskStatus.Succeeded, result.Status);
            Assert.Single(executor.Actions, action => action.Committing);
            Assert.Single(executor.Actions, action => action.Kind == ActionType.Click && action.Target == "xhs.schedule_switch" && !action.Committing);
        }
        finally { File.Delete(image); }
    }

    [Fact]
    public void Sensing_profile_references_schedule_switch_without_touching_commit_protection()
    {
        var adapter = new XiaohongshuAdapter();
        var profile = ((Moko.Publishing.IPlatformSensingProvider)adapter).SensingProfile;
        var selectors = ((Moko.Publishing.IPlatformSelectorSource)adapter).Selectors;

        Assert.Contains(selectors, selector => selector.Key == "xhs.schedule_switch");
        Assert.Contains(profile.Features, feature => feature.OptionalControlSelectorKeys.Contains("xhs.schedule_switch"));
        Assert.DoesNotContain("xhs.schedule_switch", profile.ProtectedCommitSelectorKeys);
    }

    private static AdapterState ReadyForReview(XiaohongshuAdapter adapter)
    {
        var baseline = ReviewPage("发布");
        var state = adapter.InitialState(Draft()) with { Step = "preflight" };
        for (var i = 0; i < 15 && state.Step != "review"; i++)
        {
            var decision = adapter.Next(state, baseline);
            Assert.NotEqual(DecisionType.NeedsHuman, decision.Type);
            state = decision.State;
        }
        Assert.Equal("review", state.Step);
        return state;
    }

    private static PublishDraft Draft() => new("draft-1", "xiaohongshu", 1, 1, "测试标题", "测试正文", ["/tmp/one.png"], [], new System.Text.Json.Nodes.JsonObject { ["account_id"] = "user-1", ["red_id"] = "red-1" });

    private static Observation ReviewPage(string publishText)
    {
        var page = JsonSerializer.Deserialize<Observation>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-editor.json")), MokoJson.Options)!;
        page.Elements.Single(element => element.Key == "xhs.title").Value = "测试标题";
        page.Elements.Single(element => element.Key == "xhs.body").Value = "测试正文";
        page.Elements.Single(element => element.Key == "xhs.publish").Text = publishText;
        page.Elements.Add(new ElementSnapshot
        {
            Key = "xhs.preview",
            Text = "image 1",
            Visible = true,
            Enabled = true,
            Safe = true,
        });
        return page;
    }

    private static void AddSwitch(Observation page, bool on) => page.Elements.Add(new ElementSnapshot
    {
        Key = "xhs.schedule_switch",
        Role = "switch",
        Visible = true,
        Enabled = true,
        Safe = true,
        Attributes = new Dictionary<string, string>
        {
            ["class"] = on ? "d-switch d-switch-checked" : "d-switch",
            ["aria-checked"] = on ? "true" : "false",
        },
    });

    private sealed class SimulatedScheduleExecutor(bool scheduleInitiallyOn) : IEffectExecutor
    {
        private bool _scheduleOn = scheduleInitiallyOn;
        private bool _committed;

        public List<BrowserAction> Actions { get; } = [];

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            if (_committed)
            {
                var success = Editor() with { Url = "https://creator.xiaohongshu.com/publish/success" };
                success.Elements.Add(new ElementSnapshot { Key = "xhs.success", Text = "发布成功", Visible = true, Enabled = true, Safe = true });
                return Task.FromResult(success);
            }
            var page = Editor();
            SetField(page, "xhs.title", "测试标题");
            SetField(page, "xhs.body", "测试正文");
            page.Elements.Single(element => element.Key == "xhs.publish").Text = _scheduleOn ? "定时发布" : "发布";
            page.Elements.Add(new ElementSnapshot { Key = "xhs.preview", Text = "image 1", Visible = true, Enabled = true, Safe = true });
            AddSwitch(page, on: _scheduleOn);
            return Task.FromResult(page);
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            if (action.Kind == ActionType.Click && action.Target == "xhs.schedule_switch") _scheduleOn = !_scheduleOn;
            if (action.Committing) _committed = true;
            return Task.CompletedTask;
        }

        private static void SetField(Observation page, string key, string value) =>
            page.Elements.Single(element => element.Key == key).Value = value;

        private static Observation Editor() => JsonSerializer.Deserialize<Observation>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-editor.json")), MokoJson.Options)!;
    }
}
