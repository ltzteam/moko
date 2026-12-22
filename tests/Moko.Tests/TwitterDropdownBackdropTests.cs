using System.Text.Json.Nodes;
using Moko.Publishing;
using Moko.Publishing.Twitter;
using Xunit;

namespace Moko.Tests;

public sealed class TwitterDropdownBackdropTests
{
    private const string Body = "测试正文内容，包含完整的一行文字。";
    private static readonly string[] Tags = ["mac", "macos"];

    private static string FullText => TwitterText.BuildText(Body, Tags);

    private static Observation MakeObs(bool backdrop, double backdropW = 1312, double backdropH = 952, string? bodyValue = null) => new()
    {
        Url = "https://x.com/compose/post",
        TabId = 7,
        Elements = BuildElements(backdrop, backdropW, backdropH, bodyValue ?? FullText),
        Window = new BrowserWindowMetrics(0, 0, 1312, 1095, 1312, 952, 2),
    };

    private static List<ElementSnapshot> BuildElements(bool backdrop, double bw, double bh, string bodyVal)
    {
        var list = new List<ElementSnapshot>
        {
            new() { Key = "twitter.body", Role = "textbox", Value = bodyVal, Bounds = new Rect(120, 120, 520, 160), Visible = true, Enabled = true, Safe = true },
            new() { Key = "twitter.file", Role = "file", Visible = false, Enabled = true, Multiple = true, Bounds = new Rect(0, 0, 0, 0), Attributes = new Dictionary<string, string> { ["accept"] = "image/png" } },
            new() { Key = "twitter.upload_surface", Role = "button", Text = "Add photos or video", Visible = true, Enabled = true, Safe = true, Bounds = new Rect(120, 320, 40, 36) },
            new() { Key = "twitter.post", Role = "button", Text = "Post", Visible = true, Enabled = true, Safe = true, Bounds = new Rect(540, 420, 90, 36) },
            new() { Key = "twitter.profile_link", Role = "link", Visible = true, Enabled = true, Safe = true, Bounds = new Rect(20, 400, 140, 40), Attributes = new Dictionary<string, string> { ["href"] = "/moko_local" } },
        };
        if (backdrop)
        {
            list.Add(new ElementSnapshot { Key = "twitter.dropdown_backdrop", Visible = true, Enabled = true, Safe = true, Bounds = new Rect(0, 0, bw, bh), Text = "" });
        }
        return list;
    }

    private static PublishDraft Draft() => new("d", "twitter", 1, 1, null, Body, [], Tags, new JsonObject { ["editor_url"] = "https://x.com/home" });

    [Fact]
    public void Selectors_include_dropdown_backdrop_query()
    {
        var adapter = new TwitterAdapter();
        var keys = adapter.ObservationQuery(adapter.InitialState(Draft())).Selectors.Select(s => s.Key).ToArray();
        Assert.Contains("twitter.dropdown_backdrop", keys);
    }

    [Fact]
    public void Review_dismisses_fullscreen_backdrop_via_escape_before_committing()
    {
        var adapter = new TwitterAdapter();
        var state = adapter.InitialState(Draft()) with { Step = "review" };
        state.Data["account_handle"] = "moko_local";
        state.Data["filled_body"] = FullText;

        var decision = adapter.Next(state, MakeObs(backdrop: true));
        Assert.Equal(DecisionType.Act, decision.Type);
        Assert.Equal(ActionType.KeyPress, decision.Action!.Kind);
        Assert.Equal("Escape", decision.Action.Key);
        Assert.False(decision.Action.Committing); // 关闭浮层不是提交动作

        // 遮罩消失后同一复核步骤立即放行点击 Post
        var afterClear = adapter.Next(decision.State, MakeObs(backdrop: false));
        Assert.Equal(DecisionType.Act, afterClear.Type);
        Assert.True(afterClear.Action!.Committing);
        Assert.Equal("twitter.post", afterClear.Action.Target);
    }

    [Fact]
    public void Body_decision_dismisses_backdrop_before_pasting_and_ignores_small_listbox_containers()
    {
        var adapter = new TwitterAdapter();
        var state = adapter.InitialState(Draft()) with { Step = "body" };
        state.Data["account_handle"] = "moko_local";

        var withBackdrop = adapter.Next(state, MakeObs(backdrop: true, bodyValue: ""));
        Assert.Equal(ActionType.KeyPress, withBackdrop.Action!.Kind);
        Assert.Equal("Escape", withBackdrop.Action.Key);

        // 非全屏尺寸的小容器（如普通 label 紧邻 listbox）不算全屏拦截层，不触发 Escape
        var smallContainer = adapter.Next(state, MakeObs(backdrop: true, backdropW: 380, backdropH: 30, bodyValue: ""));
        Assert.Equal(ActionType.PasteText, smallContainer.Action!.Kind);
    }

    [Fact]
    public void Persistent_backdrop_stops_for_human_after_bounded_attempts_without_committing()
    {
        var adapter = new TwitterAdapter();
        var state = adapter.InitialState(Draft()) with { Step = "review" };
        state.Data["account_handle"] = "moko_local";
        state.Data["filled_body"] = FullText;

        var current = state;
        for (var i = 0; i < 12; i++)
        {
            var d = adapter.Next(current, MakeObs(backdrop: true));
            if (d.Type != DecisionType.Act)
            {
                Assert.Equal(DecisionType.NeedsHuman, d.Type);
                Assert.False(d.Action?.Committing ?? false);
                return;
            }
            Assert.False(d.Action!.Committing);
            current = d.State;
        }
        Assert.Fail("背景层一直不消失时不应无限发 Escape 或提交");
    }

    [Fact]
    public async Task Full_runner_flow_closes_backdrop_after_paste_and_posts_once()
    {
        var exec = new BackdropSimExecutor();
        var result = await new SerialRunner().RunAsync(new TwitterAdapter(), exec, Draft(), CancellationToken.None);

        Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
        Assert.Contains(exec.Actions, a => a.Kind == ActionType.KeyPress && a.Key == "Escape");
        Assert.Single(exec.Actions, a => a.Committing);
        Assert.True(exec.EscapeBeforePostClick);
    }

    private sealed class BackdropSimExecutor : IEffectExecutor
    {
        private string _body = "";
        private bool _backdropOpen;
        private bool _posted;
        private bool _seenEscape;
        public bool EscapeBeforePostClick { get; private set; }
        public List<BrowserAction> Actions { get; } = [];

        public Task BeforeTaskAsync(string? entryUrl, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            var obs = MakeObs(_backdropOpen, bodyValue: _body);
            if (_posted)
            {
                obs.Elements.Add(new ElementSnapshot { Key = "twitter.toast", Text = "Your post was sent. View", Visible = true, Enabled = true, Bounds = new Rect(200, 10, 250, 40) });
            }
            return Task.FromResult(obs);
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            if (action.Kind == ActionType.PasteText)
            {
                _body = action.Text ?? "";
                _backdropOpen = true; // 粘贴末尾 # 标签后触发补全下拉背景板
            }
            if (action.Kind == ActionType.KeyPress && action.Key == "Escape")
            {
                _backdropOpen = false;
                _seenEscape = true;
            }
            if (action.Committing)
            {
                if (_seenEscape && !_backdropOpen) EscapeBeforePostClick = true;
                _posted = true;
            }
            return Task.CompletedTask;
        }

    }
}
