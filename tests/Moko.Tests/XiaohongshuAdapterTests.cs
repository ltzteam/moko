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
        var initial = adapter.InitialState(Draft()) with { Step = "await_editor" };
        var ready = adapter.Next(initial, existing);
        Assert.Equal(DecisionType.NeedsHuman, adapter.Next(ready.State, existing).Type);
        var state = ready.State with { Step = "upload" };
        state.Data["upload_index"] = 1;
        Assert.Equal(DecisionType.NeedsHuman, adapter.Next(state, Editor()).Type);
    }

    [Fact]
    public void Matching_editor_resumes_with_partially_uploaded_images()
    {
        var adapter = new XiaohongshuAdapter();
        var page = Editor();
        SetValue(page, "xhs.title", "测试标题");
        SetValue(page, "xhs.body", "测试正文");
        AddNode(page, "xhs.preview", "image 1");
        var initial = adapter.InitialState(Draft() with { AssetIds = ["/tmp/one.png", "/tmp/two.png"] }) with { Step = "await_editor" };
        var ready = adapter.Next(initial, page);

        var resumed = adapter.Next(ready.State, page);

        Assert.Equal(ActionType.UploadFiles, resumed.Action!.Kind);
        Assert.Equal(["/tmp/two.png"], resumed.Action.Paths);
    }

    [Fact]
    public void Production_resume_rejects_uploaded_images_without_previous_task_evidence()
    {
        var adapter = new XiaohongshuAdapter();
        var config = new JsonObject { ["resume_required"] = true };
        var page = Editor();
        SetValue(page, "xhs.title", "测试标题");
        SetValue(page, "xhs.body", "测试正文");
        AddNode(page, "xhs.preview", "image 1");
        var initial = adapter.InitialState(Draft() with { Config = config }) with { Step = "await_editor" };
        var ready = adapter.Next(initial, page);

        var resumed = adapter.Next(ready.State, page);

        Assert.Equal(DecisionType.NeedsHuman, resumed.Type);
        Assert.Contains("续跑依据", resumed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Retry_resumes_the_pending_topic_candidate_from_the_same_task_tab()
    {
        var adapter = new XiaohongshuAdapter();
        var config = new JsonObject
        {
            ["resume_required"] = true,
            ["resume_step"] = "topic_hover",
            ["resume_state"] = new JsonObject
            {
                ["upload_index"] = 1,
                ["tab_id"] = 7UL,
                ["tag_index"] = 0,
                ["topic_count"] = 0,
                ["topic_input_base"] = "测试正文\n\n",
            },
        };
        var page = Editor();
        SetValue(page, "xhs.title", "测试标题");
        SetValue(page, "xhs.body", "测试正文\n\n#共创");
        AddNode(page, "xhs.preview", "image 1");
        var editor = page.Elements.Single(element => element.Key == "xhs.body");
        editor.Focused = true;
        editor.CaretAtEnd = true;
        var initial = adapter.InitialState(Draft() with { Tags = ["共创"], Config = config }) with { Step = "await_editor" };
        var ready = adapter.Next(initial, page);

        var resumed = adapter.Next(ready.State, page);

        Assert.Equal("topic_candidates", resumed.State.Step);
        Assert.Equal(ActionType.Wait, resumed.Action!.Kind);
        Assert.Equal("测试正文\n\n", resumed.State.Data["topic_input_base"]!.GetValue<string>());
    }

    [Fact]
    public void Retry_resumes_after_completed_topics_without_repeating_them()
    {
        var adapter = new XiaohongshuAdapter();
        var config = new JsonObject
        {
            ["resume_required"] = true,
            ["resume_step"] = "topic_start",
            ["resume_state"] = new JsonObject
            {
                ["upload_index"] = 1,
                ["tab_id"] = 7UL,
                ["tag_index"] = 1,
                ["topic_count"] = 1,
                ["filled_body"] = "测试正文\n\n#共创 ",
                ["enter_count"] = 0,
            },
        };
        var page = Editor();
        SetValue(page, "xhs.title", "测试标题");
        SetValue(page, "xhs.body", "测试正文\n\n#共创 ");
        AddNode(page, "xhs.preview", "image 1");
        AddNode(page, "xhs.topic_node", "#共创");
        page.Elements[^1].Bounds = new Rect(100, 200, 60, 20);
        page.Elements[^1].Attributes["data-topic"] = "{\"name\":\"共创\"}";
        var editor = page.Elements.Single(element => element.Key == "xhs.body");
        editor.Focused = true;
        editor.CaretAtEnd = true;
        var initial = adapter.InitialState(Draft() with { Tags = ["共创", "生活"], Config = config }) with { Step = "await_editor" };
        var ready = adapter.Next(initial, page);

        var resumed = adapter.Next(ready.State, page);

        Assert.Equal("topic_start", resumed.State.Step);
        Assert.Equal(1UL, resumed.State.Data["tag_index"]!.GetValue<ulong>());
        Assert.Equal("生活", resumed.State.Data["tags"]![1]!.GetValue<string>());
    }

    [Fact]
    public void Retry_resumes_topic_verification_without_replaying_candidate_click()
    {
        var adapter = new XiaohongshuAdapter();
        var config = new JsonObject
        {
            ["resume_required"] = true,
            ["resume_step"] = "topic_verify",
            ["resume_state"] = new JsonObject
            {
                ["upload_index"] = 1,
                ["tab_id"] = 7UL,
                ["tag_index"] = 1,
                ["topic_count"] = 1,
                ["topic_input_base"] = "测试正文 #MacApp ",
                ["filled_body"] = "测试正文 #MacApp[话题]# ",
            },
        };
        var page = Editor();
        SetValue(page, "xhs.title", "测试标题");
        SetValue(page, "xhs.body", "测试正文 #MacApp[话题]# #独立开发[话题]# ");
        AddNode(page, "xhs.preview", "image 1");
        AddNode(page, "xhs.topic_node", "#MacApp[话题]#");
        page.Elements[^1].Attributes["data-topic"] = "{\"name\":\"MacApp\"}";
        AddNode(page, "xhs.topic_node", "#独立开发[话题]#");
        page.Elements[^1].Attributes["data-topic"] = "{\"name\":\"独立开发\"}";

        var initial = adapter.InitialState(Draft() with { Tags = ["MacApp", "独立开发"], Config = config }) with { Step = "await_editor" };
        var ready = adapter.Next(initial, page);
        var resumed = adapter.Next(ready.State, page);

        Assert.Equal("topic_verify", resumed.State.Step);
        Assert.Equal(ActionType.Wait, resumed.Action!.Kind);
        Assert.Equal("review", adapter.Next(resumed.State, page).State.Step);
    }

    [Fact]
    public void Fully_uploaded_matching_editor_skips_upload_and_continues_publishing()
    {
        var adapter = new XiaohongshuAdapter();
        var page = Editor();
        SetValue(page, "xhs.title", "测试标题");
        SetValue(page, "xhs.body", "测试正文");
        AddNode(page, "xhs.preview", "image 1");
        page.Elements[^1].Visible = false;
        var initial = adapter.InitialState(Draft()) with { Step = "await_editor" };
        var ready = adapter.Next(initial, page);

        var resumed = adapter.Next(ready.State, page);

        Assert.Equal("guide", resumed.State.Step);
        Assert.Equal(ActionType.Wait, resumed.Action!.Kind);
    }

    [Fact]
    public void Review_reads_offscreen_fields_and_scrolls_to_publish_instead_of_failing()
    {
        var adapter = new XiaohongshuAdapter();
        var page = Editor();
        SetValue(page, "xhs.title", "测试标题");
        SetValue(page, "xhs.body", "测试正文");
        AddNode(page, "xhs.preview", "image 1");
        var state = ReachReview(adapter, page);
        page.Elements.Single(element => element.Key == "xhs.title").Visible = false;
        page.Elements.Single(element => element.Key == "xhs.body").Visible = false;
        page.Elements.Single(element => element.Key == "xhs.publish").Visible = false;

        var scroll = adapter.Next(state, page);
        Assert.Equal(ActionType.Scroll, scroll.Action!.Kind);
        page.Elements.Single(element => element.Key == "xhs.publish").Visible = true;
        var submit = adapter.Next(scroll.State, page);
        Assert.Equal(ActionType.Click, submit.Action!.Kind);
        Assert.True(submit.Action.Committing);
    }

    [Fact]
    public void Review_scrolls_to_an_offscreen_closed_shadow_publish_host()
    {
        var adapter = new XiaohongshuAdapter();
        var page = Editor();
        SetValue(page, "xhs.title", "测试标题");
        SetValue(page, "xhs.body", "测试正文");
        AddNode(page, "xhs.preview", "image 1");
        var state = ReachReview(adapter, page);
        page.Elements.Remove(page.Elements.Single(element => element.Key == "xhs.publish"));
        AddNode(page, "xhs.publish_host", "");
        var host = page.Elements[^1];
        host.Role = null;
        host.Visible = false;
        host.Attributes["submit-text"] = "发布";
        host.Attributes["is-publish"] = "true";
        host.Attributes["submit-disabled"] = "false";
        host.Attributes["submit-loading"] = "false";

        var scroll = adapter.Next(state, page);
        Assert.Equal(ActionType.Scroll, scroll.Action!.Kind);
        host.Visible = true;
        var submit = adapter.Next(scroll.State, page);
        Assert.Equal(ActionType.Click, submit.Action!.Kind);
        Assert.Equal("xhs.publish_host", submit.Action.Target);
    }

    [Fact]
    public void Review_uses_host_for_a_closed_shadow_publish_button()
    {
        var adapter = new XiaohongshuAdapter();
        var page = Editor();
        SetValue(page, "xhs.title", "测试标题");
        SetValue(page, "xhs.body", "测试正文");
        AddNode(page, "xhs.preview", "image 1");
        var state = ReachReview(adapter, page);
        page.Elements.Remove(page.Elements.Single(element => element.Key == "xhs.publish"));
        AddNode(page, "xhs.publish_host", "");
        var host = page.Elements[^1];
        host.Role = null;
        host.Attributes["submit-text"] = "发布";
        host.Attributes["is-publish"] = "true";
        host.Attributes["submit-disabled"] = "false";
        host.Attributes["submit-loading"] = "false";

        var decision = adapter.Next(state, page);

        Assert.Equal(ActionType.Click, decision.Action!.Kind);
        Assert.Equal("xhs.publish_host", decision.Action.Target);
        Assert.True(decision.Action.Committing);
    }

    [Fact]
    public void Review_rejects_save_action_or_unidentified_publish_container()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft()) with { Step = "review" };
        var page = Editor();
        SetValue(page, "xhs.title", "测试标题");
        SetValue(page, "xhs.body", "测试正文");
        AddNode(page, "xhs.preview", "image 1");
        var publish = page.Elements.Single(element => element.Key == "xhs.publish");
        publish.Text = "暂存离开";
        publish.Role = null;

        var decision = adapter.Next(state, page);

        Assert.Equal(DecisionType.NeedsHuman, decision.Type);
        Assert.Contains("发布按钮", decision.Message, StringComparison.Ordinal);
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
        var expectedTarget = $"xhs.topic_candidate#{candidate.Elements.Count - 2}";
        Assert.Equal(expectedTarget, decision.Action!.Target);
        Assert.Equal(ActionType.Hover, decision.Action.Kind);
        var click = adapter.Next(decision.State, candidate);
        Assert.Equal(ActionType.Click, click.Action!.Kind);
        Assert.Equal(expectedTarget, click.Action.Target);
    }

    [Fact]
    public void Offscreen_topic_candidate_is_scrolled_into_view_before_hover()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft() with { Tags = ["共创"] }) with { Step = "topic_candidates" };
        var page = Editor();
        AddNode(page, "xhs.topic_candidate", "#共创");
        var candidate = page.Elements[^1];
        candidate.Bounds = new Rect(100, 900, 300, 40);
        candidate.Visible = false;

        var scroll = adapter.Next(state, page);

        Assert.Equal(ActionType.Scroll, scroll.Action!.Kind);
        Assert.Equal("xhs.body", scroll.Action.Target);
        Assert.True(scroll.Action.DeltaY < 0 || scroll.Action.DeltaY > 0);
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
    public void Topic_insertion_cannot_modify_the_original_body_prefix()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft() with { Tags = ["共创"] }) with { Step = "topic_verify" };
        state.Data["topic_count"] = 0;
        var page = Editor();
        SetValue(page, "xhs.body", "被篡改的正文\n\n#共创");
        AddNode(page, "xhs.topic_node", "#共创");
        page.Elements[^1].Bounds = new Rect(100, 200, 60, 20);
        page.Elements[^1].Attributes["data-topic"] = "{\"name\":\"共创\"}";

        var decision = adapter.Next(state, page);

        Assert.Equal(DecisionType.NeedsHuman, decision.Type);
        Assert.Contains("原正文", decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Topic_query_is_editor_scoped_and_first_topic_continues_to_the_next()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft() with { Tags = ["共创", "生活"] }) with { Step = "topic_verify" };
        var topicQuery = adapter.ObservationQuery(state).Selectors.Single(query => query.Key == "xhs.topic_node");
        Assert.Contains("contenteditable=\"true\"]", topicQuery.Selector, StringComparison.Ordinal);
        state.Data["topic_count"] = 0;
        var page = Editor();
        SetValue(page, "xhs.body", "测试正文 #共创 ");
        AddNode(page, "xhs.topic_node", "#共创[话题]#");
        page.Elements[^1].Bounds = new Rect(100, 200, 60, 20);
        page.Elements[^1].Attributes["data-topic"] = "{\"name\":\"共创\"}";

        var decision = adapter.Next(state, page);

        Assert.Equal("topic_start", decision.State.Step);
        var editor = page.Elements.Single(element => element.Key == "xhs.body");
        editor.Focused = true;
        editor.CaretAtEnd = true;
        var secondTopic = adapter.Next(decision.State, page);
        Assert.Equal(ActionType.Scroll, secondTopic.Action!.Kind);
        Assert.Equal("xhs.body", secondTopic.Action.Target);
        var secondInput = adapter.Next(secondTopic.State, page);
        Assert.Equal("topic_input", secondInput.State.Step);
        Assert.Equal(ActionType.Wait, secondInput.Action!.Kind);
    }

    [Fact]
    public void Topic_verification_counts_a_new_node_below_the_body_layout_box()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft() with { Tags = ["MacApp", "独立开发"] }) with { Step = "topic_verify" };
        state.Data["tag_index"] = 1;
        state.Data["topic_count"] = 1;
        var page = Editor();
        var body = page.Elements.Single(element => element.Key == "xhs.body");
        body.Bounds = new Rect(253, 239.5, 632, 486);
        SetValue(page, "xhs.body", "测试正文\n\n#MacApp[话题]# #独立开发[话题]# ");
        AddNode(page, "xhs.topic_node", "#MacApp[话题]#");
        page.Elements[^1].Bounds = new Rect(253, 710, 67.2578125, 21);
        page.Elements[^1].Attributes["data-topic"] = "{\"name\":\"MacApp\"}";
        AddNode(page, "xhs.topic_node", "#独立开发[话题]#");
        page.Elements[^1].Bounds = new Rect(253, 762, 70, 21);
        page.Elements[^1].Attributes["data-topic"] = "{\"name\":\"独立开发\"}";

        var decision = adapter.Next(state, page);

        Assert.Equal("review", decision.State.Step);
    }

    [Fact]
    public void Missing_candidate_safely_deletes_only_the_current_input_and_retries()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft() with { Tags = ["共创"] }) with { Step = "topic_candidates" };
        state.Data["attempts"] = 20;
        state.Data["topic_input_base"] = "测试正文\n\n";
        var typed = Editor();
        SetValue(typed, "xhs.body", "测试正文\n\n#共创");
        var editor = typed.Elements.Single(element => element.Key == "xhs.body");
        editor.Focused = true;
        editor.CaretAtEnd = true;

        var delete = adapter.Next(state, typed);
        Assert.Equal(ActionType.KeyPress, delete.Action!.Kind);
        Assert.Equal("Backspace", delete.Action.Key);
        Assert.Equal(3, delete.Action.Repeat);

        var deleted = Editor();
        SetValue(deleted, "xhs.body", "测试正文\n\n");
        editor = deleted.Elements.Single(element => element.Key == "xhs.body");
        editor.Focused = true;
        editor.CaretAtEnd = true;
        var retry = adapter.Next(delete.State, deleted);
        Assert.Equal(ActionType.InsertText, retry.Action!.Kind);
        Assert.Equal("#共创", retry.Action.Text);
        Assert.Equal(1UL, retry.State.Data["topic_retry_count"]!.GetValue<ulong>());
    }

    [Fact]
    public void Missing_topic_candidate_falls_back_to_verified_plain_text()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft() with { Tags = ["共创"] }) with { Step = "topic_candidates" };
        state.Data["attempts"] = 20;
        state.Data["topic_retry_count"] = 3;
        state.Data["topic_input_base"] = "测试正文\n\n";
        var typed = Editor();
        SetValue(typed, "xhs.body", "测试正文\n\n#共创");
        var editor = typed.Elements.Single(element => element.Key == "xhs.body");
        editor.Focused = true;
        editor.CaretAtEnd = true;
        var deleted = Editor();
        SetValue(deleted, "xhs.body", "测试正文\n\n");
        editor = deleted.Elements.Single(element => element.Key == "xhs.body");
        editor.Focused = true;
        editor.CaretAtEnd = true;

        var delete = adapter.Next(state, typed);
        var decision = adapter.Next(delete.State, deleted);
        Assert.Equal(ActionType.InsertText, decision.Action!.Kind);
        Assert.Equal("#共创 ", decision.Action.Text);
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
    public void Upload_error_stops_immediately_instead_of_waiting_for_timeout()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft()) with { Step = "upload_settle" };
        state.Data["pending_count"] = 1;
        var page = Editor();
        AddNode(page, "xhs.upload_error", "图片上传失败，请重试");

        var decision = adapter.Next(state, page);

        Assert.Equal(DecisionType.NeedsHuman, decision.Type);
        Assert.Contains("上传失败", decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Upload_waits_for_loading_to_finish_even_when_preview_exists()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft()) with { Step = "upload_settle" };
        state.Data["pending_count"] = 1;
        var page = Editor();
        AddNode(page, "xhs.preview", "image 1");
        AddNode(page, "xhs.upload_loading", "上传中");

        var decision = adapter.Next(state, page);

        Assert.Equal("upload_settle", decision.State.Step);
        Assert.Equal(ActionType.Wait, decision.Action!.Kind);
    }

    [Fact]
    public void Append_upload_uses_the_preview_grid_control_not_the_initial_surface()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft() with { AssetIds = ["/tmp/one.png", "/tmp/two.png"] }) with { Step = "upload" };
        state.Data["upload_index"] = 1;
        var page = Editor() with
        {
            Elements = Editor().Elements.Select(element => element.Key == "xhs.file" ? element with { Visible = false } : element).ToList(),
        };
        AddNode(page, "xhs.preview", "image 1");
        AddNode(page, "xhs.append_upload", "＋ 上传图片");
        var expectedTarget = $"xhs.append_upload#{page.Elements.Count - 1}";

        var decision = adapter.Next(state, page);

        Assert.Equal(ActionType.UploadFiles, decision.Action!.Kind);
        Assert.Equal(expectedTarget, decision.Action.Target);
        Assert.Equal(["/tmp/two.png"], decision.Action.Paths);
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
    public void Success_evidence_from_an_untrusted_origin_is_rejected()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft()) with { Step = "confirm" };
        var page = Editor() with { Url = "https://creator.xiaohongshu.com.evil.example/publish/success" };
        AddNode(page, "xhs.success", "发布成功");

        var decision = adapter.Next(state, page);

        Assert.Equal(DecisionType.NeedsHuman, decision.Type);
        Assert.Contains("来源", decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Success_requires_the_same_readable_account()
    {
        var adapter = new XiaohongshuAdapter();
        var config = new JsonObject { ["account_id"] = "user-1", ["red_id"] = "red-1" };
        var state = adapter.InitialState(Draft() with { Config = config }) with { Step = "confirm" };
        var page = Editor() with { Url = "https://creator.xiaohongshu.com/publish/success" };
        page.Storage.Clear();

        var decision = adapter.Next(state, page);

        Assert.Equal(DecisionType.NeedsHuman, decision.Type);
        Assert.Contains("账号", decision.Message, StringComparison.Ordinal);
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
    public void Multiple_images_are_uploaded_in_order_with_readback_after_each()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft() with { AssetIds = ["/tmp/one.png", "/tmp/two.png"] }) with { Step = "upload" };

        var first = adapter.Next(state, Editor());
        Assert.Equal(["/tmp/one.png"], first.Action!.Paths);
        var onePreview = Editor();
        AddNode(onePreview, "xhs.preview", "image 1");
        var firstSettled = adapter.Next(first.State, onePreview);
        Assert.Equal("upload", firstSettled.State.Step);

        var second = adapter.Next(firstSettled.State, onePreview);
        Assert.Equal(["/tmp/two.png"], second.Action!.Paths);
        var twoPreviews = onePreview.DeepCopy();
        AddNode(twoPreviews, "xhs.preview", "image 2");
        var secondSettled = adapter.Next(second.State, twoPreviews);
        Assert.Equal(2, secondSettled.State.Data["upload_index"]!.GetValue<int>());
        Assert.Equal("guide", adapter.Next(secondSettled.State, twoPreviews).State.Step);
    }

    [Fact]
    public void Verified_body_with_blank_lines_advances_to_mouse_scroll()
    {
        var adapter = new XiaohongshuAdapter();
        const string body = "第一段\n\n第二段";
        var state = adapter.InitialState(Draft() with { Body = body, Tags = ["共创"] }) with { Step = "body_verify" };
        var page = Editor();
        SetValue(page, "xhs.body", body);

        var verified = adapter.Next(state, page);
        Assert.Equal("topic_start", verified.State.Step);
        var scroll = adapter.Next(verified.State, page);
        Assert.Equal(ActionType.Scroll, scroll.Action!.Kind);
        Assert.Equal("xhs.body", scroll.Action.Target);
    }

    [Fact]
    public void First_topic_starts_on_a_new_line_before_same_line_topic_separators()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft() with { Tags = ["共创"] }) with { Step = "topic_start" };
        state.Data["caret_scroll_count"] = 1;
        var page = Editor() with
        {
            Window = new BrowserWindowMetrics(0, 0, 800, 887, 800, 787, 2),
        };
        var editor = page.Elements.Single(element => element.Key == "xhs.body");
        editor.Bounds = new Rect(390.5, 320, 632, 442);
        editor.Value = "测试正文";
        editor.Focused = true;
        editor.CaretAtEnd = true;

        var decision = adapter.Next(state, page);

        Assert.Equal(ActionType.KeyPress, decision.Action!.Kind);
        Assert.Equal("Enter", decision.Action.Key);
        var newlineAdded = page.DeepCopy();
        newlineAdded.Elements.Single(element => element.Key == "xhs.body").Value = "测试正文\n";
        var secondNewline = adapter.Next(decision.State, newlineAdded);
        Assert.Equal(ActionType.KeyPress, secondNewline.Action!.Kind);
        Assert.Equal("Enter", secondNewline.Action.Key);
        var blankLineAdded = page.DeepCopy();
        blankLineAdded.Elements.Single(element => element.Key == "xhs.body").Value = "测试正文\n\n";
        var readyForTopic = adapter.Next(secondNewline.State, blankLineAdded);
        Assert.Equal("topic_input", readyForTopic.State.Step);
        Assert.Equal(ActionType.Wait, readyForTopic.Action!.Kind);
    }

    [Fact]
    public void Body_border_extension_allows_one_fallback_scroll_without_retry_loop()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft() with { Tags = ["共创"] }) with { Step = "topic_start" };
        state.Data["enter_count"] = 0;
        state.Data["end_scroll_count"] = 0;
        var page = Editor() with
        {
            Window = new BrowserWindowMetrics(0, 0, 800, 887, 800, 787, 2),
        };
        var editor = page.Elements.Single(element => element.Key == "xhs.body");
        editor.Bounds = new Rect(390.5, 320, 632, 468);
        editor.Value = "测试正文\n\n";
        editor.Focused = true;
        editor.CaretAtEnd = true;

        var decision = adapter.Next(state, page);

        Assert.Equal(ActionType.Scroll, decision.Action!.Kind);
        Assert.Equal(1, decision.State.Data["caret_scroll_count"]!.GetValue<int>());
        Assert.Equal(0, decision.State.Data["end_scroll_count"]!.GetValue<int>());
        var ready = adapter.Next(decision.State, page);
        Assert.Equal("topic_input", ready.State.Step);
        var input = adapter.Next(ready.State, page);
        Assert.Equal(ActionType.InsertText, input.Action!.Kind);
        Assert.Equal("#共创", input.Action.Text);
    }

    [Fact]
    public void Missing_caret_bounds_still_scrolls_the_long_body_tail_up()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft() with { Tags = ["共创"] }) with { Step = "topic_start" };
        var page = Editor() with
        {
            Window = new BrowserWindowMetrics(0, 0, 800, 887, 800, 787, 2),
        };
        var editor = page.Elements.Single(element => element.Key == "xhs.body");
        editor.Bounds = new Rect(390.5, 320, 632, 442);
        editor.Value = "测试正文";
        editor.Focused = true;
        editor.CaretAtEnd = true;
        editor.CaretBounds = null;

        var decision = adapter.Next(state, page);

        Assert.Equal(ActionType.Scroll, decision.Action!.Kind);
        Assert.Equal("xhs.body", decision.Action.Target);
        Assert.True(decision.Action.DeltaY > 300);
    }

    [Fact]
    public void Topic_caret_near_viewport_bottom_is_scrolled_up_before_input()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft() with { Tags = ["共创"] }) with { Step = "topic_start" };
        var page = Editor() with
        {
            Window = new BrowserWindowMetrics(0, 0, 800, 888, 800, 788, 2),
        };
        var editor = page.Elements.Single(element => element.Key == "xhs.body");
        editor.Bounds = new Rect(253, 291.5, 632, 486);
        editor.Value = "测试正文";
        editor.Focused = true;
        editor.CaretAtEnd = true;
        editor.CaretBounds = new Rect(253, 762, 0, 21);

        var decision = adapter.Next(state, page);

        Assert.Equal(ActionType.Scroll, decision.Action!.Kind);
        Assert.Equal("xhs.body", decision.Action.Target);
        Assert.True(decision.Action.DeltaY > 300);

        var scrolled = page.DeepCopy();
        scrolled.Elements.Single(element => element.Key == "xhs.body").CaretBounds = new Rect(253, 350, 0, 21);
        var newline = adapter.Next(decision.State, scrolled);
        Assert.Equal(ActionType.KeyPress, newline.Action!.Kind);
        Assert.Equal("Enter", newline.Action.Key);
    }

    [Fact]
    public void Topic_input_stops_if_the_caret_remains_outside_the_viewport()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft() with { Tags = ["共创"] }) with { Step = "topic_start" };
        state.Data["caret_scroll_count"] = 1;
        var page = Editor();
        var editor = page.Elements.Single(element => element.Key == "xhs.body");
        editor.Value = "测试正文";
        editor.Focused = true;
        editor.CaretAtEnd = true;
        editor.CaretBounds = new Rect(100, 900, 0, 21);

        var decision = adapter.Next(state, page);

        Assert.Equal(DecisionType.NeedsHuman, decision.Type);
        Assert.Contains("可视区域", decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Zero_caret_rectangle_is_unavailable_not_offscreen()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft() with { Tags = ["共创"] }) with { Step = "topic_start" };
        state.Data["caret_scroll_count"] = 1;
        state.Data["enter_count"] = 1;
        var page = Editor();
        var editor = page.Elements.Single(element => element.Key == "xhs.body");
        editor.Bounds = new Rect(245.5, -85, 632, 442);
        editor.Value = "测试正文\n";
        editor.Focused = true;
        editor.CaretAtEnd = true;
        editor.CaretBounds = new Rect(0, 0, 0, 0);

        var decision = adapter.Next(state, page);

        Assert.Equal(ActionType.KeyPress, decision.Action!.Kind);
        Assert.Equal("Enter", decision.Action.Key);
    }

    [Fact]
    public void Topics_scroll_body_end_into_view_instead_of_repeated_arrow_keys()
    {
        var adapter = new XiaohongshuAdapter();
        var state = adapter.InitialState(Draft() with { Tags = ["共创"] }) with { Step = "topic_start" };
        var longBody = Editor();
        longBody.Elements.Single(element => element.Key == "xhs.body").Bounds = new Rect(100, 180, 400, 700);

        var scroll = adapter.Next(state, longBody);
        Assert.Equal(ActionType.Scroll, scroll.Action!.Kind);
        Assert.Equal("xhs.body", scroll.Action.Target);
        Assert.True(scroll.Action.DeltaY > 0);

        var positioned = Editor();
        var editor = positioned.Elements.Single(element => element.Key == "xhs.body");
        editor.Bounds = new Rect(100, -350, 400, 700);
        editor.Focused = false;
        editor.CaretAtEnd = false;
        var click = adapter.Next(scroll.State, positioned);
        Assert.Equal(ActionType.Click, click.Action!.Kind);

        var clicked = positioned.DeepCopy();
        editor = clicked.Elements.Single(element => element.Key == "xhs.body");
        editor.Focused = true;
        editor.CaretAtEnd = false;
        var endKey = adapter.Next(click.State, clicked);
        Assert.Equal(ActionType.KeyPress, endKey.Action!.Kind);
        Assert.Equal("MoveToEnd", endKey.Action.Key);

        var atEnd = clicked.DeepCopy();
        editor = atEnd.Elements.Single(element => element.Key == "xhs.body");
        editor.CaretAtEnd = true;
        editor.Value = "测试正文";
        endKey.State.Data["caret_scroll_count"] = 1;
        var newline = adapter.Next(endKey.State, atEnd);
        Assert.Equal(ActionType.KeyPress, newline.Action!.Kind);
        Assert.Equal("Enter", newline.Action.Key);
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

    private static AdapterState ReachReview(XiaohongshuAdapter adapter, Observation page)
    {
        var state = adapter.InitialState(Draft()) with { Step = "preflight" };
        for (var i = 0; i < 15 && state.Step != "review"; i++)
        {
            var decision = adapter.Next(state, page);
            Assert.NotEqual(DecisionType.NeedsHuman, decision.Type);
            state = decision.State;
        }
        Assert.Equal("review", state.Step);
        return state;
    }

    private static PublishDraft Draft() => new("draft-1", "xiaohongshu", 1, 1, "测试标题", "测试正文", ["/tmp/one.png"], [], new System.Text.Json.Nodes.JsonObject { ["account_id"] = "user-1", ["red_id"] = "red-1" });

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
