using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuAdapterTests
{
    [Fact]
    public async Task Completes_upload_readback_review_and_explicit_success_flow()
    {
        var adapter = new XiaohongshuAdapter();
        var observations = new Queue<Observation>([Editor(), Editor(), Editor(), Editor()]);
        var uploaded = Editor();
        AddNode(uploaded, "xhs.preview", "image 1");
        observations.Enqueue(uploaded.DeepCopy());
        observations.Enqueue(uploaded.DeepCopy());
        observations.Enqueue(uploaded.DeepCopy());
        observations.Enqueue(uploaded.DeepCopy());
        var titled = uploaded.DeepCopy();
        SetValue(titled, "xhs.title", "测试标题");
        observations.Enqueue(titled);
        observations.Enqueue(uploaded.DeepCopy());
        var body = uploaded.DeepCopy();
        SetValue(body, "xhs.body", "测试正文");
        observations.Enqueue(body.DeepCopy());
        var review = body.DeepCopy();
        SetValue(review, "xhs.title", "测试标题");
        observations.Enqueue(review);
        var success = Editor();
        success = success with { Url = "https://creator.xiaohongshu.com/publish/success" };
        observations.Enqueue(success);

        var executor = new QueueExecutor(observations);
        var image = Path.Combine(Path.GetTempPath(), $"moko-xhs-{Guid.NewGuid()}.png");
        await File.WriteAllBytesAsync(image, [1, 2, 3]);
        try
        {
            var draft = Draft() with { AssetIds = [image] };
            var result = await new SerialRunner().RunAsync(adapter, executor, draft, CancellationToken.None);
            Assert.Equal(PublishTaskStatus.Succeeded, result.Status);
            Assert.Contains(executor.Actions, action => action.Kind == ActionType.UploadFiles);
            Assert.Contains(executor.Actions, action => action.Kind == ActionType.PasteText && action.Target == "xhs.title");
            Assert.True(executor.Actions.Last().Committing);
        }
        finally { File.Delete(image); }
    }

    [Fact]
    public void Validates_real_limits()
    {
        var invalid = Draft() with { Title = new string('标', 21), AssetIds = [], Tags = ["共创", "共创"] };
        var issues = new XiaohongshuAdapter().Validate(invalid);
        Assert.Contains(issues, issue => issue.Code == "title_too_long");
        Assert.Contains(issues, issue => issue.Code == "image_count_invalid");
        Assert.Contains(issues, issue => issue.Code == "topic_invalid");
    }

    [Fact]
    public void Allows_up_to_eighteen_images()
    {
        var adapter = new XiaohongshuAdapter();
        var eighteen = Draft() with { AssetIds = Enumerable.Range(0, 18).Select(index => $"/tmp/{index}.png").ToArray() };
        Assert.DoesNotContain(adapter.Validate(eighteen), issue => issue.Code == "image_count_invalid");
        var nineteen = Draft() with { AssetIds = Enumerable.Range(0, 19).Select(index => $"/tmp/{index}.png").ToArray() };
        Assert.Contains(adapter.Validate(nineteen), issue => issue.Code == "image_count_invalid");
    }

    [Fact]
    public void Existing_draft_and_upload_mismatch_require_human()
    {
        var adapter = new XiaohongshuAdapter();
        var existing = Editor();
        SetValue(existing, "xhs.title", "用户已有草稿");
        var state = adapter.InitialState(Draft()) with { Step = "preflight" };
        Assert.Equal(DecisionType.NeedsHuman, adapter.Next(state, existing).Type);
        state = state with { Step = "upload" };
        state.Data["upload_index"] = 1;
        Assert.Equal(DecisionType.NeedsHuman, adapter.Next(state, Editor()).Type);
    }

    [Fact]
    public void Topic_candidate_is_hovered_then_clicked()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft()) with { Step = "topic_candidates" };
        state.Data["tags"] = new JsonArray("共创");
        var candidate = Editor();
        AddNode(candidate, "xhs.topic_candidate", "#共创");
        var hover = adapter.Next(state, candidate);
        Assert.Equal(ActionType.Hover, hover.Action!.Kind);
        var click = adapter.Next(hover.State, candidate);
        Assert.Equal(ActionType.Click, click.Action!.Kind);
    }

    [Fact]
    public void Topic_candidate_matches_first_line_when_second_line_shows_views()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft()) with { Step = "topic_candidates" };
        state.Data["tags"] = new JsonArray("共创");
        var candidate = Editor();
        AddNode(candidate, "xhs.topic_candidate", "#共创\n2.2亿浏览");
        AddNode(candidate, "xhs.topic_candidate", "#共创计划\n180.1亿浏览");
        var decision = adapter.Next(state, candidate);
        Assert.Equal(ActionType.Hover, decision.Action!.Kind);
    }

    [Fact]
    public void Topic_candidate_matches_first_line_when_new_topic_is_offered()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft()) with { Step = "topic_candidates" };
        state.Data["tags"] = new JsonArray("新话题");
        var candidate = Editor();
        AddNode(candidate, "xhs.topic_candidate", "#新话题\n新建话题");
        var decision = adapter.Next(state, candidate);
        Assert.Equal(ActionType.Hover, decision.Action!.Kind);
    }

    [Fact]
    public void Missing_topic_candidate_falls_back_to_verified_plain_text()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft()) with { Step = "topic_candidates" };
        state.Data["tags"] = new JsonArray("共创");
        state.Data["attempts"] = 20;
        var decision = adapter.Next(state, Editor());
        Assert.Equal(ActionType.InsertText, decision.Action!.Kind);
        var written = Editor();
        SetValue(written, "xhs.body", "测试正文\n\n#共创 ");
        Assert.Equal("review", adapter.Next(decision.State, written).State.Step);
    }

    [Fact]
    public void Upload_page_does_not_require_text_fields_before_first_image()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft()) with { Step = "await_editor" };
        var uploadOnly = Editor() with { Elements = Editor().Elements.Where(element => element.Key is not ("xhs.title" or "xhs.body")).ToArray() };
        var ready = adapter.Next(state, uploadOnly);
        Assert.Equal("preflight", ready.State.Step);
        Assert.Equal(ActionType.UploadFiles, adapter.Next(ready.State, uploadOnly).Action!.Kind);
    }

    [Fact]
    public void Hidden_file_input_uses_innermost_visible_upload_surface()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft()) with { Step = "upload" };
        var page = Editor() with { Elements = Editor().Elements.Select(element => element.Key == "xhs.file" ? element with { Visible = false } : element).ToList() };
        foreach (var item in new[] { ("上传图片 外层", 1072d, 720d), ("上传图片 中层", 1040d, 704d), ("上传图片，或写文字生成图片", 974d, 422d) })
        {
            AddNode(page, "xhs.upload_surface", item.Item1);
            page.Elements[^1].Bounds = new Rect(100, 100, item.Item2, item.Item3);
        }
        var decision = adapter.Next(state, page);
        var index = int.Parse(decision.Action!.Target!.Split('#')[1]);
        Assert.Equal(974, page.Elements[index].Bounds.Width);
    }

    [Fact]
    public void Binds_tab_only_after_editor_is_ready()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft());
        var early = Editor() with { Url = "https://creator.xiaohongshu.com/", TabId = 99 };
        var decision = adapter.Next(state, early);
        Assert.Null(decision.State.Data["tab_id"]);
        state = state with { Step = "await_editor" };
        var ready = adapter.Next(state, Editor());
        Assert.Equal(7UL, ready.State.Data["tab_id"]!.GetValue<ulong>());
    }

    [Fact]
    public void Unchanged_editor_after_submit_is_unconfirmed()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft()) with { Step = "confirm" };
        state.Data["attempts"] = 90;
        Assert.Equal(DecisionType.NeedsHuman, adapter.Next(state, Editor()).Type);
    }

    [Fact]
    public void Configured_local_editor_url_is_accepted()
    {
        var adapter = new XiaohongshuAdapter();
        var config = new JsonObject { ["editor_url"] = "http://localhost:8765/fixtures/xiaohongshu-creator/?scenario=normal" };
        var state = adapter.InitialState(Draft() with { Config = config });
        var local = Editor() with { Url = "http://localhost:8765/fixtures/xiaohongshu-creator/?scenario=normal" };
        var ready = adapter.Next(state with { Step = "await_editor" }, local);
        Assert.Equal("preflight", ready.State.Step);
    }

    [Fact]
    public void Login_page_requires_human_before_any_action()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft());
        var login = Editor() with { Url = "https://creator.xiaohongshu.com/login" };
        Assert.Equal(DecisionType.NeedsHuman, adapter.Next(state, login).Type);
    }

    private static Observation Editor() => JsonSerializer.Deserialize<Observation>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-editor.json")), MokoJson.Options)!;

    private static PublishDraft Draft() => new("draft-1", "xiaohongshu", 1, 1, "测试标题", "测试正文", ["/tmp/one.png"], [], []);

    private static void SetValue(Observation observation, string key, string value)
    {
        foreach (var element in observation.Elements.Where(element => element.Key == key)) element.Value = value;
    }

    private static void AddNode(Observation observation, string key, string text)
    {
        observation.Elements.Add(new ElementSnapshot
        {
            Key = key,
            Role = "button",
            Text = text,
            Value = "",
            Bounds = new Rect(100, 100, 100, 40),
            Visible = true,
            Enabled = true,
        });
    }

    private sealed class QueueExecutor(Queue<Observation> observations) : IEffectExecutor
    {
        public List<BrowserAction> Actions { get; } = [];
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => Task.FromResult(observations.Dequeue());
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            return Task.CompletedTask;
        }
    }
}
