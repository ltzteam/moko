using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Publishing;
using Moko.Publishing.Twitter;
using Xunit;

namespace Moko.Tests;

public sealed class TwitterAdapterTests
{
    [Fact]
    public void Text_rules_apply_weighted_lengths_and_join_hashtags()
    {
        Assert.Equal(280, TwitterText.WeightedLength(new string('a', 280)));
        Assert.Equal(280, TwitterText.WeightedLength(new string('推', 140)));
        Assert.Equal(282, TwitterText.WeightedLength(new string('推', 141)));
        Assert.Equal(23 + 3, TwitterText.WeightedLength("https://example.com/very/long/path 文"));
        Assert.Equal(23, TwitterText.WeightedLength("https://t.co/abcdefghijk"));

        var text = TwitterText.BuildText("  第一条动态\r\n第二行  ", ["#日常", "日常", "Moko"]);
        Assert.Equal("第一条动态\n第二行\n#日常 #Moko", text);
        Assert.Equal(0, TwitterText.WeightedLength(null));
    }

    [Fact]
    public void Validation_enforces_twitter_limits_without_requiring_title_or_images()
    {
        var adapter = new TwitterAdapter();
        var textOnly = new PublishDraft("1", "twitter", 1, 1, "", "纯文字推文", [], [], []);
        Assert.Empty(adapter.Validate(textOnly));

        var tooLongBody = new string('字', 141);
        var tooLong = textOnly with { Body = tooLongBody, Tags = ["标签"] };
        Assert.Contains(adapter.Validate(tooLong), issue => issue.Code == "content_too_long");

        var fiveImages = textOnly with { AssetIds = Enumerable.Range(0, 5).Select(i => $"/tmp/{i}.png").ToArray() };
        Assert.Contains(adapter.Validate(fiveImages), issue => issue.Code == "image_count_invalid");

        var badTopics = textOnly with { Tags = ["两个 字", "重复", "重复", "#"] };
        Assert.Contains(adapter.Validate(badTopics), issue => issue.Code == "topic_invalid");

        var empty = textOnly with { Body = "  ", Tags = [] };
        Assert.Contains(adapter.Validate(empty), issue => issue.Code == "content_required");
    }

    [Fact]
    public async Task Serial_runner_completes_image_text_flow_with_one_committing_click()
    {
        var adapter = new TwitterAdapter();
        var browser = new SimulatedTwitterBrowser();
        var draft = Draft(browser) with { Body = "今天发布了新版本", Tags = ["Moko", "效率"], AssetIds = [browser.ImagePath] };

        var result = await new SerialRunner().RunAsync(adapter, browser, draft, CancellationToken.None);

        Assert.Equal(PublishTaskStatus.Succeeded, result.Status);
        Assert.Equal("今天发布了新版本\n#Moko #效率", browser.Body.TrimEnd());
        Assert.Equal([browser.ImagePath], browser.Images);
        Assert.Contains(browser.Actions, a => a.Kind == ActionType.UploadFiles);
        var commits = browser.Actions.Where(a => a.Committing).ToList();
        var commit = Assert.Single(commits);
        Assert.Equal(ActionType.Click, commit.Kind);
        Assert.Equal("twitter.post", commit.Target);
        Assert.Equal("Twitter 已明确确认发布", result.Message);
    }

    [Fact]
    public async Task Serial_runner_supports_text_only_posts()
    {
        var adapter = new TwitterAdapter();
        var browser = new SimulatedTwitterBrowser();
        var draft = Draft(browser) with { AssetIds = [] };

        var result = await new SerialRunner().RunAsync(adapter, browser, draft, CancellationToken.None);

        Assert.Equal(PublishTaskStatus.Succeeded, result.Status);
        Assert.DoesNotContain(browser.Actions, a => a.Kind == ActionType.UploadFiles);
        Assert.Single(browser.Actions, a => a.Committing);
    }

    [Fact]
    public void Existing_text_login_captcha_and_account_mismatch_require_human_without_input()
    {
        var adapter = new TwitterAdapter();
        var browser = new SimulatedTwitterBrowser();
        var initial = adapter.InitialState(Draft(browser)) with { Step = "preflight" };

        browser.Body = "别人写的草稿";
        Assert.Equal(DecisionType.NeedsHuman, adapter.Next(initial, browser.Observe()).Type);

        var clean = new SimulatedTwitterBrowser { Url = "https://x.com/login" };
        Assert.Equal(DecisionType.NeedsHuman, adapter.Next(initial, clean.Observe()).Type);

        var captcha = new SimulatedTwitterBrowser { GuardDialog = "安全验证 captcha" };
        Assert.Equal(DecisionType.NeedsHuman, adapter.Next(initial, captcha.Observe()).Type);

        var otherAccount = new SimulatedTwitterBrowser { Account = "different_user" };
        var boundState = initial;
        boundState.Data["account_handle"] = "moko_local";
        Assert.Equal(DecisionType.NeedsHuman, adapter.Next(boundState, otherAccount.Observe()).Type);
    }

    [Fact]
    public void Account_change_after_commit_beats_success_toast()
    {
        var adapter = new TwitterAdapter();
        var browser = new SimulatedTwitterBrowser { Scenario = "account-change", Account = "another_account", Toast = "Your post was sent. View" };
        var state = adapter.InitialState(Draft(browser)) with { Step = "confirm" };
        state.Data["account_handle"] = "moko_local";

        var decision = adapter.Next(state, browser.Observe());
        Assert.Equal(DecisionType.NeedsHuman, decision.Type);
        Assert.Contains("账号", decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_success_evidence_after_commit_never_reports_success()
    {
        var browser = new SimulatedTwitterBrowser { Scenario = "no-success" };
        var result = await new SerialRunner(new RunLimits(40, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)))
            .RunAsync(new TwitterAdapter(), browser, Draft(browser), CancellationToken.None);

        Assert.Equal(PublishTaskStatus.NeedsHuman, result.Status);
        Assert.Contains(browser.Actions, a => a.Committing);
        Assert.Single(browser.Actions, a => a.Committing);
    }

    [Fact]
    public void Resume_after_commit_or_without_matching_evidence_is_rejected()
    {
        var browser = new SimulatedTwitterBrowser();
        browser.Images.Add(browser.ImagePath!);
        var config = new JsonObject
        {
            ["resume_required"] = true,
            ["resume_step"] = "confirm",
            ["resume_state"] = new JsonObject { ["upload_index"] = 1, ["tab_id"] = 7 },
        };
        var adapter = new TwitterAdapter();
        // 上次 confirm 进度不会自动重放点击，新用户确认任务进入安全 upload 复核路径（详见边界测试）。
        var state = adapter.InitialState(Draft(browser) with { Config = config }) with { Step = "preflight" };
        var resumedAfterConfirm = adapter.Next(state, browser.Observe());
        Assert.Equal(DecisionType.Act, resumedAfterConfirm.Type);
        Assert.False(resumedAfterConfirm.Action!.Committing);

        // 没有上次任务进度时，页面上已有图片不得盲目继续上传。
        var unbacked = adapter.InitialState(Draft(browser) with
        {
            Config = new JsonObject { ["resume_required"] = true },
        }) with
        { Step = "preflight" };
        Assert.Equal(DecisionType.NeedsHuman, adapter.Next(unbacked, browser.Observe()).Type);

        // 有同标签、同任务进度依据且正文一致时，可以从剩余图片安全续跑。
        var backed = adapter.InitialState(Draft(browser) with
        {
            Config = new JsonObject
            {
                ["resume_required"] = true,
                ["resume_step"] = "upload",
                ["resume_state"] = new JsonObject { ["upload_index"] = 1, ["tab_id"] = 7 },
            },
            AssetIds = [browser.ImagePath, Path.Combine(Path.GetTempPath(), "second.png")],
        }) with
        { Step = "preflight" };
        var resumed = adapter.Next(backed, browser.Observe());
        Assert.Equal(DecisionType.Act, resumed.Type);
        Assert.Equal("upload", resumed.State.Step);
    }

    [Fact]
    public void Preflight_account_reader_reads_handle_from_profile_link()
    {
        IPlatformTargetReader reader = new TwitterAdapter();
        Assert.Equal("https://x.com/home", reader.TargetEntryUrl);
        var browser = new SimulatedTwitterBrowser();
        var account = reader.ReadAccount(browser.Observe());
        Assert.NotNull(account);
        Assert.Equal("moko_local", account!.AccountId);
        Assert.Equal("@moko_local", account.DisplayName);

        browser.ProfileHref = "https://x.com/SomeCreator?ref=nav";
        Assert.Equal("somecreator", reader.ReadAccount(browser.Observe())!.AccountId);
        browser.ProfileHref = "/home";
        Assert.Null(reader.ReadAccount(browser.Observe()));
    }

    [Fact]
    public void Synthetic_fixture_deserializes_and_matches_selector_contract()
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "twitter-synthetic-editor.json"));
        var observation = JsonSerializer.Deserialize<Observation>(json, MokoJson.Options)!;
        IPlatformTargetReader reader = new TwitterAdapter();
        Assert.Equal("moko_local", reader.ReadAccount(observation)!.AccountId);
        Assert.Contains(observation.Elements, e => e.Key == "twitter.body");
        Assert.Contains(observation.Elements, e => e.Key == "twitter.file");
        Assert.Contains(observation.Elements, e => e.Key == "twitter.post");
    }

    private static PublishDraft Draft(SimulatedTwitterBrowser browser) => new(
        Guid.NewGuid().ToString(), "twitter", 1, 1, null, "一条本地测试推文", [browser.ImagePath ?? ""], [],
        new System.Text.Json.Nodes.JsonObject { ["editor_url"] = browser.Url });

    internal sealed class SimulatedTwitterBrowser : IEffectExecutor
    {
        public string Url { get; set; } = "http://localhost:8765/fixtures/twitter/?scenario=normal";
        public string Body { get; set; } = "";
        public List<string> Images { get; } = [];
        public string Account { get; set; } = "moko_local";
        public string? ProfileHref { get; set; }
        public string? Toast { get; set; }
        public string? ToastLinkHref { get; set; }
        public string? GuardDialog { get; set; }
        public string ImagePath { get; set; } = "";
        public string Scenario { get; set; } = "normal";
        public List<BrowserAction> Actions { get; } = [];

        public SimulatedTwitterBrowser()
        {
            ImagePath = Path.Combine(Path.GetTempPath(), $"moko-twitter-{Guid.NewGuid()}.png");
            File.WriteAllBytes(ImagePath, [137, 80, 78, 71, 1, 2, 3]);
        }

        public Task BeforeTaskAsync(string? entryUrl, CancellationToken cancellationToken)
        {
            if (entryUrl is not null) Url = entryUrl;
            return Task.CompletedTask;
        }

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => Task.FromResult(Observe());

        public Observation Observe()
        {
            var elements = new List<ElementSnapshot>
            {
                new() { Key = "twitter.body", Role = "textbox", Value = Body, Bounds = new Rect(100, 100, 500, 150), Visible = true, Enabled = true, Focused = true, CaretAtEnd = true },
                new() { Key = "twitter.file", Role = "file", Bounds = new Rect(0, 0, 0, 0), Visible = false, Enabled = true, Multiple = true, Attributes = new Dictionary<string, string> { ["accept"] = "image/jpeg,image/png,image/webp", ["id"] = "file-input" } },
                new() { Key = "twitter.upload_surface", Role = "button", Text = "添加图片", Bounds = new Rect(100, 300, 100, 36), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["data-testid"] = "toolBarAttachmentButton" } },
                new() { Key = "twitter.post", Role = "button", Text = "发帖", Bounds = new Rect(500, 400, 90, 36), Visible = true, Enabled = true },
                new() { Key = "twitter.profile_link", Role = "link", Text = "@" + Account, Bounds = new Rect(20, 420, 150, 40), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["href"] = ProfileHref ?? "/" + Account } },
            };
            for (var i = 0; i < Images.Count; i++)
            {
                elements.Add(new ElementSnapshot { Key = "twitter.preview", Text = "img", Bounds = new Rect(100 + i * 120, 280, 110, 90), Visible = true, Enabled = true });
            }
            if (Toast is not null)
            {
                elements.Add(new ElementSnapshot { Key = "twitter.toast", Text = Toast, Bounds = new Rect(400, 10, 260, 40), Visible = true, Enabled = true });
                if (ToastLinkHref is not null)
                {
                    elements.Add(new ElementSnapshot { Key = "twitter.toast_view", Role = "link", Text = "View", Bounds = new Rect(500, 10, 60, 30), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["href"] = ToastLinkHref } });
                }
            }
            if (GuardDialog is not null)
            {
                elements.Add(new ElementSnapshot { Key = "twitter.guard_dialog", Role = "dialog", Text = GuardDialog, Bounds = new Rect(200, 200, 360, 200), Visible = true, Enabled = true });
            }

            var pageState = new Dictionary<string, System.Text.Json.Nodes.JsonNode?>
            {
                ["submission_succeeded"] = Toast?.Contains("was sent", StringComparison.OrdinalIgnoreCase) == true,
                ["dialog_text"] = GuardDialog,
            };
            return new Observation
            {
                Url = Url,
                TabId = 7,
                Elements = elements,
                PageState = pageState,
                Window = new BrowserWindowMetrics(0, 0, 1000, 800, 1000, 740, 2),
            };
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            switch (action.Kind)
            {
                case ActionType.Navigate:
                    Url = action.Url!;
                    break;
                case ActionType.UploadFiles:
                    Images.AddRange(action.Paths!);
                    break;
                case ActionType.PasteText:
                    Body = action.Text ?? "";
                    break;
                case ActionType.InsertText:
                    Body += action.Text ?? "";
                    break;
                case ActionType.Click when action.Target?.StartsWith("twitter.post", StringComparison.Ordinal) == true:
                    ScenarioAfterPost();
                    break;
            }
            return Task.CompletedTask;
        }

        private void ScenarioAfterPost()
        {
            switch (Scenario)
            {
                case "no-success":
                    return;
                case "account-change":
                    Account = "another_account";
                    Toast = "Your post was sent. View";
                    return;
                default:
                    Toast = "Your post was sent. View";
                    return;
            }
        }
    }
}

public sealed class TwitterBrowserExecutorTests
{
    [Fact]
    public async Task Real_browser_executor_completes_twitter_mock_flow()
    {
        var adapter = new TwitterAdapter();
        var transport = new FakeTransport();
        var input = new FakeInput(transport);
        var executor = new BrowserExecutor(transport, input, new Random(7));
        var entry = "http://localhost:8765/fixtures/twitter/?scenario=normal";
        var draft = new PublishDraft("d1", "twitter", 1, 1, null, "通过执行器发推", [], ["Moko"],
            new System.Text.Json.Nodes.JsonObject { ["editor_url"] = entry });

        var result = await new SerialRunner().RunAsync(adapter, executor, draft, CancellationToken.None);

        Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
        Assert.Equal("通过执行器发推\n#Moko", transport.Body.TrimEnd());
        Assert.True(transport.Posted);
        Assert.True(input.ActivatedChrome);
    }

    private sealed class FakeTransport : IObservationTransport
    {
        public string Body { get; set; } = "";
        public bool BodyFocused { get; set; }
        public bool Posted { get; set; }
        public bool IsConnected => true;

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            var elements = new List<ElementSnapshot>
            {
                new() { Key = "twitter.body", Role = "textbox", Value = Body, Text = Body, Bounds = new Rect(100, 100, 500, 150), Visible = true, Enabled = true, Focused = BodyFocused, CaretAtEnd = BodyFocused },
                new() { Key = "twitter.post", Role = "button", Text = "发帖", Bounds = new Rect(500, 300, 90, 36), Visible = true, Enabled = true },
                new() { Key = "twitter.profile_link", Role = "link", Text = "@moko_local", Bounds = new Rect(20, 420, 150, 40), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["href"] = "/moko_local" } },
            };
            if (Posted)
            {
                elements.Add(new ElementSnapshot { Key = "twitter.toast", Text = "Your post was sent. View", Bounds = new Rect(300, 10, 260, 40), Visible = true, Enabled = true });
            }
            return Task.FromResult(new Observation
            {
                Url = "http://localhost:8765/fixtures/twitter/?scenario=normal",
                TabId = 9,
                Elements = elements,
                Window = new BrowserWindowMetrics(0, 0, 1000, 720, 1000, 720, 2),
            });
        }

        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class FakeInput(FakeTransport transport) : IInputController
    {
        public bool ActivatedChrome { get; private set; }
        private string _target = "";
        public void ActivateChrome() => ActivatedChrome = true;
        public void EnsureChromeFrontmost() { }
        public void EnsureChromeTabActive(ulong tabId) { }
        public void ActivateChromeTab(ulong tabId) { }
        public void OpenUrl(string url) { }
        public void MoveTo(ScreenPoint point)
        {
            // MoveTo 目标由点击坐标与元素矩形判断：body 区域 x∈[100,600], y∈[100,250]。
            var isCandidate = point.X >= 120 && point.X <= 320 && point.Y >= 260 && point.Y <= 296;
            var isBody = point.X >= 100 && point.X <= 600 && point.Y >= 100 && point.Y <= 250;
            _target = isCandidate ? "twitter.topic_candidate" : isBody ? "twitter.body" : "twitter.post";
            if (isBody) transport.BodyFocused = true;
        }
        public void Click(ScreenPoint point) => MoveTo(point);
        public void ClickCurrent()
        {
            if (_target == "twitter.post") transport.Posted = true;
            if (_target == "twitter.topic_candidate")
            {
                var idx = transport.Body.LastIndexOf('#');
                if (idx >= 0) transport.Body = transport.Body[..idx] + "#Moko ";
            }
        }
        public void TypeText(string text) { }
        public void KeyPress(string key) { }
        private bool _selectAllPending;
        public void SelectAll() => _selectAllPending = true;
        public void PasteText(string text)
        {
            if (_selectAllPending || transport.Body.Length == 0)
            {
                transport.Body = text;
            }
            else
            {
                // InsertText 在光标处插入（模拟点击/输入后光标位于末尾）
                transport.Body = transport.Body + text;
            }
            _selectAllPending = false;
        }
        public void RestoreClipboardAfterPaste() { }
        public void Scroll(int deltaY) { }
        public void SelectFiles(IReadOnlyList<string> paths) { }
    }
}
