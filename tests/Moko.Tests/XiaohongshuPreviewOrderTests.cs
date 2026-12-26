using Moko.Application;
using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuPreviewOrderTests
{
    [Fact]
    public void Review_rejects_swapped_first_image_with_same_count()
    {
        var adapter = new XiaohongshuAdapter();
        var draft = Draft() with { AssetIds = ["/tmp/one.png", "/tmp/two.png"] };
        var baselinePage = FilledPage(["blob:first", "blob:second"]);
        var state = ReadyReviewState(adapter, draft, baselinePage);

        var swapped = FilledPage(["blob:second", "blob:first"]);
        var decision = adapter.Next(state, swapped);

        Assert.Equal(DecisionType.NeedsHuman, decision.Type);
        Assert.False(decision.Action?.Committing ?? false);
        Assert.Contains("顺序", decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Review_rejects_missing_or_duplicate_preview_identity_evidence()
    {
        var adapter = new XiaohongshuAdapter();
        var draft = Draft() with { AssetIds = ["/tmp/one.png", "/tmp/two.png"] };
        var state = ReadyReviewState(adapter, draft, FilledPage(["blob:first", "blob:second"]));

        var noEvidence = FilledPage([]);
        RemoveByKey(noEvidence, "xhs.preview_image");
        noEvidence.Elements.Add(new ElementSnapshot { Key = "xhs.preview", Text = "", Safe = true, Enabled = true, Visible = true });
        noEvidence.Elements.Add(new ElementSnapshot { Key = "xhs.preview", Text = "", Safe = true, Enabled = true, Visible = true });

        var decision = adapter.Next(state, noEvidence);

        Assert.Equal(DecisionType.NeedsHuman, decision.Type);
        Assert.False(decision.Action?.Committing ?? false);
    }

    [Fact]
    public void Review_accepts_matching_order_even_when_previews_are_offscreen()
    {
        var adapter = new XiaohongshuAdapter();
        var draft = Draft() with { AssetIds = ["/tmp/one.png", "/tmp/two.png"] };
        var state = ReadyReviewState(adapter, draft, FilledPage(["blob:first", "blob:second"]));

        var reviewPage = FilledPage(["blob:first", "blob:second"]);
        foreach (var element in reviewPage.Elements.Where(element => element.Key is "xhs.preview" or "xhs.preview_image")) element.Visible = false;

        var decision = adapter.Next(state, reviewPage);

        Assert.Equal(DecisionType.Act, decision.Type);
        Assert.True(decision.Action!.Committing);
    }

    [Fact]
    public async Task Sequential_uploads_record_order_baseline_and_reordered_review_is_rejected()
    {
        var adapter = new XiaohongshuAdapter();
        var image1 = Path.Combine(Path.GetTempPath(), $"moko-xhs-a-{Guid.NewGuid()}.png");
        var image2 = Path.Combine(Path.GetTempPath(), $"moko-xhs-b-{Guid.NewGuid()}.png");
        await File.WriteAllBytesAsync(image1, [1]);
        await File.WriteAllBytesAsync(image2, [2]);
        try
        {
            var normalExec = new SimulatedUploadExecutor(image1, image2, reorderAtReview: false);
            var ok = await new SerialRunner().RunAsync(adapter, normalExec, Draft() with { AssetIds = [image1, image2] }, CancellationToken.None);
            Assert.True(ok.Status == PublishTaskStatus.Succeeded, $"{ok.Status}: {ok.Message}");

            var swappedExec = new SimulatedUploadExecutor(image1, image2, reorderAtReview: true);
            var bad = await new SerialRunner().RunAsync(adapter, swappedExec, Draft() with { AssetIds = [image1, image2] }, CancellationToken.None);
            Assert.True(bad.Status == PublishTaskStatus.NeedsHuman, $"{bad.Status}: {bad.Message}");
            Assert.False(swappedExec.Committed);
        }
        finally
        {
            File.Delete(image1);
            File.Delete(image2);
        }
    }

    [Fact]
    public void Heic_is_rejected_by_validate_and_not_treated_as_image_upload_input()
    {
        var adapter = new XiaohongshuAdapter();
        var heic = Path.Combine(Path.GetTempPath(), $"moko-heic-{Guid.NewGuid()}.heic");
        File.WriteAllBytes(heic, [1, 2, 3]);
        try
        {
            Assert.DoesNotContain(".heic", adapter.Capability.AllowedImageExtensions);
            var issues = adapter.Validate(Draft() with { AssetIds = [heic] });
            Assert.Contains(issues, issue => issue.Code == "image_invalid");

            var page = Editor();
            page.Elements.Single(element => element.Key == "xhs.file").Attributes["accept"] = ".heic";
            var state = adapter.InitialState(Draft() with { AssetIds = [heic] }) with { Step = "upload" };
            var decision = adapter.Next(state, page);

            Assert.NotEqual(ActionType.UploadFiles, decision.Action?.Kind);
            Assert.Equal(DecisionType.NeedsHuman, decision.Type);
        }
        finally { File.Delete(heic); }
    }

    [Fact]
    public void Sensing_profile_routes_video_tab_to_video_editor_state_and_keeps_image_features_scoped()
    {
        var adapter = new XiaohongshuAdapter();
        var profile = ((IPlatformSensingProvider)adapter).SensingProfile;

        var videoUrl = "https://creator.xiaohongshu.com/publish/publish?source=official&target=video";
        var videoObs = FilledPage([]) with { Url = videoUrl };
        Assert.Equal("compose_video_editor", PageStateEvaluator.Evaluate(profile, videoUrl, videoObs, null).Id);

        var imageUrl = XiaohongshuAdapter.EditorUrl;
        var imageObs = FilledPage([]) with { Url = imageUrl };
        Assert.Equal("compose_editor", PageStateEvaluator.Evaluate(profile, imageUrl, imageObs, null).Id);

        var switchedObs = FilledPage([]) with { Url = "https://creator.xiaohongshu.com/publish/publish?source=official" };
        switchedObs.Elements.Add(new ElementSnapshot { Key = "xhs.video_file", Safe = true, Enabled = true, Visible = false });
        Assert.Equal("compose_video_editor", PageStateEvaluator.Evaluate(profile, switchedObs.Url, switchedObs, null).Id);

        var composeFeature = profile.Features.Single(feature => feature.Id == "compose.post");
        Assert.Equal(["compose_editor"], composeFeature.ApplicablePageStateIds);
    }

    private static AdapterState ReachReview(XiaohongshuAdapter adapter, AdapterState fromState, Observation page)
    {
        var current = fromState;
        for (var i = 0; i < 20 && current.Step != "review"; i++)
        {
            var decision = adapter.Next(current, page);
            Assert.NotEqual(DecisionType.NeedsHuman, decision.Type);
            current = decision.State;
        }
        Assert.Equal("review", current.Step);
        return current;
    }

    private static AdapterState ReadyReviewState(XiaohongshuAdapter adapter, PublishDraft draft, Observation page) =>
        ReachReview(adapter, adapter.InitialState(draft) with { Step = "preflight" }, page);

    private static PublishDraft Draft() => new("draft-1", "xiaohongshu", 1, 1, "测试标题", "测试正文", ["/tmp/one.png"], [], new JsonObject
    {
        ["account_id"] = "user-1",
        ["red_id"] = "red-1",
    });

    private static Observation Editor() => JsonSerializer.Deserialize<Observation>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-editor.json")), MokoJson.Options)!;

    private static Observation FilledPage(IReadOnlyList<string> imageSrcs)
    {
        var page = Editor();
        page.Elements.Single(element => element.Key == "xhs.title").Value = "测试标题";
        page.Elements.Single(element => element.Key == "xhs.body").Value = "测试正文";
        RemoveByKey(page, "xhs.preview");
        RemoveByKey(page, "xhs.preview_image");
        foreach (var src in imageSrcs) AddPreview(page, src, visible: true);
        return page;
    }

    private static void AddPreview(Observation page, string src, bool visible)
    {
        page.Elements.Add(new ElementSnapshot
        {
            Key = "xhs.preview",
            Text = "preview",
            Safe = true,
            Enabled = true,
            Visible = visible,
        });
        page.Elements.Add(new ElementSnapshot
        {
            Key = "xhs.preview_image",
            Text = "",
            Safe = true,
            Enabled = true,
            Visible = visible,
            Attributes = new Dictionary<string, string> { ["src"] = src },
        });
    }

    private static void RemoveByKey(Observation page, string key)
    {
        for (var i = page.Elements.Count - 1; i >= 0; i--)
            if (page.Elements[i].Key == key) page.Elements.RemoveAt(i);
    }

    private sealed class SimulatedUploadExecutor(string path1, string path2, bool reorderAtReview) : IEffectExecutor
    {
        private readonly List<string> _uploaded = [];
        private bool _titleFilled;
        private bool _bodyFilled;
        private bool _committed;

        public bool Committed => _committed;

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            if (_committed)
            {
                var done = Editor() with { Url = "https://creator.xiaohongshu.com/publish/success" };
                done.Elements.Add(new ElementSnapshot { Key = "xhs.success", Text = "发布成功", Safe = true, Enabled = true, Visible = true });
                return Task.FromResult(done);
            }
            var page = Editor();
            page.Elements.Single(element => element.Key == "xhs.title").Value = _titleFilled ? "测试标题" : "";
            page.Elements.Single(element => element.Key == "xhs.body").Value = _bodyFilled ? "测试正文" : "";
            RemoveByKey(page, "xhs.preview");
            RemoveByKey(page, "xhs.preview_image");
            foreach (var src in _uploaded)
            {
                page.Elements.Add(new ElementSnapshot { Key = "xhs.preview", Text = "preview", Safe = true, Enabled = true, Visible = true });
                page.Elements.Add(new ElementSnapshot
                {
                    Key = "xhs.preview_image",
                    Text = "",
                    Safe = true,
                    Enabled = true,
                    Visible = true,
                    Attributes = new Dictionary<string, string> { ["src"] = src },
                });
            }
            if (reorderAtReview && _titleFilled)
            {
                var images = page.Elements.Where(element => element.Key == "xhs.preview_image").ToList();
                images[0].Attributes["src"] = "blob:two";
                images[1].Attributes["src"] = "blob:one";
            }
            return Task.FromResult(page);
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            if (action.Kind == ActionType.UploadFiles && action.Paths is { Count: > 0 })
            {
                _uploaded.Add(action.Paths[0] == path1 ? "blob:one" : "blob:two");
            }
            if (action.Target == "xhs.title" && action.Kind == ActionType.PasteText) _titleFilled = true;
            if (action.Target == "xhs.body" && action.Kind == ActionType.PasteText) _bodyFilled = true;
            if (action.Committing) _committed = true;
            return Task.CompletedTask;
        }

        private static Observation Editor() => XiaohongshuPreviewOrderTests.Editor();
    }
}
