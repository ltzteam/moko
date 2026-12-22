using System.Text.Json.Nodes;
using Moko.Publishing;
using Moko.Publishing.Twitter;
using Xunit;

namespace Moko.Tests;

public sealed class TwitterPopupAndSlowLoadTests
{
    [Fact]
    public void Composer_control_selectors_are_scoped_to_popup_dialog()
    {
        var adapter = new TwitterAdapter();
        var query = adapter.ObservationQuery(adapter.InitialState(Draft()));
        var byKey = query.Selectors.ToDictionary(s => s.Key, s => s.Selector);

        foreach (var key in new[] { "twitter.body", "twitter.file", "twitter.upload_surface", "twitter.preview", "twitter.upload_loading", "twitter.post" })
        {
            Assert.Contains("[role=\"dialog\"]", byKey[key], StringComparison.Ordinal);
        }
        // toast 渲染在文档根节点浮层、个人主页链接在侧栏导航：不进弹窗 scope
        Assert.DoesNotContain("[role=\"dialog\"] [data-testid=\"toast\"]", byKey["twitter.toast"], StringComparison.Ordinal);
        Assert.Contains("AppTabBar_Profile_Link", byKey["twitter.profile_link"], StringComparison.Ordinal);
        Assert.Contains("not(:has(", byKey["twitter.guard_dialog"], StringComparison.Ordinal);
    }

    [Fact]
    public void Modal_popup_over_home_url_is_recognized_as_editor_without_renavigating()
    {
        var adapter = new TwitterAdapter();
        var state = adapter.InitialState(Draft()) with { Step = "start" };
        var obs = ReadyModalObservation("https://x.com/home", "正文");

        var startDecision = adapter.Next(state, obs);
        Assert.Equal(DecisionType.Act, startDecision.Type);
        Assert.Equal(ActionType.Wait, startDecision.Action!.Kind); // 不重新 Navigate 弹新标签/新弹窗
        Assert.Equal("await_editor", startDecision.State.Step);

        // 进入 review 时 URL 仍是 /home（弹窗叠在首页上），也不应报“已离开编辑器”
        var reviewState = adapter.InitialState(Draft() with { Body = "正文" }) with { Step = "review" };
        reviewState.Data["account_handle"] = "moko_local";
        var reviewDecision = adapter.Next(reviewState, ReadyModalObservation("https://x.com/home", "正文"));
        Assert.Equal(DecisionType.Act, reviewDecision.Type);
        Assert.True(reviewDecision.Action!.Committing);
    }

    [Fact]
    public async Task Slow_editor_load_waits_for_stability_and_succeeds_within_default_step_budget()
    {
        var adapter = new TwitterAdapter();
        // 模拟慢加载：前 130 次观察弹窗未就绪（超出旧 await_editor 80 次与 SerialRunner 默认 100 步预算），之后才出现稳定弹窗
        var browser = new SlowPopupExecutor(emptyObservationsBeforeReady: 130);
        var result = await new SerialRunner().RunAsync(adapter, browser, Draft(), CancellationToken.None);

        Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
        Assert.True(browser.MaxObservedTabId > 0);
        // 整个任务里默认 RunLimits 下步数未超限
        Assert.Single(browser.Actions, a => a.Committing);
    }

    [Fact]
    public void Await_editor_requires_two_consecutive_ready_checks_and_resets_streak_on_flicker()
    {
        var adapter = new TwitterAdapter();
        var state = adapter.InitialState(Draft()) with { Step = "await_editor" };

        var firstReady = adapter.Next(state, ReadyModalObservation("https://x.com/compose/post", ""));
        Assert.Equal("await_editor", firstReady.State.Step); // 第一次就绪还不直接写，先等稳定
        Assert.True(firstReady.Action!.DurationMs >= 1000);

        // 闪退到加载中（弹窗消失）→ 重置稳定性计数
        var flicker = adapter.Next(firstReady.State, LoadingObservation());
        Assert.Equal(DecisionType.Act, flicker.Type);
        Assert.Equal("await_editor", flicker.State.Step);

        var readyAgain = adapter.Next(flicker.State, ReadyModalObservation("https://x.com/compose/post", ""));
        Assert.Equal("await_editor", readyAgain.State.Step);
        var stable = adapter.Next(readyAgain.State, ReadyModalObservation("https://x.com/compose/post", ""));
        Assert.Equal("preflight", stable.State.Step); // 连续第二次就绪才进入 preflight
    }

    [Fact]
    public void Slow_page_body_verify_and_media_review_have_extended_wait_budgets()
    {
        var adapter = new TwitterAdapter();
        var bodyVerify = adapter.InitialState(Draft() with { Body = "目标正文" }) with { Step = "body_verify" };
        bodyVerify.Data["account_handle"] = "moko_local";
        var current = bodyVerify;
        for (var i = 0; i < 40; i++) // 超过旧的 20 次（5 秒）预算
        {
            var decision = adapter.Next(current, ReadyModalObservation("https://x.com/compose/post", "还没写完"));
            Assert.Equal(DecisionType.Act, decision.Type);
            current = decision.State;
        }

        // review 中发帖按钮因图片仍在处理而 disabled（Enabled=false）持续 40 次也不提前放弃
        var review = adapter.InitialState(Draft() with { Body = "目标正文" }) with { Step = "review" };
        review.Data["account_handle"] = "moko_local";
        var reviewCurrent = review;
        for (var i = 0; i < 40; i++)
        {
            var obs = ReadyModalObservation("https://x.com/compose/post", "目标正文");
            obs.Elements.Single(e => e.Key == "twitter.post").Enabled = false;
            var decision = adapter.Next(reviewCurrent, obs);
            Assert.True(decision.Type == DecisionType.Act, $"iteration {i}: {decision.Type} {decision.Message}");
            reviewCurrent = decision.State;
        }
    }

    [Fact]
    public void Tab_id_is_pinned_early_during_slow_load()
    {
        var adapter = new TwitterAdapter();
        var state = adapter.InitialState(Draft());
        Assert.Null(adapter.ObservationQuery(state).TabId);

        var first = adapter.Next(state, LoadingObservation(tabId: 77));
        Assert.Equal((ulong)77, adapter.ObservationQuery(first.State).TabId);
    }

    private static PublishDraft Draft() => new(
        "d1", "twitter", 1, 1, null, "正文", [], [],
        new JsonObject { ["editor_url"] = TwitterAdapter.EditorUrl });

    private static Observation ReadyModalObservation(string url, string body)
    {
        var obs = LoadingObservation();
        return new Observation
        {
            Url = url,
            TabId = obs.TabId,
            Window = obs.Window,
            Elements =
            [
                new ElementSnapshot { Key = "twitter.body", Role = "textbox", Value = body, Bounds = new Rect(120, 120, 520, 160), Visible = true, Enabled = true },
                new ElementSnapshot { Key = "twitter.file", Role = "file", Visible = false, Enabled = true, Multiple = true, Bounds = new Rect(0, 0, 0, 0), Attributes = new Dictionary<string, string> { ["accept"] = "image/png", ["id"] = "file" } },
                new ElementSnapshot { Key = "twitter.upload_surface", Role = "button", Text = "图", Bounds = new Rect(120, 320, 60, 36), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["data-testid"] = "toolBarAttachmentButton" } },
                new ElementSnapshot { Key = "twitter.post", Role = "button", Text = "Post", Bounds = new Rect(540, 420, 90, 36), Visible = true, Enabled = true },
                new ElementSnapshot { Key = "twitter.profile_link", Role = "link", Bounds = new Rect(20, 420, 150, 40), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["href"] = "/moko_local" } },
            ],
        };
    }

    private static Observation LoadingObservation(ulong tabId = 77) => new()
    {
        Url = "https://x.com/compose/post",
        TabId = tabId,
        Elements =
        [
            new ElementSnapshot { Key = "twitter.profile_link", Role = "link", Bounds = new Rect(20, 420, 150, 40), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["href"] = "/moko_local" } },
            new ElementSnapshot { Key = "twitter.open_composer", Role = "link", Text = "Post", Bounds = new Rect(30, 320, 180, 48), Visible = true, Enabled = true },
        ],
        Window = new BrowserWindowMetrics(0, 0, 1000, 760, 1000, 760, 2),
    };

    private sealed class SlowPopupExecutor(int emptyObservationsBeforeReady) : IEffectExecutor
    {
        private int _observations;
        private string _body = "";
        private bool _posted;
        public ulong MaxObservedTabId { get; private set; }
        public List<BrowserAction> Actions { get; } = [];

        public Task BeforeTaskAsync(string? entryUrl, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            _observations++;
            if (query.TabId is { } pinned) MaxObservedTabId = Math.Max(MaxObservedTabId, pinned);
            if (_observations <= emptyObservationsBeforeReady) return Task.FromResult(LoadingObservation());
            var obs = ReadyModalObservation(_posted ? "https://x.com/home" : "https://x.com/compose/post", _body);
            if (_posted) obs.Elements.Add(new ElementSnapshot { Key = "twitter.toast", Text = "Your post was sent. View", Visible = true, Enabled = true, Bounds = new Rect(200, 10, 240, 40) });
            return Task.FromResult(obs);
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            if (action.Kind == ActionType.PasteText) _body = action.Text ?? "";
            if (action.Committing) _posted = true;
            return Task.CompletedTask;
        }
    }
}
public sealed class TwitterSidebarEntryTests
{
    [Fact]
    public void Default_entry_is_home_feed_and_never_compose_url()
    {
        var adapter = new TwitterAdapter();
        var draft = new PublishDraft("d", "twitter", 1, 1, null, "正文", [], [], new JsonObject());
        var state = adapter.InitialState(draft);

        Assert.Equal("https://x.com/home", adapter.EntryUrl(state));
        Assert.Equal("https://x.com/home", ((IPlatformTargetReader)adapter).TargetEntryUrl);
    }

    [Fact]
    public void Clicks_sidebar_post_button_instead_of_navigating_to_compose_url()
    {
        var adapter = new TwitterAdapter();
        var draft = new PublishDraft("d", "twitter", 1, 1, null, "正文", [], [], new JsonObject());

        // start 在 /home 且弹窗未开 -> 进入 open_composer（不 Navigate）
        var start = adapter.Next(adapter.InitialState(draft), HomeWithoutModalObservation());
        Assert.Equal(DecisionType.Act, start.Type);
        Assert.NotEqual(ActionType.Navigate, start.Action!.Kind);

        // open_composer 直接点击左侧栏 Post 按钮（非提交动作），下一步等弹窗
        var open = adapter.Next(start.State, HomeWithoutModalObservation());
        Assert.Equal(DecisionType.Act, open.Type);
        Assert.Equal(ActionType.Click, open.Action!.Kind);
        Assert.False(open.Action.Committing);
        Assert.Equal("twitter.open_composer", open.Action.Target);
        Assert.Equal("await_editor", open.State.Step);
    }

    [Fact]
    public void Does_not_click_sidebar_button_again_when_modal_already_open()
    {
        var adapter = new TwitterAdapter();
        var draft = new PublishDraft("d", "twitter", 1, 1, null, "正文", [], [], new JsonObject());
        var state = adapter.InitialState(draft) with { Step = "open_composer" };
        var modalOpen = HomeWithoutModalObservation();
        modalOpen.Elements.Add(new ElementSnapshot { Key = "twitter.body", Role = "textbox", Value = "", Bounds = new Rect(120, 120, 520, 160), Visible = true, Enabled = true });

        var decision = adapter.Next(state, modalOpen);

        Assert.Equal(DecisionType.Act, decision.Type);
        Assert.NotEqual("twitter.open_composer", decision.Action?.Target);
        Assert.Equal("await_editor", decision.State.Step);
    }

    [Fact]
    public void Guard_messages_report_specific_cause_instead_of_generic_security_error()
    {
        var adapter = new TwitterAdapter();
        var initial = adapter.InitialState(new PublishDraft("d", "twitter", 1, 1, null, "正文", [], [], new JsonObject())) with { Step = "open_composer" };

        var login = adapter.Next(initial, HomeWithoutModalObservation("https://x.com/i/flow/login"));
        Assert.Equal(DecisionType.NeedsHuman, login.Type);
        Assert.Contains("登录", login.Message, StringComparison.Ordinal);

        var challengeObs = HomeWithoutModalObservation();
        challengeObs.Elements.Add(new ElementSnapshot { Key = "twitter.guard_dialog", Role = "dialog", Text = "安全验证 Verify you are human", Visible = true, Enabled = true, Bounds = new Rect(200, 200, 400, 200) });
        var challenge = adapter.Next(initial, challengeObs);
        Assert.Equal(DecisionType.NeedsHuman, challenge.Type);
        Assert.Contains("安全验证", challenge.Message, StringComparison.Ordinal);

        var dialogObs = HomeWithoutModalObservation();
        dialogObs.Elements.Add(new ElementSnapshot { Key = "twitter.guard_dialog", Role = "dialog", Text = "要放弃这篇帖子吗？", Visible = true, Enabled = true, Bounds = new Rect(200, 200, 400, 200) });
        var dialog = adapter.Next(initial, dialogObs);
        Assert.Equal(DecisionType.NeedsHuman, dialog.Type);
        Assert.Contains("放弃", dialog.Message, StringComparison.Ordinal);

        var errorObs = HomeWithoutModalObservation();
        errorObs.Elements.Add(new ElementSnapshot { Key = "twitter.guard_error", Role = "alert", Text = "Something went wrong. Try reloading.", Visible = true, Enabled = true, Bounds = new Rect(100, 10, 400, 40) });
        var error = adapter.Next(initial, errorObs);
        Assert.Equal(DecisionType.NeedsHuman, error.Type);
        Assert.Contains("Something went wrong", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Empty_or_nonmodal_chrome_dialog_wrappers_do_not_block_but_real_modal_prompt_does()
    {
        var adapter = new TwitterAdapter();
        var draft = new PublishDraft("d", "twitter", 1, 1, null, "正文", [], [], new JsonObject { ["editor_url"] = "https://x.com/home" });
        var state = adapter.InitialState(draft) with { Step = "open_composer" };
        var obs = HomeWithoutModalObservation();

        // X 撰写弹窗周边可能存在空文本或非 modal 的 role="dialog" 工具壳层 —— 不应拦截
        obs.Elements.Add(new ElementSnapshot { Key = "twitter.guard_dialog", Role = "dialog", Text = "", Visible = true, Enabled = true, Bounds = new Rect(100, 80, 600, 500) });
        var chrome = adapter.Next(state, obs);
        Assert.NotEqual(DecisionType.NeedsHuman, chrome.Type);

        // 真正有文字的 modal 拦截确认（放弃帖子）仍然必须停止
        var realPrompt = HomeWithoutModalObservation();
        realPrompt.Elements.Add(new ElementSnapshot { Key = "twitter.guard_dialog", Role = "dialog", Text = "Discard post? 放弃帖子", Visible = true, Enabled = true, Bounds = new Rect(200, 200, 400, 200) });
        var stop = adapter.Next(state, realPrompt);
        Assert.Equal(DecisionType.NeedsHuman, stop.Type);
        Assert.Contains("Discard post?", stop.Message, StringComparison.Ordinal);
    }

    private static Observation HomeWithoutModalObservation(string url = "https://x.com/home") => new()
    {
        Url = url,
        TabId = 5,
        Elements =
        [
            new ElementSnapshot { Key = "twitter.open_composer", Role = "link", Text = "Post", Bounds = new Rect(30, 320, 180, 48), Visible = true, Enabled = true },
            new ElementSnapshot { Key = "twitter.profile_link", Role = "link", Text = "@moko_local", Bounds = new Rect(20, 420, 150, 40), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["href"] = "/moko_local" } },
        ],
        Window = new BrowserWindowMetrics(0, 0, 1000, 760, 1000, 760, 2),
    };
}

public sealed class TwitterRealDomContractTests
{
    [Fact]
    public void Upload_surface_selector_covers_button_without_testid_and_upload_target_prefers_button_over_tiny_file_input()
    {
        var adapter = new TwitterAdapter();
        var query = adapter.ObservationQuery(adapter.InitialState(new PublishDraft("d", "twitter", 1, 1, null, "正文", [], [], new JsonObject())));
        var selectors = query.Selectors.ToDictionary(s => s.Key, s => s);
        Assert.True(selectors.ContainsKey("twitter.upload_surface"));
        var uploadSelector = selectors["twitter.upload_surface"].Selector;
        Assert.True(uploadSelector.Contains("fileInput", StringComparison.Ordinal) || uploadSelector.Contains("Add photos or video", StringComparison.Ordinal));

        // 模拟真实 X：fileInput 存在但很小（2×2 透明隐藏框），没有 id，按钮无 data-testid、只有 aria-label
        var obs = ReadyObservationWithUpload();
        obs.Elements.Add(new ElementSnapshot
        {
            Key = "twitter.file",
            Role = "file",
            Visible = true,
            Enabled = true,
            Multiple = true,
            Bounds = new Rect(120, 500, 2, 2),
            Attributes = new Dictionary<string, string> { ["accept"] = "image/jpeg,image/png", ["data-testid"] = "fileInput" },
        });
        var state = adapter.InitialState(new PublishDraft("d", "twitter", 1, 1, null, "正文", [Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png")], [], new JsonObject { ["editor_url"] = "https://x.com/home" })) with { Step = "upload" };
        state.Data["upload_index"] = 0;
        // 临时让文件存在以专注测试控件选择（upload 步骤本身不查文件存在性，但保持一致）
        File.WriteAllBytes(state.Data["assets"]!.AsArray()[0]!.GetValue<string>(), [1, 2, 3]);
        try
        {
            var decision = adapter.Next(state, obs);
            Assert.Equal(DecisionType.Act, decision.Type);
            Assert.Equal(ActionType.UploadFiles, decision.Action!.Kind);
            Assert.StartsWith("twitter.upload_surface#", decision.Action.Target, StringComparison.Ordinal);
        }
        finally
        {
            foreach (var path in state.Data["assets"]!.AsArray()) File.Delete(path!.GetValue<string>());
        }
    }

    [Fact]
    public void Composer_avatar_handle_matches_and_mismatches_release_or_stop_flow()
    {
        var adapter = new TwitterAdapter();
        var obs = ReadyObservationWithUpload();
        var avatar = new ElementSnapshot
        {
            Key = "twitter.composer_avatar",
            Role = "presentation",
            Visible = true,
            Enabled = true,
            Bounds = new Rect(140, 130, 40, 40),
            Attributes = new Dictionary<string, string> { ["data-testid"] = "UserAvatar-Container-moko_local" },
        };
        obs.Elements.Add(avatar);

        var preflight = adapter.InitialState(new PublishDraft("d", "twitter", 1, 1, null, "正文", [], [], new JsonObject { ["editor_url"] = "https://x.com/home" })) with { Step = "preflight" };
        var ok = adapter.Next(preflight, obs);
        Assert.Equal(DecisionType.Act, ok.Type);
        Assert.Equal("preflight", preflight.Step); // 未改动传入 state

        avatar.Attributes["data-testid"] = "UserAvatar-Container-someone_else";
        var mismatch = adapter.Next(preflight, obs);
        Assert.Equal(DecisionType.NeedsHuman, mismatch.Type);
        Assert.Contains("账号", mismatch.Message, StringComparison.Ordinal);
    }

    private static Observation ReadyObservationWithUpload() => new()
    {
        Url = "https://x.com/home",
        TabId = 5,
        Elements =
        [
            new ElementSnapshot { Key = "twitter.body", Role = "textbox", Value = "", Bounds = new Rect(120, 120, 520, 160), Visible = true, Enabled = true },
            new ElementSnapshot { Key = "twitter.upload_surface", Role = "button", Text = "Add photos or video", Bounds = new Rect(120, 490, 40, 40), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["aria-label"] = "Add photos or video" } },
            new ElementSnapshot { Key = "twitter.post", Role = "button", Text = "Post", Bounds = new Rect(540, 490, 90, 36), Visible = false, Enabled = false },
            new ElementSnapshot { Key = "twitter.profile_link", Role = "link", Bounds = new Rect(20, 420, 150, 40), Visible = true, Enabled = true, Attributes = new Dictionary<string, string> { ["href"] = "/moko_local" } },
        ],
        Window = new BrowserWindowMetrics(0, 0, 1000, 760, 1000, 760, 2),
    };
}
