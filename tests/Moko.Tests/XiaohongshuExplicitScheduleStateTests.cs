using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuExplicitScheduleStateTests
{
    [Fact]
    public async Task Explicit_schedule_runner_sets_time_and_submits_only_in_scheduled_mode()
    {
        var adapter = new XiaohongshuAdapter();
        var when = DateTimeOffset.UtcNow.AddHours(5);
        var expectedDisplay = PlatformScheduleTime.FormatShanghai(when);
        var executor = new SchedulePageSimulator(expectedDisplay);
        var image = Path.Combine(Path.GetTempPath(), $"moko-xhs-sch-{Guid.NewGuid()}.png");
        await File.WriteAllBytesAsync(image, [1, 2, 3]);
        try
        {
            var draft = CreateDraft(when, image);
            var result = await new SerialRunner().RunAsync(adapter, executor, draft, CancellationToken.None);

            Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
            Assert.Contains("定时", result.Message, StringComparison.Ordinal);
            Assert.Contains(expectedDisplay, result.Message, StringComparison.Ordinal);
            Assert.Single(executor.Actions, action => action.Committing);
            Assert.Equal(0, executor.CommitsOutsideExpectedSchedule);
            Assert.Equal(expectedDisplay, executor.FinalTimeText);
        }
        finally { File.Delete(image); }
    }

    [Fact]
    public async Task Schedule_input_that_never_accepts_pasted_time_never_commits()
    {
        var adapter = new XiaohongshuAdapter();
        var when = DateTimeOffset.UtcNow.AddHours(5);
        var executor = new SchedulePageSimulator(PlatformScheduleTime.FormatShanghai(when), timeInputIgnoresPaste: true);
        var image = Path.Combine(Path.GetTempPath(), $"moko-xhs-sch-{Guid.NewGuid()}.png");
        await File.WriteAllBytesAsync(image, [1, 2, 3]);
        try
        {
            var draft = CreateDraft(when, image);
            var result = await new SerialRunner().RunAsync(adapter, executor, draft, CancellationToken.None);

            Assert.Equal(PublishTaskStatus.NeedsHuman, result.Status);
            Assert.False(executor.Committed);
            Assert.DoesNotContain(executor.Actions, action => action.Committing);
        }
        finally { File.Delete(image); }
    }

    [Fact]
    public void Review_with_schedule_time_commits_via_closed_shadow_host_with_timed_label()
    {
        var adapter = new XiaohongshuAdapter();
        var when = DateTimeOffset.UtcNow.AddHours(4);
        var display = PlatformScheduleTime.FormatShanghai(when);
        var page = Editor();
        SetValue(page, "xhs.title", "测试标题");
        SetValue(page, "xhs.body", "测试正文");
        AddPreview(page, "blob:first");
        page.Elements.Add(new ElementSnapshot
        {
            Key = "xhs.schedule_switch",
            Role = "switch",
            Visible = true,
            Enabled = true,
            Safe = true,
            Attributes = { ["class"] = "d-switch d-switch-checked", ["aria-checked"] = "true" },
        });
        page.Elements.Add(new ElementSnapshot
        {
            Key = "xhs.schedule_input",
            Value = display,
            Text = display,
            Visible = true,
            Enabled = true,
            Safe = true,
        });

        // 先在普通发布态记录顺序基线并推进到 review 入口，再切为定时态页面（模拟用户开启定时后时间已写好）。
        var baselinePage = page.DeepCopy();
        baselinePage.Elements.Single(e => e.Key == "xhs.schedule_switch").Attributes["class"] = "d-switch";
        baselinePage.Elements.Single(e => e.Key == "xhs.schedule_switch").Attributes["aria-checked"] = "false";
        baselinePage.Elements.Remove(baselinePage.Elements.Single(e => e.Key == "xhs.schedule_input"));

        var draft = CreateDraft(when, "/tmp/a.png");
        var state = adapter.InitialState(draft) with { Step = "preflight" };
        for (var i = 0; i < 20 && state.Step is not ("review" or "schedule"); i++)
        {
            state = adapter.Next(state, baselinePage).State;
        }
        Assert.Equal("schedule", state.Step);
        state = state with { Step = "review" };
        page.Elements.Remove(page.Elements.Single(e => e.Key == "xhs.publish"));
        page.Elements.Add(new ElementSnapshot
        {
            Key = "xhs.publish_host",
            Text = "定时发布",
            Visible = true,
            Enabled = true,
            Safe = true,
            Attributes = { ["submit-text"] = "定时发布" },
        });

        var decision = adapter.Next(state, page);
        Assert.Equal(DecisionType.Act, decision.Type);
        Assert.True(decision.Action!.Committing);
        Assert.Equal("xhs.publish_host", decision.Action.Target);
    }

    [Fact]
    public void Sensing_and_selectors_declare_schedule_input_and_feature()
    {
        var adapter = new XiaohongshuAdapter();
        var profile = ((IPlatformSensingProvider)adapter).SensingProfile;
        Assert.Contains(((IPlatformSelectorSource)adapter).Selectors, s => s.Key == "xhs.schedule_input");
        Assert.Contains(profile.Features, feature => feature.Id == "compose.schedule");
        Assert.Equal(["compose_editor"], profile.Features.Single(f => f.Id == "compose.schedule").ApplicablePageStateIds);
    }


    private static PublishDraft CreateDraft(DateTimeOffset when, string imagePath) => new("d", "xiaohongshu", 1, 1, "测试标题", "测试正文", [imagePath], [], new JsonObject
    {
        ["account_id"] = "user-1",
        ["red_id"] = "red-1",
        ["platform_options"] = JsonSerializer.SerializeToNode(new Moko.Domain.PlatformDraftOptions(ScheduleEnabled: true, ScheduleTime: when), MokoJson.Options),
    });

    private static Observation Editor() => JsonSerializer.Deserialize<Observation>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-editor.json")), MokoJson.Options)!;

    private static void SetValue(Observation page, string key, string value) => page.Elements.Single(e => e.Key == key).Value = value;

    private static void AddPreview(Observation page, string src) => page.Elements.Add(new ElementSnapshot
    {
        Key = "xhs.preview",
        Text = src,
        Visible = true,
        Enabled = true,
        Safe = true,
        Attributes = { ["src"] = src },
    });

    private sealed class SchedulePageSimulator(string expectedDisplay, bool timeInputIgnoresPaste = false) : IEffectExecutor
    {
        private bool _scheduleOn;
        private string _timeText = "";
        private string _title = "";
        private string _body = "";
        private bool _uploaded;
        private bool _committed;

        public List<BrowserAction> Actions { get; } = [];
        public int CommitsOutsideExpectedSchedule { get; private set; }
        public bool Committed => _committed;
        public string FinalTimeText => _timeText;

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            if (_committed)
            {
                var success = Editor() with { Url = "https://creator.xiaohongshu.com/publish/success" };
                success.Elements.Add(new ElementSnapshot { Key = "xhs.success", Text = "定时发布设置成功", Visible = true, Enabled = true, Safe = true });
                return Task.FromResult(success);
            }
            var page = Editor();
            SetValue(page, "xhs.title", _title);
            SetValue(page, "xhs.body", _body);
            if (_uploaded) AddPreview(page, "blob:first");
            page.Elements.Single(e => e.Key == "xhs.publish").Text = _scheduleOn ? "定时发布" : "发布";
            page.Elements.Add(new ElementSnapshot
            {
                Key = "xhs.schedule_switch",
                Role = "switch",
                Visible = true,
                Enabled = true,
                Safe = true,
                Attributes = new Dictionary<string, string>
                {
                    ["class"] = _scheduleOn ? "d-switch d-switch-checked" : "d-switch",
                    ["aria-checked"] = _scheduleOn ? "true" : "false",
                },
            });
            if (_scheduleOn)
            {
                page.Elements.Add(new ElementSnapshot
                {
                    Key = "xhs.schedule_input",
                    Value = _timeText,
                    Text = _timeText,
                    Visible = true,
                    Enabled = true,
                    Safe = true,
                });
            }
            return Task.FromResult(page);
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            if (action.Kind == ActionType.UploadFiles) _uploaded = true;
            if (action.Kind == ActionType.Click && action.Target == "xhs.schedule_switch") _scheduleOn = !_scheduleOn;
            if (action.Kind == ActionType.PasteText && action.Target == "xhs.schedule_input" && !timeInputIgnoresPaste) _timeText = action.Text ?? "";
            if (action.Kind == ActionType.PasteText && action.Target == "xhs.title") _title = action.Text ?? "";
            if (action.Kind == ActionType.PasteText && action.Target == "xhs.body") _body = action.Text ?? "";
            if (action.Committing)
            {
                if (!_scheduleOn || _timeText != expectedDisplay) CommitsOutsideExpectedSchedule++;
                _committed = true;
            }
            return Task.CompletedTask;
        }
    }
}
