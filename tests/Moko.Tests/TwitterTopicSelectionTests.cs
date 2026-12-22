using System.Text.Json.Nodes;
using Moko.Publishing;
using Moko.Publishing.Twitter;
using Xunit;

namespace Moko.Tests;

public sealed class TwitterTopicSelectionTests
{
    [Fact]
    public async Task Types_body_once_then_each_hashtag_via_typeahead_first_candidate()
    {
        var sim = new TopicSimBrowser();
        // 候选把 airMirror 规范化为首个候选标签 AirMirror，证明确实点了候选而不是纯文本粘贴
        sim.Catalog["airmirror"] = ["#AirMirror", "#airmirrorX"];
        sim.Catalog["mac"] = ["#mac", "#macbook"];
        var draft = new PublishDraft("t", "twitter", 1, 1, null, "第一段\n\n第二段", [], ["mac", "airmirror"],
            new JsonObject { ["editor_url"] = "https://x.com/home", ["topic_mode"] = "typeahead" });

        var result = await new SerialRunner().RunAsync(new TwitterAdapter(), sim, draft, CancellationToken.None);

        Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
        Assert.Equal("第一段\n\n第二段 #mac #AirMirror", sim.NormalizedBody());

        // 正文只 PasteText 一次（不含话题），话题走 # + 逐字符 InsertText
        var pastes = sim.Actions.Where(a => a.Kind == ActionType.PasteText).ToArray();
        Assert.Single(pastes);
        Assert.DoesNotContain("#", pastes[0].Text, StringComparison.Ordinal);

        // 每个话题都有独立点击候选动作，最终仅 1 次提交
        Assert.Equal(2, sim.CandidateClicks.Count);
        Assert.Single(sim.Actions, a => a.Committing);
        Assert.False(sim.TypeaheadOpen); // 提交前候选弹窗已关闭
    }

    [Fact]
    public async Task Multiple_tags_are_input_in_order_with_clean_separation()
    {
        var sim = new TopicSimBrowser();
        var draft = new PublishDraft("t", "twitter", 1, 1, null, "正文", [], ["alpha", "beta", "gamma"],
            new JsonObject { ["editor_url"] = "https://x.com/home", ["topic_mode"] = "typeahead" });

        var result = await new SerialRunner().RunAsync(new TwitterAdapter(), sim, draft, CancellationToken.None);

        Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
        Assert.Equal("正文 #alpha #beta #gamma", sim.NormalizedBody());
        Assert.Equal(3, sim.CandidateClicks.Count);
    }

    [Fact]
    public async Task Unsuggested_tag_falls_back_to_plain_text_space_without_deleting_anything()
    {
        var sim = new TopicSimBrowser { AllowFallback = true };
        sim.NoPopupTags.Add("brandnewtag"); // X 无此话题候选，不弹窗
        var draft = new PublishDraft("t", "twitter", 1, 1, null, "正文", [], ["brandnewtag"],
            new JsonObject { ["editor_url"] = "https://x.com/home", ["topic_mode"] = "typeahead" });

        var result = await new SerialRunner().RunAsync(new TwitterAdapter(), sim, draft, CancellationToken.None);

        Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
        Assert.Equal("正文 #brandnewtag", sim.NormalizedBody());
        Assert.DoesNotContain(sim.Actions, a => a.Kind == ActionType.KeyPress && a.Key == "Backspace");
        Assert.Empty(sim.CandidateClicks);
    }

    [Fact]
    public void Corrupted_editor_text_during_topic_input_stops_without_deleting()
    {
        var adapter = new TwitterAdapter();
        var draft = new PublishDraft("t", "twitter", 1, 1, null, "正文", [], ["mac"],
            new JsonObject { ["editor_url"] = "https://x.com/home", ["topic_mode"] = "typeahead" });
        var state = adapter.InitialState(draft) with { Step = "topic_chars" };
        state.Data["tag_index"] = 0;
        state.Data["topic_mode"] = "typeahead";
        state.Data["topic_input_base"] = "正文 ";
        state.Data["topic_runes"] = new JsonArray("m", "a", "c");
        state.Data["char_index"] = 1;

        var corrupted = new TopicSimBrowser { Body = "正文 被外部改掉了", CaretIndex = 11, TypeaheadOpen = true };
        var decision = adapter.Next(state, corrupted.Observe());

        Assert.Equal(DecisionType.NeedsHuman, decision.Type);
        Assert.Null(decision.Action);
    }

    private sealed class TopicSimBrowser : IEffectExecutor
    {
        public string Body { get; set; } = "";
        public int CaretIndex { get; set; }
        public string Account { get; set; } = "moko_local";
        public bool TypeaheadOpen { get; set; }
        public string? Toast { get; set; }
        public List<string> Candidates { get; private set; } = [];
        public Dictionary<string, List<string>> Catalog { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> NoPopupTags { get; } = new(StringComparer.Ordinal);
        public bool AllowFallback { get; set; } = true;
        public List<BrowserAction> Actions { get; } = [];
        public List<string> CandidateClicks { get; } = [];

        public TopicSimBrowser()
        {
            Catalog["alpha"] = ["#alpha"];
            Catalog["beta"] = ["#beta"];
            Catalog["gamma"] = ["#gamma"];
            Catalog["mac"] = ["#mac"];
        }

        public string NormalizedBody() => Body.Trim();

        public Task BeforeTaskAsync(string? entryUrl, CancellationToken cancellationToken) => Task.CompletedTask;

        public Observation Observe()
        {
            var elements = new List<ElementSnapshot>
            {
                new() { Key = "twitter.body", Role = "textbox", Value = Body, Bounds = new Rect(100, 100, 520, 160), Visible = true, Enabled = true, Focused = true, CaretAtEnd = CaretIndex >= Body.Length },
                new() { Key = "twitter.file", Role = "file", Bounds = new Rect(0, 0, 0, 0), Visible = false, Enabled = true, Attributes = new Dictionary<string, string> { ["accept"] = "image/png" } },
                new() { Key = "twitter.upload_surface", Role = "button", Text = "Add photos or video", Bounds = new Rect(100, 300, 60, 36), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["aria-label"] = "Add photos or video" } },
                new() { Key = "twitter.post", Role = "button", Text = "Post", Bounds = new Rect(500, 400, 90, 36), Visible = true, Enabled = Body.Length > 0, Safe = Body.Length > 0 },
                new() { Key = "twitter.profile_link", Role = "link", Bounds = new Rect(20, 420, 140, 40), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["href"] = "/" + Account } },
                new() { Key = "twitter.composer_avatar", Role = "presentation", Bounds = new Rect(100, 90, 40, 40), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["data-testid"] = $"UserAvatar-Container-{Account}" } },
            };
            if (Toast is not null)
            {
                elements.Add(new ElementSnapshot { Key = "twitter.toast", Text = Toast, Visible = true, Enabled = true, Bounds = new Rect(200, 10, 260, 40) });
            }
            if (TypeaheadOpen)
            {
                for (var i = 0; i < Candidates.Count; i++)
                {
                    elements.Add(new ElementSnapshot
                    {
                        Key = "twitter.topic_candidate",
                        Role = "option",
                        Text = Candidates[i],
                        Bounds = new Rect(120, 220 + i * 44, 300, 40),
                        Visible = true,
                        Enabled = true,
                    });
                }
            }
            return new Observation
            {
                Url = "https://x.com/home",
                TabId = 9,
                Elements = elements,
                Window = new BrowserWindowMetrics(0, 0, 1000, 760, 1000, 760, 2),
            };
        }

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => Task.FromResult(Observe());

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            switch (action.Kind)
            {
                case ActionType.PasteText:
                    Body = action.Text ?? "";
                    CaretIndex = Body.Length;
                    RefreshTypeahead();
                    break;
                case ActionType.InsertText:
                    InsertAtCaret(action.Text ?? "");
                    break;
                case ActionType.KeyPress when action.Key == "MoveToEnd":
                    CaretIndex = Body.Length;
                    RefreshTypeahead();
                    break;
                case ActionType.Click when action.Target?.StartsWith("twitter.body", StringComparison.Ordinal) == true:
                    CaretIndex = Body.Length; // 模拟点击后聚焦（落点由后续 MoveToEnd 调整）
                    RefreshTypeahead();
                    break;
                case ActionType.Click when action.Target?.StartsWith("twitter.topic_candidate", StringComparison.Ordinal) == true:
                    ClickCandidate(observation, action.Target!);
                    break;
                case ActionType.Click when action.Committing:
                    TypeaheadOpen = false;
                    Candidates.Clear();
                    Toast = "Your post was sent. View";
                    break;
            }
            return Task.CompletedTask;
        }

        private void InsertAtCaret(string text)
        {
            var caret = Math.Clamp(CaretIndex, 0, Body.Length);
            Body = Body.Insert(caret, text);
            CaretIndex = caret + text.Length;
            RefreshTypeahead();
        }

        private void RefreshTypeahead()
        {
            var caret = Math.Clamp(CaretIndex, 0, Body.Length);
            var start = caret;
            while (start > 0 && !char.IsWhiteSpace(Body[start - 1])) start--;
            var token = Body[start..caret];
            if (!token.StartsWith('#') || token.Length == 0)
            {
                TypeaheadOpen = false;
                Candidates.Clear();
                return;
            }
            var query = token[1..];
            if (NoPopupTags.Contains(query))
            {
                TypeaheadOpen = false;
                Candidates.Clear();
                return;
            }
            var matches = Catalog
                .Where(kv => kv.Key.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                .SelectMany(kv => kv.Value)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            TypeaheadOpen = matches.Count > 0;
            Candidates = matches;
        }

        private void ClickCandidate(Observation observation, string target)
        {
            var index = int.Parse(target.Split('#')[1]);
            var element = observation.Elements.ElementAtOrDefault(index);
            if (element?.Key != "twitter.topic_candidate") throw new InvalidOperationException("candidate index mismatch");
            CandidateClicks.Add(element.Text ?? "");
            var tag = (element.Text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            var caret = Math.Clamp(CaretIndex, 0, Body.Length);
            var start = caret;
            while (start > 0 && !char.IsWhiteSpace(Body[start - 1])) start--;
            var replacement = tag + " ";
            Body = Body[..start] + replacement + Body[caret..];
            CaretIndex = start + replacement.Length;
            TypeaheadOpen = false;
            Candidates.Clear();
        }
    }
}
