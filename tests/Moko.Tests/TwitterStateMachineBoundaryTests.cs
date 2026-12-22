using System.Text.Json.Nodes;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Twitter;
using Xunit;

namespace Moko.Tests;

/// <summary>Issue #11：通过公共 SerialRunner / Next / BrowserExecutor 验证多图、续跑和长度边界行为。</summary>
public sealed class TwitterStateMachineBoundaryTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Uploads_two_to_four_images_in_order_while_waiting_for_progressbars(int imageCount)
    {
        using var page = new SimulatedXPage { ProgressbarTicksPerUpload = 2 };
        var paths = Enumerable.Range(1, imageCount).Select(i => page.AddImage(i)).ToArray();
        var draft = Draft(paths) with { Body = $"带 {imageCount} 张图的推文" };

        var result = await new SerialRunner().RunAsync(new TwitterAdapter(), page.CreateExecutor(), draft, CancellationToken.None);

        Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
        Assert.Equal(paths, page.PublishedImages);
        Assert.Equal(paths, page.PreviewPaths);
        Assert.Equal("带 " + imageCount + " 张图的推文", page.Body);
        Assert.Single(page.Actions, a => a.Committing);
        Assert.True(page.SawUploadProgressbar);
    }

    [Theory]
    [InlineData("label")]
    [InlineData("toolbar-button")]
    [InlineData("visible-input")]
    public async Task Resolves_upload_targets_across_control_surfaces_for_multiple_images(string surfaceKind)
    {
        using var page = new SimulatedXPage { SurfaceKind = surfaceKind };
        var paths = Enumerable.Range(1, 3).Select(i => page.AddImage(i)).ToArray();
        var draft = Draft(paths);

        var result = await new SerialRunner().RunAsync(new TwitterAdapter(), page.CreateExecutor(), draft, CancellationToken.None);

        Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
        Assert.Equal(paths, page.PreviewPaths);
        Assert.All(page.Actions.Where(a => a.Kind == ActionType.UploadFiles), action =>
        {
            Assert.Single(action.Paths!);
            if (surfaceKind == "label") Assert.StartsWith("twitter.upload_surface#", action.Target, StringComparison.Ordinal);
            else if (surfaceKind == "visible-input") Assert.StartsWith("twitter.file#", action.Target, StringComparison.Ordinal);
            else Assert.StartsWith("twitter.upload_surface#", action.Target, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Stuck_progressbar_times_out_to_human_instead_of_committing()
    {
        using var page = new SimulatedXPage { NeverFinishProgressbar = true };
        var path = page.AddImage(1);
        var result = await new SerialRunner(new RunLimits(300, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)))
            .RunAsync(new TwitterAdapter(), page.CreateExecutor(), Draft([path]), CancellationToken.None);

        Assert.Equal(PublishTaskStatus.NeedsHuman, result.Status);
        Assert.Contains("图片", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(page.Actions, a => a.Committing);
    }

    [Fact]
    public async Task Short_or_excess_preview_counts_stop_for_human()
    {
        using var shortPage = new SimulatedXPage { DropUploads = true };
        var path = shortPage.AddImage(1);
        var shortResult = await new SerialRunner(new RunLimits(300, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)))
            .RunAsync(new TwitterAdapter(), shortPage.CreateExecutor(), Draft([path]), CancellationToken.None);
        Assert.Equal(PublishTaskStatus.NeedsHuman, shortResult.Status);
        Assert.DoesNotContain(shortPage.Actions, a => a.Committing);

        using var extraPage = new SimulatedXPage { AddExtraPreviewOnUpload = true };
        var extraPath = extraPage.AddImage(1);
        var extraResult = await new SerialRunner(new RunLimits(300, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)))
            .RunAsync(new TwitterAdapter(), extraPage.CreateExecutor(), Draft([extraPath]), CancellationToken.None);
        Assert.Equal(PublishTaskStatus.NeedsHuman, extraResult.Status);
        Assert.Contains("意外增加", extraResult.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(extraPage.Actions, a => a.Committing);
    }

    [Theory]
    [InlineData("preflight")]
    [InlineData("upload")]
    [InlineData("upload_settle")]
    [InlineData("body")]
    [InlineData("review")]
    [InlineData("confirm")]
    public void Account_change_at_any_stage_stops_for_human(string step)
    {
        using var page = new SimulatedXPage { Account = "someone_else", Toast = step == "confirm" ? "Your post was sent. View" : null };
        var adapter = new TwitterAdapter();
        var state = adapter.InitialState(Draft([])) with { Step = step };
        state.Data["account_handle"] = "moko_local";

        var decision = adapter.Next(state, page.Observe());

        Assert.Equal(DecisionType.NeedsHuman, decision.Type);
        Assert.Null(decision.Action);
    }

    [Fact]
    public async Task Resume_with_matching_tab_and_progress_uploads_only_remaining_images()
    {
        using var page = new SimulatedXPage();
        var paths = Enumerable.Range(1, 3).Select(i => page.AddImage(i)).ToArray();
        page.SeedExistingPreviews([paths[0]]); // 页面上已有第 1 张
        var config = new JsonObject
        {
            ["resume_required"] = true,
            ["resume_step"] = "upload_settle",
            ["resume_state"] = new JsonObject { ["upload_index"] = 1, ["tab_id"] = page.TabId },
        };
        var draft = Draft(paths, config: config);

        var result = await new SerialRunner().RunAsync(new TwitterAdapter(), page.CreateExecutor(), draft, CancellationToken.None);

        Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
        Assert.Equal(paths, page.PreviewPaths);
        var uploadedPaths = page.Actions.Where(a => a.Kind == ActionType.UploadFiles).SelectMany(a => a.Paths!).ToArray();
        Assert.Equal(paths[1..], uploadedPaths); // 不重传已在页面上的第 1 张
        Assert.Equal(2, uploadedPaths.Length);
    }

    [Fact]
    public void Resume_rejects_cross_tab_or_mismatched_progress_evidence()
    {
        using var page = new SimulatedXPage();
        var paths = Enumerable.Range(1, 2).Select(i => page.AddImage(i)).ToArray();
        page.SeedExistingPreviews([paths[0]]);
        var adapter = new TwitterAdapter();

        foreach (var resumeTabId in new ulong[] { page.TabId + 1 })
        {
            var config = new JsonObject
            {
                ["resume_required"] = true,
                ["resume_step"] = "upload",
                ["resume_state"] = new JsonObject { ["upload_index"] = 1, ["tab_id"] = resumeTabId },
            };
            var state = adapter.InitialState(Draft(paths, config: config)) with { Step = "preflight" };
            var decision = adapter.Next(state, page.Observe());
            Assert.Equal(DecisionType.NeedsHuman, decision.Type);
            Assert.Contains("续跑依据", decision.Message, StringComparison.Ordinal);
        }

        // upload_index 与页面实际预览数不符同样拒绝
        var mismatched = new JsonObject
        {
            ["resume_required"] = true,
            ["resume_step"] = "upload",
            ["resume_state"] = new JsonObject { ["upload_index"] = 2, ["tab_id"] = page.TabId },
        };
        var mismatchState = adapter.InitialState(Draft(paths, config: mismatched)) with { Step = "preflight" };
        Assert.Equal(DecisionType.NeedsHuman, adapter.Next(mismatchState, page.Observe()).Type);
    }

    [Theory]
    [InlineData("body_verify")]
    [InlineData("review")]
    public async Task Resume_after_text_or_review_interruption_verifies_and_completes_once(string resumeStep)
    {
        using var page = new SimulatedXPage();
        page.Body = "正文\n#Moko";
        var config = new JsonObject
        {
            ["resume_required"] = true,
            ["resume_step"] = resumeStep,
            ["resume_state"] = new JsonObject { ["upload_index"] = 0, ["tab_id"] = page.TabId },
        };
        var draft = Draft([], body: "正文", tags: ["Moko"], config: config);

        var result = await new SerialRunner().RunAsync(new TwitterAdapter(), page.CreateExecutor(), draft, CancellationToken.None);

        Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
        Assert.DoesNotContain(page.Actions, a => a.Kind == ActionType.PasteText); // 已一致的正文不重复写入
        Assert.Single(page.Actions, a => a.Committing);
    }

    [Fact]
    public void Review_with_persistent_upload_progressbar_never_commits()
    {
        using var page = new SimulatedXPage { NeverFinishProgressbar = true, Body = "正文" };
        var adapter = new TwitterAdapter();
        var state = adapter.InitialState(Draft([])) with { Step = "review" };
        state.Data["account_handle"] = "moko_local";
        for (var i = 0; i < 70; i++)
        {
            var decision = adapter.Next(state, page.Observe());
            if (decision.Type != DecisionType.Act)
            {
                Assert.Equal(DecisionType.NeedsHuman, decision.Type);
                Assert.Null(decision.Action);
                return;
            }
            Assert.False(decision.Action!.Committing);
            state = decision.State;
        }
        Assert.Fail("上传进度未完成时不应在 70 次观察后提交");
    }

    [Fact]
    public void Weighted_length_handles_emoji_cjk_and_adjacent_urls_accurately()
    {
        Assert.Equal(2, TwitterText.WeightedLength("😀")); // UTF-16 代理对是一个 2 权重 rune，不是 4
        Assert.Equal(23 + 1 + 23, TwitterText.WeightedLength("https://a.co https://b.co/long/path")); // 中间空格计 1
        Assert.Equal(23 + 4 + 23, TwitterText.WeightedLength("https://a.co 与 https://b.co")); // 空格1 + 与2 + 空格1

        var adapter = new TwitterAdapter();
        Assert.Empty(adapter.Validate(Draft([], body: string.Concat(Enumerable.Repeat("😀", 140)))));
        Assert.Contains(adapter.Validate(Draft([], body: string.Concat(Enumerable.Repeat("😀", 141)))), i => i.Code == "content_too_long");

        // 正文与话题拼接后的长度恰好 280 通过、281 拒绝
        var body = new string('汉', 130); // 260
        Assert.Empty(adapter.Validate(Draft([], body: body, tags: ["abcdefghij"]))); // 260 + 1(换行) + 1(#) + 10 = 272
        var exact280 = Draft([], body: body, tags: [new string('a', 18)]); // 260 + 1(\n) + 1(#) + 18 = 280
        Assert.Equal(280, TwitterText.WeightedLength(TwitterText.BuildText(exact280.Body, exact280.Tags)));
        Assert.Empty(adapter.Validate(exact280));
        var over = Draft([], body: body, tags: [new string('a', 19)]); // 260 + 1 + 1 + 19 = 281
        Assert.Equal(281, TwitterText.WeightedLength(TwitterText.BuildText(over.Body, over.Tags)));
        Assert.Contains(adapter.Validate(over), i => i.Code == "content_too_long");
    }

    [Fact]
    public void Duplicate_topics_differing_only_by_case_are_rejected_consistently()
    {
        var issues = new TwitterAdapter().Validate(Draft([], body: "正文", tags: ["AI", "ai"]));
        Assert.Contains(issues, i => i.Code == "topic_invalid");
    }

    [Fact]
    public async Task Real_browser_executor_runs_three_image_flow_with_indexed_targets()
    {
        using var page = new SimulatedXPage { SurfaceKind = "label", ProgressbarTicksPerUpload = 1 };
        var paths = Enumerable.Range(1, 3).Select(i => page.AddImage(i)).ToArray();
        var transport = new PageTransport(page);
        var input = new PageInput(page, transport);
        var executor = new BrowserExecutor(transport, input, new Random(3));

        var result = await new SerialRunner().RunAsync(new TwitterAdapter(), executor, Draft(paths, body: "多图执行器验证"), CancellationToken.None);

        Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
        Assert.Equal(paths, page.PreviewPaths);
        Assert.True(page.PreviewPaths.SequenceEqual(page.PublishedImages));
        Assert.Equal("多图执行器验证", page.Body);
        Assert.Single(page.Actions, a => a.Committing);
    }

    private sealed class PageTransport(SimulatedXPage page) : IObservationTransport
    {
        public Observation Last { get; private set; } = page.Observe();
        public bool IsConnected => true;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            Last = page.Observe();
            page.AdvanceTick();
            return Task.FromResult(Last);
        }
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class PageInput(SimulatedXPage page, PageTransport transport) : IInputController
    {
        private string _targetKey = "";
        public void ActivateChrome() { }
        public void EnsureChromeFrontmost() { }
        public void EnsureChromeTabActive(ulong tabId) { }
        public void ActivateChromeTab(ulong tabId) { }
        public void OpenUrl(string url) => page.Url = url;
        public void MoveTo(ScreenPoint point)
        {
            var viewportY = point.Y - (transport.Last.Window!.OuterHeight - transport.Last.Window.InnerHeight);
            var hit = transport.Last.Elements.FirstOrDefault(e => e.Bounds.Width > 0 &&
                point.X >= e.Bounds.X && point.X <= e.Bounds.X + e.Bounds.Width &&
                viewportY >= e.Bounds.Y && viewportY <= e.Bounds.Y + e.Bounds.Height);
            _targetKey = hit?.Key ?? "";
            if (_targetKey == "twitter.body") page.BodyFocused = true;
        }
        public void Click(ScreenPoint point) { MoveTo(point); ClickCurrent(); }
        public void ClickCurrent()
        {
            if (_targetKey == "twitter.post") page.ApplyAction(new BrowserAction { Kind = ActionType.Click, Target = "twitter.post", Committing = true });
        }
        public void TypeText(string text) { }
        public void KeyPress(string key) { }
        public void SelectAll() { }
        public void PasteText(string text) => page.ApplyAction(new BrowserAction { Kind = ActionType.PasteText, Text = text });
        public void RestoreClipboardAfterPaste() { }
        public void Scroll(int deltaY) { }
        public void SelectFiles(IReadOnlyList<string> paths) => page.ApplyAction(new BrowserAction { Kind = ActionType.UploadFiles, Paths = paths });
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("confirm")]
    public void Resume_never_replays_commit_steps(string previousStep)
    {
        using var page = new SimulatedXPage();
        var config = new JsonObject
        {
            ["resume_required"] = true,
            ["resume_step"] = previousStep,
            ["resume_state"] = new JsonObject { ["upload_index"] = 0, ["tab_id"] = page.TabId },
        };
        var adapter = new TwitterAdapter();
        var state = adapter.InitialState(Draft([], config: config)) with { Step = "preflight" };

        var decision = adapter.Next(state, page.Observe());

        Assert.Equal(DecisionType.NeedsHuman, decision.Type);
        Assert.Null(decision.Action);
    }

    internal static PublishDraft Draft(IReadOnlyList<string> assets, string body = "正文", IReadOnlyList<string>? tags = null, JsonObject? config = null) =>
        new(Guid.NewGuid().ToString(), PlatformIds.Twitter, 1, 1, null, body, assets, tags ?? [],
            config ?? new JsonObject { ["editor_url"] = SimulatedXPage.DefaultUrl });

    internal sealed class SimulatedXPage : IDisposable
    {
        public const string DefaultUrl = "http://localhost:8765/fixtures/twitter/?scenario=normal";
        private readonly List<string> _files = [];
        private readonly List<string> _previewPaths = [];
        private readonly List<(string Path, int RemainingTicks)> _processing = [];
        public string Url { get; set; } = DefaultUrl;
        public string Body { get; set; } = "";
        public string Account { get; set; } = "moko_local";
        public ulong TabId { get; set; } = 7;
        public string? Toast { get; set; }
        public string SurfaceKind { get; set; } = "toolbar-button";
        public int ProgressbarTicksPerUpload { get; set; }
        public bool NeverFinishProgressbar { get; set; }
        public bool DropUploads { get; set; }
        public bool AddExtraPreviewOnUpload { get; set; }
        public bool SawUploadProgressbar { get; private set; }
        public string PostScenario { get; set; } = "normal";
        public List<BrowserAction> Actions { get; } = [];
        public IReadOnlyList<string> PreviewPaths => _previewPaths;
        public IReadOnlyList<string> PublishedImages { get; private set; } = [];

        public string AddImage(int index)
        {
            var path = Path.Combine(Path.GetTempPath(), $"moko-tw-sim-{Guid.NewGuid()}-{index}.png");
            File.WriteAllBytes(path, [137, 80, 78, 71, (byte)index]);
            _files.Add(path);
            return path;
        }

        public bool BodyFocused { get; set; }
        public void AdvanceTick() => Tick();

        public void SeedExistingPreviews(IEnumerable<string> paths) => _previewPaths.AddRange(paths);

        public Observation Observe()
        {
            var elements = new List<ElementSnapshot>
            {
                new() { Key = "twitter.body", Role = "textbox", Value = Body, Text = Body, Bounds = new Rect(100, 100, 500, 160), Visible = true, Enabled = true, Focused = BodyFocused },
                new()
                {
                    Key = "twitter.file", Role = "file", Bounds = SurfaceKind == "visible-input" ? new Rect(110, 310, 100, 32) : new Rect(0, 0, 0, 0),
                    Visible = SurfaceKind == "visible-input", Enabled = true, Multiple = true,
                    Attributes = new Dictionary<string, string> { ["accept"] = "image/jpeg,image/png,image/webp", ["id"] = "file-input" },
                },
                new() { Key = "twitter.post", Role = "button", Text = "Post", Bounds = new Rect(500, 420, 90, 36), Visible = true, Enabled = true },
                new() { Key = "twitter.profile_link", Role = "link", Text = "@" + Account, Bounds = new Rect(20, 420, 150, 40), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["href"] = "/" + Account } },
            };
            if (SurfaceKind == "label")
            {
                elements.Add(new ElementSnapshot { Key = "twitter.upload_surface", Role = null, Text = "上传", Bounds = new Rect(110, 310, 80, 32), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["for"] = "file-input" } });
            }
            else if (SurfaceKind == "toolbar-button")
            {
                elements.Add(new ElementSnapshot { Key = "twitter.upload_surface", Role = "button", Text = "图片", Bounds = new Rect(220, 310, 80, 32), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["data-testid"] = "toolBarAttachmentButton" } });
            }

            for (var i = 0; i < _previewPaths.Count; i++)
            {
                elements.Add(new ElementSnapshot { Key = "twitter.preview", Text = "", Bounds = new Rect(100 + i * 120, 280, 110, 80), Visible = true, Enabled = true });
            }
            if (NeverFinishProgressbar || _processing.Count > 0)
            {
                SawUploadProgressbar = true;
                elements.Add(new ElementSnapshot { Key = "twitter.upload_loading", Role = "progressbar", Bounds = new Rect(100, 280, 110, 80), Visible = true, Enabled = true });
            }
            if (Toast is not null)
            {
                elements.Add(new ElementSnapshot { Key = "twitter.toast", Text = Toast, Bounds = new Rect(400, 10, 260, 40), Visible = true, Enabled = true });
            }
            return new Observation
            {
                Url = Url,
                TabId = TabId,
                Elements = elements,
                PageState = new Dictionary<string, JsonNode?>
                {
                    ["submission_succeeded"] = Toast?.Contains("was sent", StringComparison.OrdinalIgnoreCase) == true,
                },
                Window = new BrowserWindowMetrics(0, 0, 1000, 760, 1000, 760, 2),
            };
        }

        public IEffectExecutor CreateExecutor() => new ExecutorAdapter(this);

        public void ApplyAction(BrowserAction action)
        {
            Actions.Add(action);
            switch (action.Kind)
            {
                case ActionType.Navigate:
                    Url = action.Url!;
                    break;
                case ActionType.UploadFiles:
                    foreach (var path in action.Paths!)
                    {
                        if (!DropUploads) _processing.Add((path, ProgressbarTicksPerUpload));
                    }
                    Tick();
                    break;
                case ActionType.PasteText:
                    Body = action.Text ?? "";
                    break;
                case ActionType.Click when action.Target?.StartsWith("twitter.post", StringComparison.Ordinal) == true:
                    if (PostScenario == "no-success") break;
                    PublishedImages = _previewPaths.ToArray();
                    Toast = "Your post was sent. View";
                    break;
            }
        }

        private void Tick()
        {
            for (var i = _processing.Count - 1; i >= 0; i--)
            {
                var (path, ticks) = _processing[i];
                if (NeverFinishProgressbar || ticks > 0)
                {
                    _processing[i] = (path, ticks - 1);
                }
                else
                {
                    _processing.RemoveAt(i);
                    _previewPaths.Add(path);
                    if (AddExtraPreviewOnUpload) _previewPaths.Add(path);
                }
            }
        }

        public void Dispose()
        {
            foreach (var path in _files) { try { File.Delete(path); } catch { } }
        }

        private sealed class ExecutorAdapter(SimulatedXPage page) : IEffectExecutor
        {
            public Task BeforeTaskAsync(string? entryUrl, CancellationToken cancellationToken)
            {
                if (entryUrl is not null) page.Url = entryUrl;
                return Task.CompletedTask;
            }

            public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
            {
                // 每次观察对应一次事件循环推进：模拟异步上传处理计数递减。
                var snapshot = page.Observe();
                page.Tick();
                return Task.FromResult(snapshot);
            }

            public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
            {
                if (action.Kind == ActionType.Wait)
                {
                    page.Tick();
                    return Task.CompletedTask;
                }
                page.ApplyAction(action);
                page.Tick();
                return Task.CompletedTask;
            }
        }
    }
}
