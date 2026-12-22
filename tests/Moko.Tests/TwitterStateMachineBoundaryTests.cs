using System.Text.Json.Nodes;
using Moko.Application;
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
        for (var i = 0; i < 200; i++)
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
        Assert.Fail("上传进度未完成时不应在超时预算后仍未转人工，或发生了自动提交");
    }

    [Fact]
    public void Weighted_length_handles_emoji_cjk_and_adjacent_urls_accurately()
    {
        Assert.Equal(2, TwitterText.WeightedLength("😀")); // UTF-16 代理对是一个 2 权重 rune，不是 4
        Assert.Equal(23 + 1 + 23, TwitterText.WeightedLength("https://a.co https://b.co/long/path")); // 中间空格计 1
        Assert.Equal(23 + 4 + 23, TwitterText.WeightedLength("https://a.co 与 https://b.co")); // 空格1 + 与2 + 空格1
        Assert.Equal(23 + 2 + 23, TwitterText.WeightedLength("https://a.co与https://b.co")); // 无空格相邻两个 URL
        Assert.Equal(23 + 2, TwitterText.WeightedLength("https://a.co。")); // 中文句号不被吞入 URL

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
        Assert.True(input.ClipboardRestoreCount > 0, "BrowserExecutor 应在动作后恢复剪贴板");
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
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken)
        {
            var baseKey = target.Split('#')[0];
            var hit = Last.Elements.Where(e => e.Key == baseKey).Any(e =>
                x >= e.Bounds.X && x <= e.Bounds.X + e.Bounds.Width && y >= e.Bounds.Y && y <= e.Bounds.Y + e.Bounds.Height);
            return Task.FromResult(hit);
        }
    }

    private sealed class PageInput(SimulatedXPage page, PageTransport transport) : IInputController
    {
        private string _targetKey = "";
        public int ClipboardRestoreCount { get; private set; }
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
        public void RestoreClipboardAfterPaste() => ClipboardRestoreCount++;
        public void Scroll(int deltaY) { }
        public void SelectFiles(IReadOnlyList<string> paths) => page.ApplyAction(new BrowserAction { Kind = ActionType.UploadFiles, Paths = paths });
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("confirm")]
    public async Task Explicitly_reconfirmed_new_task_after_commit_step_runs_review_without_oscillation(string previousStep)
    {
        using var page = new SimulatedXPage();
        var config = new JsonObject
        {
            ["resume_required"] = true,
            ["resume_step"] = previousStep,
            ["resume_state"] = new JsonObject { ["upload_index"] = 0, ["tab_id"] = page.TabId },
        };
        var adapter = new TwitterAdapter();
        var draft = Draft([], config: config);

        // 新任务 preflight 本身不直接发提交点击，而是进入安全的 upload/body/review 核对路径。
        var preflight = adapter.Next(adapter.InitialState(draft) with { Step = "preflight" }, page.Observe());
        Assert.Equal(DecisionType.Act, preflight.Type);
        Assert.False(preflight.Action!.Committing);
        Assert.Equal("upload", preflight.State.Step);

        // 连续两次用户明确再次确认的任务都应一致执行（不出现第 2 次拦截、第 3 次放行的状态漂移）。
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var taskDraft = draft with { Config = (JsonObject)config.DeepClone() };
            var result = await new SerialRunner().RunAsync(adapter, page.CreateExecutor(), taskDraft, CancellationToken.None);
            Assert.True(result.Status == PublishTaskStatus.Succeeded, $"attempt {attempt}: {result.Status}: {result.Message}");
            page.Toast = null; // 上一次成功 toast 在两次手动确认之间自然过期消失
            Assert.Single(page.Actions.Where(a => a.Committing).ToArray().Skip(attempt));
        }
    }

    [Fact]
    public async Task Confirm_ignores_hidden_or_stale_success_toasts()
    {
        using var page = new SimulatedXPage { Body = "正文" };
        var adapter = new TwitterAdapter();
        var state = adapter.InitialState(Draft([])) with { Step = "review" };
        state.Data["account_handle"] = "moko_local";

        // 点击前页面上已有一个成功 toast（上一次残留）
        var reviewDecision = adapter.Next(state, WithToast(page.Observe(), visible: true));
        Assert.Equal(DecisionType.Act, reviewDecision.Type);
        Assert.True(reviewDecision.Action!.Committing);

        // 点击后没有出现新的可见 toast：旧 toast 仍在可见，不能判成功
        var staleDecision = adapter.Next(reviewDecision.State, WithToast(page.Observe(), visible: true));
        Assert.Equal(DecisionType.Act, staleDecision.Type);
        Assert.NotEqual(DecisionType.Succeeded, staleDecision.Type);

        // 隐藏 toast 也不构成成功证据
        var hiddenOnly = adapter.Next(state, WithToast(page.Observe(), visible: false));
        Assert.NotEqual(DecisionType.Succeeded, hiddenOnly.Type);

        // 出现第 2 个可见 toast（计数从 1 增到 2）才算新成功证据
        var twoToasts = WithToast(WithToast(page.Observe(), visible: true), visible: true);
        Assert.Equal(DecisionType.Succeeded, adapter.Next(reviewDecision.State, twoToasts).Type);
    }

    [Fact]
    public void Confirm_accepts_replacement_toast_after_observing_old_toast_cleared()
    {
        using var page = new SimulatedXPage { Body = "正文" };
        var adapter = new TwitterAdapter();
        var state = adapter.InitialState(Draft([])) with { Step = "review" };
        state.Data["account_handle"] = "moko_local";

        var afterReview = adapter.Next(state, WithToast(page.Observe(), visible: true)).State;
        var afterClear = adapter.Next(afterReview, page.Observe()); // 旧 toast 消失（visible count 0）
        Assert.Equal(DecisionType.Act, afterClear.Type);
        var afterNew = adapter.Next(afterClear.State, WithToast(page.Observe(), visible: true)); // 新 toast 出现（仍 1 个）

        Assert.Equal(DecisionType.Succeeded, afterNew.Type);
    }

    private static Observation WithToast(Observation observation, bool visible)
    {
        var copy = observation.DeepCopy();
        copy.Elements.Add(new ElementSnapshot { Key = "twitter.toast", Text = "Your post was sent. View", Visible = visible, Enabled = true, Bounds = new Rect(300, 10, 200, 40) });
        return copy;
    }

    [Fact]
    public void Resume_rejects_evidence_from_another_draft_id()
    {
        using var page = new SimulatedXPage();
        var p = page.AddImage(1);
        page.SeedExistingPreviews([p]);
        var config = new JsonObject
        {
            ["resume_required"] = true,
            ["resume_step"] = "upload",
            ["resume_state"] = new JsonObject { ["upload_index"] = 1, ["tab_id"] = page.TabId, ["draft_id"] = "other-draft-id" },
        };
        var adapter = new TwitterAdapter();
        var state = adapter.InitialState(Draft([p], config: config)) with { Step = "preflight" };
        Assert.Equal(DecisionType.NeedsHuman, adapter.Next(state, page.Observe()).Type);
    }

    [Fact]
    public async Task Real_store_runner_allows_user_reconfirmed_retry_after_confirm_timeout()
    {
        using var fixture = new TestStore();
        var draft = fixture.Creations.Create(fixture.Store.CreateSession("推").Id,
            new DraftContent("", "重试验证正文", [], []), Domain.PlatformIds.Twitter);
        var adapters = new Dictionary<string, IPlatformAdapter> { [Domain.PlatformIds.Twitter] = new TwitterAdapter() };

        async Task<PublishTaskResult> RunOnceAsync(bool expectSuccess, string? resumeOverride = null)
        {
            var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
            fixture.Store.BindPublishTarget(confirmation.Id, new PublishTarget("default-chrome:twitter:moko_local", "@moko_local", "moko_local"));
            confirmation = fixture.Store.GetPublishConfirmation(confirmation.Id)!;
            var task = fixture.Store.ConfirmPublish(confirmation.Id, draft.Revision, confirmation.Target.Fingerprint);
            var runner = new PublishTaskRunner(fixture.Store, new SerialRunner(new RunLimits(90, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1))),
                new RetryBrowser(expectSuccess), adapters);
            var result = await runner.ExecuteAsync(task, CancellationToken.None);
            fixture.Store.CompletePublish(new PublishCompletion(task.Id, result.Status == PublishTaskStatus.Succeeded ? PublishRunStatus.Submitted : PublishRunStatus.NeedsHuman,
                MokoJson.Serialize(result.State), result.Message, result.Events.Any(e => e.Detail["committing"]?.GetValue<bool>() == true), []));
            return result;
        }

        var first = await RunOnceAsync(false);
        Assert.Equal(PublishTaskStatus.NeedsHuman, first.Status);
        Assert.Equal(DraftStatus.Draft, fixture.Store.GetDraft(draft.Id)!.Status); // 草稿恢复可重试

        // 第 2 次（上次 state 为 confirm）用户明确再次确认 -> 成功
        Assert.Equal(PublishTaskStatus.Succeeded, (await RunOnceAsync(true)).Status);
        Assert.Equal(DraftStatus.Submitted, fixture.Store.GetDraft(draft.Id)!.Status);
    }

    private sealed class RetryBrowser(bool succeedOnPost) : IEffectExecutor
    {
        private string _body = "";
        public Task BeforeTaskAsync(string? entryUrl, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            var elements = new List<ElementSnapshot>
            {
                new() { Key = "twitter.body", Role = "textbox", Value = _body, Bounds = new Rect(100, 100, 400, 150), Visible = true, Enabled = true },
                new() { Key = "twitter.file", Role = "file", Visible = false, Enabled = true, Bounds = new Rect(0, 0, 0, 0), Attributes = new Dictionary<string, string> { ["accept"] = "image/png" } },
                new() { Key = "twitter.upload_surface", Role = "button", Text = "图", Visible = true, Enabled = true, Bounds = new Rect(100, 300, 50, 30), Attributes = new Dictionary<string, string> { ["data-testid"] = "toolBarAttachmentButton" } },
                new() { Key = "twitter.post", Role = "button", Text = "Post", Visible = true, Enabled = true, Bounds = new Rect(400, 300, 90, 36) },
                new() { Key = "twitter.profile_link", Role = "link", Visible = true, Enabled = true, Bounds = new Rect(10, 400, 120, 40), Attributes = new Dictionary<string, string> { ["href"] = "/moko_local" } },
            };
            if (succeedOnPost && _body.Length > 0 && _posted)
            {
                elements.Add(new ElementSnapshot { Key = "twitter.toast", Text = "Your post was sent. View", Visible = true, Enabled = true, Bounds = new Rect(200, 10, 250, 40) });
            }
            return Task.FromResult(new Observation { Url = TwitterAdapter.EditorUrl, TabId = 3, Elements = elements, Window = new BrowserWindowMetrics(0, 0, 1000, 760, 1000, 760, 2) });
        }
        private bool _posted;
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            if (action.Kind == ActionType.PasteText) _body = action.Text ?? "";
            if (action.Committing) _posted = true;
            return Task.CompletedTask;
        }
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
