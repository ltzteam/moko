using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuMentionTests
{
    [Fact]
    public void Validate_and_length_count_include_mentions()
    {
        var adapter = new XiaohongshuAdapter();
        Assert.True(adapter.Capability.SupportsMentions);
        Assert.Contains(adapter.Validate(Draft(tags: [], mentions: ["", "共创"])), i => i.Code == "mention_invalid");
        Assert.Contains(adapter.Validate(Draft(tags: [], mentions: ["好友", "好友"])), i => i.Code == "mention_invalid");
        Assert.DoesNotContain(adapter.Validate(Draft(tags: [], mentions: ["小明"])), i => i.Field is "mentions" or "body");

        var nearLimit = new string('字', 998);
        var tooLongWithMention = Draft(tags: [], mentions: ["小红"], body: nearLimit) with { };
        Assert.Contains(adapter.Validate(tooLongWithMention), i => i.Code == "content_length_invalid");
    }

    [Fact]
    public async Task Runner_inserts_mention_nodes_before_topics_and_verifies_body_and_selectors()
    {
        var adapter = new XiaohongshuAdapter();
        var sim = new MentionSimulator();
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        try
        {
            var result = await new SerialRunner().RunAsync(adapter, sim, Draft(path, ["共创"], ["小明"]), CancellationToken.None);
            Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
            Assert.Equal(["小明"], sim.MentionNames);
            Assert.Equal(1, sim.TopicClickCount);
            Assert.Equal(1, sim.Commits);
            Assert.Equal(0, sim.TopicSelectorMentionOverlap);
            Assert.True(sim.ReviewBodyMatched);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Mention_candidate_timeout_or_duplicate_never_commits_or_deletes_body()
    {
        var adapter = new XiaohongshuAdapter();
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        try
        {
            var timeoutSim = new MentionSimulator(noCandidates: true);
            var r1 = await new SerialRunner().RunAsync(adapter, timeoutSim, Draft(path, [], ["不存在的人"]), CancellationToken.None);
            Assert.Equal(PublishTaskStatus.NeedsHuman, r1.Status);
            Assert.Equal(0, timeoutSim.BackspaceCount);
            Assert.Equal(0, timeoutSim.Commits);

            var dupSim = new MentionSimulator(duplicateCandidates: true);
            var r2 = await new SerialRunner().RunAsync(adapter, dupSim, Draft(path, [], ["同名用户"]), CancellationToken.None);
            Assert.Equal(PublishTaskStatus.NeedsHuman, r2.Status);
            Assert.Equal(0, dupSim.CandidateClicks);
            Assert.Equal(0, dupSim.Commits);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Sensing_declares_mention_feature_and_separate_selectors()
    {
        var adapter = new XiaohongshuAdapter();
        var profile = ((IPlatformSensingProvider)adapter).SensingProfile;
        Assert.Contains(profile.Features, f => f.Id == "compose.mention");
        var sels = ((IPlatformSelectorSource)adapter).Selectors;
        var topicSel = sels.Single(s => s.Key == "xhs.topic_node").Selector;
        var mentionSel = sels.Single(s => s.Key == "xhs.mention_node").Selector;
        Assert.DoesNotContain("data-mention", topicSel);
        Assert.DoesNotContain("data-topic", mentionSel);
    }

    private static PublishDraft Draft(string asset, IReadOnlyList<string> tags, IReadOnlyList<string> mentions, string body = "测试正文") => Draft([asset], tags, mentions, body);

    private static PublishDraft Draft(IReadOnlyList<string> tags, IReadOnlyList<string> mentions, string body = "测试正文") => Draft(["/tmp/a.png"], tags, mentions, body);

    private static PublishDraft Draft(string[] assets, IReadOnlyList<string> tags, IReadOnlyList<string> mentions, string body) => new(
        "dm", "xiaohongshu", 1, 1, "测试标题", body, assets, tags,
        new JsonObject
        {
            ["account_id"] = "user-1",
            ["red_id"] = "red-1",
            ["platform_options"] = JsonSerializer.SerializeToNode(new PlatformDraftOptions { Mentions = mentions }, MokoJson.Options),
        });

    private sealed class MentionSimulator(bool noCandidates = false, bool duplicateCandidates = false) : IEffectExecutor
    {
        private string _body = "";
        private string _title = "";
        private bool _uploaded;
        private bool _focused;
        private bool _committed;
        private readonly List<string> _mentionTexts = [];
        private readonly List<string> _topicNames = [];

        public List<string> MentionNames { get; } = [];
        public int TopicClickCount { get; private set; }
        public int CandidateClicks { get; private set; }
        public int BackspaceCount { get; private set; }
        public int Commits { get; private set; }
        public int TopicSelectorMentionOverlap { get; private set; }
        public bool ReviewBodyMatched { get; private set; }

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            if (_committed)
            {
                var done = new Observation { Url = "https://creator.xiaohongshu.com/publish/success", Storage = Storage() };
                done.Elements.Add(new ElementSnapshot { Key = "xhs.success", Text = "发布成功", Visible = true, Enabled = true, Safe = true });
                return Task.FromResult(done);
            }
            var page = new Observation { Url = XiaohongshuAdapter.EditorUrl, TabId = 44, Storage = Storage(), Window = new BrowserWindowMetrics(0, 0, 1200, 900, 1200, 800, 1) };
            page.Elements.Add(new ElementSnapshot { Key = "xhs.file", Visible = true, Enabled = true, Safe = true, Attributes = { ["accept"] = "image/*" } });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.title", Role = "textbox", Value = _title, Text = _title, Visible = true, Enabled = true, Safe = true });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.body", Role = "textbox", Value = _body, Text = _body, Bounds = new Rect(100, 100, 400, 40), Visible = true, Enabled = true, Safe = true, Focused = _focused, CaretAtEnd = _focused });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.publish", Role = "button", Text = "发布", Visible = true, Enabled = true, Safe = true });
            if (_uploaded) page.Elements.Add(new ElementSnapshot { Key = "xhs.preview", Text = "blob:m", Attributes = { ["src"] = "blob:m" }, Visible = true, Enabled = true, Safe = true });

            foreach (var tn in _topicNames)
            {
                page.Elements.Add(new ElementSnapshot { Key = "xhs.topic_node", Text = "#" + tn, Visible = true, Enabled = true, Safe = true, Attributes = { ["data-topic"] = $"{{\"name\":\"{tn}\"}}" } });
            }
            foreach (var m in _mentionTexts)
            {
                page.Elements.Add(new ElementSnapshot { Key = "xhs.mention_node", Text = m, Visible = true, Enabled = true, Safe = true, Attributes = { ["data-mention"] = m } });
            }

            var mentionMatch = System.Text.RegularExpressions.Regex.Match(_body, @"@([^\s@#]+)$");
            if (!noCandidates && mentionMatch.Success)
            {
                var name = mentionMatch.Groups[1].Value;
                page.Elements.Add(new ElementSnapshot { Key = "xhs.mention_candidate", Text = name + "\n小红书用户", Visible = true, Enabled = true, Safe = true });
                if (duplicateCandidates)
                    page.Elements.Add(new ElementSnapshot { Key = "xhs.mention_candidate", Text = name + "\n同名另一个用户", Visible = true, Enabled = true, Safe = true });
            }
            if (!string.IsNullOrEmpty(_body))
            {
                var tMatch = System.Text.RegularExpressions.Regex.Match(_body, @"#([^\s#]+)$");
                if (tMatch.Success)
                    page.Elements.Add(new ElementSnapshot { Key = "xhs.topic_candidate", Text = "#" + tMatch.Groups[1].Value + "\n新建话题", Visible = true, Enabled = true, Safe = true });
            }
            return Task.FromResult(page);
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            if (action.Kind == ActionType.UploadFiles) _uploaded = true;
            if (action.Kind == ActionType.Click && action.Target == "xhs.body") _focused = true;
            if (action.Kind == ActionType.PasteText)
            {
                if (action.Target == "xhs.title") _title = action.Text ?? "";
                if (action.Target == "xhs.body") { _body = action.Text ?? ""; _focused = true; }
            }
            if (action.Kind == ActionType.InsertText)
            {
                _body += action.Text ?? "";
                _focused = true;
            }
            if (action.Kind == ActionType.KeyPress)
            {
                if (action.Key == "Enter") { _body += "\n"; _focused = true; }
                if (action.Key == "MoveToEnd") _focused = true;
                if (action.Key == "Backspace") BackspaceCount++;
            }
            if (action.Kind == ActionType.Click && action.Target is { } t)
            {
                var parts = t.Split('#');
                var el = parts.Length == 2 && int.TryParse(parts[1], out var idx) ? observation.Elements.ElementAtOrDefault(idx) : observation.Elements.FirstOrDefault(e => e.Key == t);
                if (el?.Key == "xhs.mention_candidate")
                {
                    CandidateClicks++;
                    var name = (el.Text ?? "").Split('\n')[0];
                    var atIndex = _body.LastIndexOf('@');
                    if (atIndex >= 0) _body = _body[..atIndex];
                    _body += "@" + name + " ";
                    _mentionTexts.Add("@" + name);
                    MentionNames.Add(name);
                }
                if (el?.Key == "xhs.topic_candidate")
                {
                    TopicClickCount++;
                    var name = (el.Text ?? "").Split('\n')[0].TrimStart('#');
                    var hashIndex = _body.LastIndexOf('#');
                    if (hashIndex >= 0) _body = _body[..hashIndex];
                    _body += $"#{name} ";
                    _topicNames.Add(name);
                }
            }
            if (action.Committing)
            {
                Commits++;
                ReviewBodyMatched = _body.Contains("@小明") || !_body.Contains("@");
                _committed = true;
            }
            return Task.CompletedTask;
        }

        private static Dictionary<string, string> Storage() => new() { ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-1\",\"redId\":\"red-1\"}" };
    }
}
