using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Moko.Publishing.Twitter;

/// <summary>Twitter（X）文本/图文发布的纯状态机。所有浏览器与 OS 副作用都由 Runner/Executor 执行。</summary>
public sealed partial class TwitterAdapter : IPlatformAdapter, IPlatformTargetReader
{
    public const string HomeUrl = "https://x.com/home";
    public const string EditorUrl = "https://x.com/compose/post";
    public const string AccountHomeUrl = "https://x.com/home";
    public const int MaxImages = 4;
    public const long MaxImageBytes = 5L * 1024 * 1024;

    private static readonly Lazy<IReadOnlyList<SelectorQuery>> SelectorSet = new(LoadSelectors);

    public PlatformDescriptor Descriptor { get; } = new(
        "twitter",
        "Twitter",
        "1.0.0-dotnet",
        NativeFrames.ProtocolVersion,
        ["text", "media", "readback", "hit_test", "human_takeover"]);

    string IPlatformTargetReader.TargetEntryUrl => AccountHomeUrl;
    string IPlatformTargetReader.PlatformLabel => "Twitter";

    public PlatformAccount? ReadAccount(Observation observation) => ReadAccountHandle(observation) is { } handle
        ? new PlatformAccount(handle, $"@{handle}")
        : null;

    public PlatformCapability Capability { get; } = new(
        "twitter",
        "Twitter",
        "Twitter",
        true,
        SupportsTitle: false,
        TitleRequired: false,
        MaxTitleUtf16Length: null,
        MaxBodyWithTopicsLength: null,
        MaxTopicCount: null,
        UsesWeightedBodyLength: true,
        MaxWeightedBodyLength: TwitterText.MaxWeightedLength,
        MinMediaCount: 0,
        MaxMediaCount: MaxImages,
        MaxMediaBytes: MaxImageBytes,
        [".jpg", ".jpeg", ".png", ".webp"],
        (body, tags) => TwitterText.WeightedLength(TwitterText.BuildText(body, tags)));

    public IReadOnlyList<ValidationIssue> Validate(PublishDraft draft)
    {
        var cap = Capability;
        var issues = new List<ValidationIssue>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in draft.Tags)
        {
            var tag = TwitterText.CleanTag(raw);
            if (tag.Length == 0 || tag.Any(char.IsWhiteSpace) || !seen.Add(tag))
            {
                issues.Add(Issue("topic_invalid", "Twitter 话题不能为空、重复或包含空白字符", "tags"));
            }
        }

        var text = TwitterText.BuildText(draft.Body, draft.Tags);
        if (text.Length == 0 && draft.AssetIds.Count == 0)
        {
            issues.Add(Issue("content_required", "推文正文和图片不能同时为空", "body"));
        }
        var weighted = cap.MeasureBodyLength(draft.Body, draft.Tags);
        if (cap.MaxWeightedBodyLength is { } maxWeighted && weighted > maxWeighted)
        {
            issues.Add(Issue("content_too_long", $"正文及话题合计不能超过 {maxWeighted} 个 Twitter 字符（当前 {weighted}）", "body"));
        }
        if (draft.AssetIds.Count > cap.MaxMediaCount)
        {
            issues.Add(Issue("image_count_invalid", $"Twitter 配图最多 {cap.MaxMediaCount} 张，也可以纯文字发布", "asset_ids"));
        }
        foreach (var path in draft.AssetIds)
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();
            var validExtension = cap.AllowedImageExtensions.Contains(extension);
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || !validExtension)
            {
                issues.Add(Issue("image_invalid", "图片必须是可读的本地 JPEG/PNG/WebP", "asset_ids"));
            }
            else if (new FileInfo(path).Length > cap.MaxMediaBytes)
            {
                issues.Add(Issue("image_too_large", $"单张图片不能超过 {cap.MaxMediaBytes / (1024 * 1024)} MiB", "asset_ids"));
            }
        }
        return issues;
    }

    public AdapterState InitialState(PublishDraft draft)
    {
        var text = TwitterText.BuildText(draft.Body, draft.Tags);
        var data = new JsonObject
        {
            ["draft_id"] = draft.Id,
            ["body"] = text_body(draft.Body),
            ["tags"] = new JsonArray(draft.Tags.Select(tag => (JsonNode)TwitterText.CleanTag(tag)).ToArray()),
            ["tag_index"] = 0,
            ["topic_mode"] = draft.Config["topic_mode"]?.GetValue<string>() ?? "plain",
            ["filled_body"] = text_body(draft.Body),
            ["text"] = text,
            ["assets"] = new JsonArray(draft.AssetIds.Select(path => (JsonNode)path).ToArray()),
            ["upload_index"] = 0,
            ["attempts"] = 0,
            ["editor_url"] = draft.Config["editor_url"]?.GetValue<string>() ?? HomeUrl,
        };
        if (draft.Config["account_id"]?.GetValue<string>() is { Length: > 0 } accountId)
        {
            data["account_handle"] = NormalizeHandle(accountId);
        }
        if (draft.Config["resume_state"]?.DeepClone() is { } resumeState) data["resume_state"] = resumeState;
        if (draft.Config["resume_step"]?.GetValue<string>() is { } resumeStep) data["resume_step"] = resumeStep;
        if (draft.Config["resume_required"]?.GetValue<bool>() == true) data["resume_required"] = true;
        return new AdapterState("start", data);
    }

    public string? EntryUrl(AdapterState state) => Text(state, "editor_url");

    public ObservationQuery ObservationQuery(AdapterState state) => new()
    {
        TabId = NumberNullable(state, "tab_id"),
        Selectors = SelectorSet.Value,
    };

    public AdapterDecision Next(AdapterState previous, Observation observation)
    {
        var state = BindObservation(previous, observation);
        if (GuardReason(observation) is { } guardMessage) return Human(state, guardMessage);
        var expected = Text(state, "account_handle");
        var actual = ReadAccountHandle(observation);
        if (expected.Length > 0 && actual is not null && !expected.Equals(actual, StringComparison.OrdinalIgnoreCase))
        {
            return Human(state, "发布账号已变化，已停止");
        }

        switch (state.Step)
        {
            case "start":
                if (OnEditor(state, observation)) return Act(state, "await_editor", Wait(0));
                if (SameOrigin(observation.Url, Text(state, "editor_url"))) return Act(state, "open_composer", Wait(0));
                return Act(state, "open_composer", new BrowserAction { Kind = ActionType.Navigate, Url = Text(state, "editor_url") });
            case "open_composer":
                if (Field(observation, "twitter.body") is not null) return Act(state, "await_editor", Wait(0));
                if (actual is null) return WaitOr(state, "open_composer", 1000, 180, "等待左侧导航与登录账号信息加载超时（最长约 3 分钟）");
                if (Unique(observation, "twitter.open_composer", true) is { Enabled: true } openButton)
                {
                    if (openButton.Role is not ("button" or "link")) return Human(state, "左侧发帖入口按钮身份不明确，停止点击");
                    return Act(state, "await_editor", new BrowserAction { Kind = ActionType.Click, Target = "twitter.open_composer", TimeoutMs = 60_000 });
                }
                return WaitOr(state, "open_composer", 1000, 180, "左侧发帖入口按钮加载超时（最长约 3 分钟）");
            case "await_editor":
                if (OnEditor(state, observation) && Unique(observation, "twitter.body", true) is { Enabled: true } editorField &&
                    editorField.Bounds.Width >= 100 && editorField.Bounds.Height >= 24 && actual is not null)
                {
                    if (observation.TabId is { } tabId) state.Data["tab_id"] = tabId;
                    // 慢加载下撰写框 DOM 可能先于交互就绪出现：连续两次观察就绪且间隔 1.5s 稳定后才写入。
                    var streak = Number(state, "ready_streak");
                    if (streak >= 1)
                    {
                        state.Data["ready_streak"] = 0;
                        state.Data["attempts"] = 0;
                        return Act(state, "preflight", Wait(0));
                    }
                    state.Data["ready_streak"] = streak + 1;
                    return Act(state, "await_editor", Wait(1500));
                }
                state.Data["ready_streak"] = 0;
                return WaitOr(state, "await_editor", 1000, 180, "等待 Twitter 撰写弹窗加载稳定或登录账号信息超时（最长约 3 分钟）");
            case "preflight": return Preflight(state, observation, actual);
            case "upload": return UploadDecision(state, observation);
            case "upload_settle": return UploadSettle(state, observation);
            case "body": return BodyDecision(state, observation);
            case "body_verify":
                {
                    var expectedBody = ExpectedBodyTarget(state);
                    if (SameBodyText(Field(observation, "twitter.body")?.Value, expectedBody))
                    {
                        state.Data["filled_body"] = expectedBody;
                        state.Data["tag_index"] = IsTypeaheadMode(state) ? 0UL : (ulong)Strings(state, "tags").Count;
                        return IsTypeaheadMode(state) ? ContinueAfterBody(state) : Act(state, "review", Wait(250));
                    }
                    return WaitOr(state, "body_verify", 500, 60, "正文粘贴后 30 秒内未回读到预期内容");
                }
            case "topic_start": return TopicStart(state, observation);
            case "topic_chars": return TopicChars(state, observation);
            case "topic_wait_candidates": return TopicWaitCandidates(state, observation);
            case "topic_verify": return TopicVerify(state, observation);
            case "topic_plain_verify": return TopicPlainVerify(state, observation);
            case "review": return Review(state, observation);
            case "confirm":
                {
                    var currentHandle = ReadAccountHandle(observation);
                    if (currentHandle is null || !currentHandle.Equals(Text(state, "account_handle"), StringComparison.OrdinalIgnoreCase))
                    {
                        return Human(state, "提交后发布账号无法确认或已变化");
                    }
                    var visibleSuccessCount = CountVisibleSuccessToasts(observation);
                    if (visibleSuccessCount == 0) state.Data["toast_cleared_seen"] = true;
                    var priorSuccessCount = (int)Number(state, "prior_success_toast_count");
                    var pageSuccessNow = observation.PageState.GetValueOrDefault("submission_succeeded")?.GetValue<bool>() == true;
                    var pageSuccessBefore = state.Data["prior_submission_succeeded"]?.GetValue<bool>() == true;
                    var hasNewSuccessEvidence = visibleSuccessCount > priorSuccessCount || (visibleSuccessCount > 0 && state.Data["toast_cleared_seen"]?.GetValue<bool>() == true) || (pageSuccessNow && !pageSuccessBefore);
                    return hasNewSuccessEvidence
                        ? AdapterDecision.Succeeded(AttachTweetEvidence(state, observation), "Twitter 已明确确认发布")
                        : WaitOr(state, "confirm", 1500, 120, "提交后 3 分钟内未看到 Twitter 明确的成功提示，请人工核对是否已发布");
                }
            default: throw new InvalidDataException($"未知 Twitter 步骤：{state.Step}");
        }
    }

    private static AdapterDecision Preflight(AdapterState state, Observation observation, string? actualHandle)
    {
        if (TryDismissDropdownBackdrop(state, observation) is { } dismissPreflight) return dismissPreflight;
        if (actualHandle is null) return Human(state, "无法确认当前 Twitter 登录账号");
        if (Text(state, "account_handle") is { Length: > 0 } expected && !expected.Equals(actualHandle, StringComparison.OrdinalIgnoreCase))
        {
            return Human(state, "发布账号与确认目标不一致");
        }
        state.Data["account_handle"] = actualHandle;
        if (ReadComposerAvatarHandle(observation) is { } avatarHandle && !avatarHandle.Equals(actualHandle, StringComparison.OrdinalIgnoreCase))
        {
            return Human(state, $"撰写弹窗账号 @{avatarHandle} 与当前登录账号 @{actualHandle} 不一致");
        }

        var resume = state.Data["resume_state"] as JsonObject;
        var resumeRequired = state.Data["resume_required"]?.GetValue<bool>() == true;
        // 新任务本身已由用户显式确认，不能因上次停在 confirm 就永久拒绝（否则第 2 次被拒、第 3 次又因 state 漂移放行）；
        // 也不在此直接发提交点击，而是走 upload/body/review 重新核对后由新任务提交一次。

        var uploadedCount = PreviewCount(observation);
        var assets = Strings(state, "assets");
        if (uploadedCount > assets.Count) return Human(state, "页面已有图片数量超过当前草稿");
        if (resume is not null && resume["draft_id"]?.GetValue<string>() is { Length: > 0 } prevDraftId &&
            Text(state, "draft_id") is { Length: > 0 } currentDraftId && prevDraftId != currentDraftId)
        {
            return Human(state, "上次进度属于其他草稿，拒绝跨草稿续跑");
        }
        if (uploadedCount > 0 && resumeRequired)
        {
            if (resume is null || NodeNumber(resume, "upload_index") != (ulong)uploadedCount ||
                observation.TabId is null || NodeNumberNullable(resume, "tab_id") != observation.TabId)
            {
                return Human(state, "缺少同一任务、同一浏览器标签的可靠续跑依据");
            }
        }

        var existing = Field(observation, "twitter.body")?.Value ?? "";
        var bodyOnly = Text(state, "body");
        var tags = Strings(state, "tags");
        state.Data["upload_index"] = uploadedCount;
        state.Data["attempts"] = 0;

        var resumeStep = Text(state, "resume_step");
        var resumeFilled = resume?["filled_body"]?.GetValue<string>();
        var resumeTagIndex = resume is null ? -1L : (long)NodeNumber(resume, "tag_index");
        if (IsTypeaheadMode(state) && IsTopicStep(resumeStep) && resumeFilled is { Length: > 0 } &&
            resumeTagIndex >= 0 && resumeTagIndex <= tags.Count && SameBodyText(existing, resumeFilled))
        {
            state.Data["filled_body"] = resumeFilled;
            state.Data["tag_index"] = (ulong)resumeTagIndex;
            return Act(state, "upload", Wait(0));
        }

        if (string.IsNullOrWhiteSpace(existing) || SameBodyText(existing, bodyOnly) ||
            (!IsTypeaheadMode(state) && IsOwnDraftPrefix(existing, state)))
        {
            state.Data["tag_index"] = 0UL;
            state.Data["filled_body"] = bodyOnly;
            return Act(state, "upload", Wait(0));
        }
        if (SameBodyText(existing, TwitterText.BuildText(bodyOnly, tags)))
        {
            // 页面已有完整正文和所有话题文本时，不重复添加话题。
            state.Data["tag_index"] = (ulong)tags.Count;
            state.Data["filled_body"] = existing;
            return Act(state, "upload", Wait(0));
        }
        return Human(state, "发布页面已有其他内容，未覆盖");
    }

    private static AdapterDecision UploadDecision(AdapterState state, Observation observation)
    {
        if (TryDismissDropdownBackdrop(state, observation) is { } dismissUpload) return dismissUpload;
        var index = (int)Number(state, "upload_index");
        if (PreviewCount(observation) != index) return Human(state, "图片预览数量与上传进度不符");
        var assets = Strings(state, "assets");
        if (index >= assets.Count) return Act(state, "body", Wait(0));

        var files = SafeNodes(observation, "twitter.file", false)
            .Where(node => node.Enabled && AcceptsImage(node.Attributes.GetValueOrDefault("accept"))).ToArray();
        if (files.Length != 1) return Human(state, "图片上传控件不唯一");

        var target = UploadTarget(observation, files[0]);
        if (target is null) return Human(state, "隐藏上传控件缺少唯一可见的上传按钮");

        state.Data["pending_count"] = index + 1;
        state.Data["attempts"] = 0;
        return Act(state, "upload_settle", new BrowserAction
        {
            Kind = ActionType.UploadFiles,
            Target = target,
            Paths = [assets[index]],
            TimeoutMs = 120_000,
        });
    }

    private static AdapterDecision UploadSettle(AdapterState state, Observation observation)
    {
        if (SafeNodes(observation, "twitter.upload_loading", true).Count > 0)
        {
            return WaitOr(state, "upload_settle", 500, 120, "图片上传处理超时");
        }
        var pending = (int)Number(state, "pending_count");
        var actual = PreviewCount(observation);
        if (actual == pending)
        {
            state.Data["upload_index"] = pending;
            state.Data["attempts"] = 0;
            return Act(state, "upload", Wait(250));
        }
        if (actual > pending) return Human(state, "图片数量意外增加");
        return WaitOr(state, "upload_settle", 500, 120, "上传后图片预览数量未更新");
    }

    private static AdapterDecision BodyDecision(AdapterState state, Observation observation)
    {
        if (TryDismissDropdownBackdrop(state, observation) is { } dismissBody) return dismissBody;
        var field = RequiredField(observation, "twitter.body");
        var bodyOnly = Text(state, "body");
        var current = field.Value ?? "";
        if (!IsTypeaheadMode(state))
        {
            var expectedFull = ExpectedBodyTarget(state);
            if (SameBodyText(current, expectedFull))
            {
                state.Data["filled_body"] = expectedFull;
                return Act(state, "review", Wait(250));
            }
            if (string.IsNullOrWhiteSpace(current) || SameBodyText(current, bodyOnly) || IsOwnDraftPrefix(current, state))
            {
                state.Data["filled_body"] = expectedFull;
                return Act(state, "body_verify", new BrowserAction { Kind = ActionType.PasteText, Target = "twitter.body", Text = expectedFull });
            }
            return Human(state, "正文已有其他内容，未覆盖");
        }
        var filled = state.Data["filled_body"]?.GetValue<string>() ?? bodyOnly;
        if (SameBodyText(current, filled)) return ContinueAfterBody(state);
        if (SameBodyText(current, bodyOnly))
        {
            state.Data["filled_body"] = bodyOnly;
            return ContinueAfterBody(state);
        }
        if (!string.IsNullOrWhiteSpace(current)) return Human(state, "正文已有其他内容，未覆盖");
        return Act(state, "body_verify", new BrowserAction { Kind = ActionType.PasteText, Target = "twitter.body", Text = bodyOnly });
    }

    private static AdapterDecision ContinueAfterBody(AdapterState state)
    {
        var tags = Strings(state, "tags");
        return Number(state, "tag_index") >= (ulong)tags.Count
            ? Act(state, "review", Wait(250))
            : Act(state, "topic_start", Wait(250));
    }

    private static AdapterDecision TopicStart(AdapterState state, Observation observation)
    {
        var tags = Strings(state, "tags");
        if (Number(state, "tag_index") >= (ulong)tags.Count) return Act(state, "review", Wait(300));
        var editor = RequiredField(observation, "twitter.body");
        if (!editor.Focused || !editor.CaretAtEnd)
        {
            if (Number(state, "end_click_count") == 0)
            {
                state.Data["end_click_count"] = 1UL;
                return Act(state, "topic_start", new BrowserAction { Kind = ActionType.Click, Target = "twitter.body" });
            }
            if (Number(state, "end_key_count") == 0)
            {
                state.Data["end_key_count"] = 1UL;
                return Act(state, "topic_start", new BrowserAction { Kind = ActionType.KeyPress, Key = "MoveToEnd" });
            }
            return Human(state, "无法确认正文末尾光标位置，停止添加话题");
        }
        var current = editor.Value ?? "";
        if (current.Length > 0 && !char.IsWhiteSpace(current[^1]))
        {
            if (Number(state, "sep_count") >= 2) return Human(state, "话题之间的空格分隔未写入");
            state.Data["sep_count"] = Number(state, "sep_count") + 1;
            return Act(state, "topic_start", new BrowserAction { Kind = ActionType.InsertText, Text = " " });
        }
        var tag = TwitterText.CleanTag(tags[(int)Number(state, "tag_index")]);
        var runes = tag.EnumerateRunes().Select(r => (JsonNode)r.ToString()).ToArray();
        state.Data["topic_input_base"] = current;
        state.Data["topic_runes"] = new JsonArray(runes);
        state.Data["char_index"] = 0UL;
        // 先单独输入 #，进入 topic_chars 后再逐字符输入话题名称。
        return Act(state, "topic_chars", new BrowserAction { Kind = ActionType.InsertText, Text = "#" });
    }

    private static AdapterDecision TopicChars(AdapterState state, Observation observation)
    {
        var runes = Strings(state, "topic_runes");
        var charIndex = (int)Number(state, "char_index");
        var editor = RequiredField(observation, "twitter.body");
        if (charIndex >= runes.Count) return Act(state, "topic_wait_candidates", Wait(300));

        var expectedSoFar = Text(state, "topic_input_base") + "#" + string.Concat(runes.Take(charIndex));
        if (!editor.Focused || !editor.CaretAtEnd ||
            !string.Equals(CollapseSpaces(editor.Value), CollapseSpaces(expectedSoFar), StringComparison.Ordinal))
        {
            return Human(state, "话题输入过程中正文或光标发生变化，已停止");
        }
        state.Data["char_index"] = (ulong)(charIndex + 1);
        return Act(state, "topic_chars", new BrowserAction { Kind = ActionType.InsertText, Text = runes[charIndex] });
    }

    private static AdapterDecision TopicWaitCandidates(AdapterState state, Observation observation)
    {
        var editor = RequiredField(observation, "twitter.body");
        var candidates = SafeNodes(observation, "twitter.topic_candidate", true)
            .Where(node => !string.IsNullOrWhiteSpace(node.Text))
            .OrderBy(node => node.Bounds.Y).ThenBy(node => node.Bounds.X).ToArray();
        var tag = TwitterText.CleanTag(Strings(state, "tags")[(int)Number(state, "tag_index")]);
        var expectedFull = Text(state, "topic_input_base") + "#" + tag;

        if (candidates.Length > 0)
        {
            if (!string.Equals(CollapseSpaces(editor.Value), CollapseSpaces(expectedFull), StringComparison.Ordinal))
            {
                return Human(state, "点选候选前话题输入已变化，停止点选");
            }
            var first = candidates[0];
            var target = IndexedTarget(observation, "twitter.topic_candidate", first);
            if (target is null) return Human(state, "首个话题候选缺少可操作目标索引");
            var label = FirstToken(first.Text ?? "").TrimEnd(',', '.', '，', '。', ')', '）');
            state.Data["selected_tag_token"] = label.Length > 0 ? (label.StartsWith('#') ? label : "#" + label) : "";
            return Act(state, "topic_verify", new BrowserAction { Kind = ActionType.Click, Target = target, TimeoutMs = 60_000 });
        }

        var attempts = Number(state, "attempts");
        if (attempts >= 25)
        {
            // 约 10 秒仍无候选（如全新冷门话题）：只在文本仍是原样 #tag 时补一个空格收尾，绝不删除或重试。
            if (!string.Equals(CollapseSpaces(editor.Value), CollapseSpaces(expectedFull), StringComparison.Ordinal))
            {
                return Human(state, "话题候选超时且当前输入已变化，未执行任何删除或覆盖操作");
            }
            return Act(state, "topic_plain_verify", new BrowserAction { Kind = ActionType.InsertText, Text = " " });
        }
        state.Data["attempts"] = attempts + 1;
        return Act(state, "topic_wait_candidates", Wait(400));
    }

    private static AdapterDecision TopicVerify(AdapterState state, Observation observation)
    {
        var editor = RequiredField(observation, "twitter.body");
        var normCurrent = CollapseSpaces(editor.Value);
        var normBase = CollapseSpaces(Text(state, "topic_input_base"));
        if (!normCurrent.StartsWith(normBase, StringComparison.Ordinal))
        {
            return Human(state, "点选话题候选后原正文前缀发生变化，停止操作");
        }
        var remainder = normCurrent[normBase.Length..].TrimStart();
        var token = FirstToken(remainder);
        var expectedToken = Text(state, "selected_tag_token");
        var popupOpen = SafeNodes(observation, "twitter.topic_candidate", true).Count > 0;
        var tokenMatchesLabel = expectedToken.Length == 0 || token.Equals(expectedToken, StringComparison.OrdinalIgnoreCase);
        if (token.StartsWith('#') && token.Length >= 2 && tokenMatchesLabel && !popupOpen)
        {
            return AdvanceTopic(state, editor.Value ?? "");
        }
        return WaitOr(state, "topic_verify", 400, 20, "点选话题候选后未能确认标签写入且候选弹窗未关闭");
    }

    private static AdapterDecision TopicPlainVerify(AdapterState state, Observation observation)
    {
        var editor = RequiredField(observation, "twitter.body");
        var normCurrent = CollapseSpaces(editor.Value);
        var tag = TwitterText.CleanTag(Strings(state, "tags")[(int)Number(state, "tag_index")]);
        var normExpected = CollapseSpaces(Text(state, "topic_input_base") + "#" + tag);
        var popupOpen = SafeNodes(observation, "twitter.topic_candidate", true).Count > 0;
        if (normCurrent.Equals(normExpected, StringComparison.Ordinal) && !popupOpen)
        {
            return AdvanceTopic(state, editor.Value ?? "");
        }
        return WaitOr(state, "topic_plain_verify", 400, 15, "补空格收尾后未回读到预期话题文本");
    }

    private static AdapterDecision AdvanceTopic(AdapterState state, string currentValue)
    {
        state.Data["filled_body"] = currentValue;
        state.Data["tag_index"] = Number(state, "tag_index") + 1;
        state.Data["end_click_count"] = 0UL;
        state.Data["end_key_count"] = 0UL;
        state.Data["sep_count"] = 0UL;
        state.Data["attempts"] = 0UL;
        return ContinueAfterBody(state);
    }

    private static AdapterDecision Review(AdapterState state, Observation observation)
    {
        if (!OnEditor(state, observation)) return Human(state, "撰写弹窗已关闭或离开编辑器，未提交");
        if (TryDismissDropdownBackdrop(state, observation) is { } dismissReview) return dismissReview;
        var currentHandle = ReadAccountHandle(observation);
        if (currentHandle is null || !currentHandle.Equals(Text(state, "account_handle"), StringComparison.OrdinalIgnoreCase))
        {
            return Human(state, "提交前发布账号无法确认或已变化");
        }
        if (ReadComposerAvatarHandle(observation) is { } avatarHandle &&
            !avatarHandle.Equals(Text(state, "account_handle"), StringComparison.OrdinalIgnoreCase))
        {
            return Human(state, "撰写弹窗所属账号与发布目标不一致，已停止提交");
        }
        if (Uploading(state, observation)) return WaitOr(state, "review", 500, 120, "图片处理超过 60 秒仍未完成，暂不能提交");

        var body = RequiredReadback(observation, "twitter.body").Value ?? "";
        var expectedBody = state.Data["filled_body"]?.GetValue<string>() ?? Text(state, "body");
        if (!SameBodyText(body, expectedBody)) return Human(state, "提交前正文与填写结果不符");
        if (TwitterText.WeightedLength(expectedBody) > TwitterText.MaxWeightedLength) return Human(state, "提交前正文超过 280 字符限制");
        if (IsTypeaheadMode(state) && SafeNodes(observation, "twitter.topic_candidate", true).Count > 0)
        {
            return WaitOr(state, "review", 500, 20, "话题候选弹窗未关闭，暂不提交");
        }
        if (PreviewCount(observation) != Strings(state, "assets").Count) return Human(state, "提交前图片数量不符");

        var post = Unique(observation, "twitter.post", true);
        if (post is null)
        {
            return WaitOr(state, "review", 1000, 60, "Twitter 发帖按钮超过 60 秒仍不可用或数量不唯一");
        }
        if (post.Role != "button" || string.IsNullOrWhiteSpace(post.Text))
        {
            return Human(state, "发帖按钮身份不明确，停止提交");
        }
        state.Data["prior_success_toast_count"] = CountVisibleSuccessToasts(observation);
        state.Data["prior_submission_succeeded"] = observation.PageState.GetValueOrDefault("submission_succeeded")?.GetValue<bool>() == true;
        return Act(state, "confirm", new BrowserAction { Kind = ActionType.Click, Target = "twitter.post", Committing = true });
    }

    private static int CountVisibleSuccessToasts(Observation observation) =>
        SafeNodes(observation, "twitter.toast", true).Count(node => IsSuccessText(node.Text));

    private static bool Uploading(AdapterState state, Observation observation) =>
        SafeNodes(observation, "twitter.upload_loading", true).Count > 0;

    private static AdapterState AttachTweetEvidence(AdapterState state, Observation observation)
    {
        var accountHandle = state.Data["account_handle"]?.GetValue<string>() ?? "";
        var toastCandidates = new List<string>();
        var ownCandidates = new List<string>();
        if (!string.IsNullOrEmpty(observation.Url) && accountHandle.Length > 0 && observation.Url.Contains($"/{accountHandle}/status/", StringComparison.OrdinalIgnoreCase))
            ownCandidates.Add(observation.Url);
        foreach (var element in observation.Elements)
        {
            if (!element.Attributes.TryGetValue("href", out var href) || string.IsNullOrWhiteSpace(href)) continue;
            if (element.Key.Contains("toast", StringComparison.OrdinalIgnoreCase)) toastCandidates.Add(href);
            else if (accountHandle.Length > 0 && href.Contains($"/{accountHandle}/status/", StringComparison.OrdinalIgnoreCase)) ownCandidates.Add(href);
        }
        var candidates = toastCandidates.Concat(ownCandidates).ToList();
        var pattern = new Regex(@"(?:https?://(?:www\.)?(?:x|twitter)\.com)?/([A-Za-z0-9_]{1,15})/status/(\d{5,25})", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50));
        foreach (var candidate in candidates)
        {
            if (candidate.Contains("/likes", StringComparison.OrdinalIgnoreCase) || candidate.Contains("/retweets", StringComparison.OrdinalIgnoreCase) || candidate.Contains("/quotes", StringComparison.OrdinalIgnoreCase)) continue;
            var match = pattern.Match(candidate);
            if (!match.Success) continue;
            var handle = match.Groups[1].Value;
            var tweetId = match.Groups[2].Value;
            state.Data["published_id"] = tweetId;
            state.Data["published_url"] = $"https://x.com/{handle}/status/{tweetId}";
            return state;
        }
        return state;
    }

    private static string? ReadAccountHandle(Observation observation)
    {
        var link = UniqueOrNull(observation, "twitter.profile_link", true);
        var href = link?.Attributes.GetValueOrDefault("href");
        if (string.IsNullOrWhiteSpace(href)) return null;
        var path = Uri.TryCreate(href, UriKind.Absolute, out var absolute)
            ? absolute.AbsolutePath
            : href.Split('?', '#')[0];
        var firstSegment = path.Trim('/').Split('/')[0];
        if (!HandlePattern().IsMatch(firstSegment)) return null;
        var handle = firstSegment.ToLowerInvariant();
        return ReservedPaths.Contains(handle) ? null : handle;
    }

    private static string NormalizeHandle(string handle) => handle.Trim().TrimStart('@').ToLowerInvariant();

    private static string? ReadComposerAvatarHandle(Observation observation)
    {
        const string prefix = "UserAvatar-Container-";
        foreach (var node in SafeNodes(observation, "twitter.composer_avatar", false))
        {
            var raw = node.Attributes.GetValueOrDefault("data-testid");
            if (raw is not null && raw.StartsWith(prefix, StringComparison.Ordinal) && HandlePattern().IsMatch(raw[prefix.Length..]))
            {
                return raw[prefix.Length..].ToLowerInvariant();
            }
        }
        return null;
    }

    private static readonly HashSet<string> ReservedPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "home", "explore", "notifications", "messages", "i", "search", "compose", "settings", "login", "signup",
    };

    private static string? GuardReason(Observation observation)
    {
        // 只依据随 ObservationQuery 下发的 selectors.json 查询快照（由 content.js 按请求选择器实时生成），
        // 不读 page_state.dialog_text / challenge / error —— 这些字段由页面内旧版 content.js 计算，
        // 在 SPA 切换（点 Post 不重载文档）的已打开标签里可能仍是历史版本脚本。
        if (IsLoginUrl(observation.Url)) return $"页面跳转到登录页（{Snippet(observation.Url)}），请在 Chrome 登录 Twitter 后重试";

        var nonEmptyModals = SafeNodes(observation, "twitter.guard_dialog", true)
            .Where(node => !string.IsNullOrWhiteSpace(node.Text)).ToArray();
        if (nonEmptyModals.Length > 0)
        {
            var text = nonEmptyModals[0].Text ?? "";
            return ChallengePattern().IsMatch(text)
                ? $"页面出现安全验证或验证码挑战：{Snippet(text)}，请人工完成验证后重试"
                : $"页面出现非撰写弹窗的对话框：{Snippet(text)}，已停止";
        }

        var errors = SafeNodes(observation, "twitter.guard_error", true)
            .Where(node => !string.IsNullOrWhiteSpace(node.Text) && !IsSuccessText(node.Text)).ToArray();
        if (errors.Length > 0)
        {
            return $"页面出现可见错误提示：{Snippet(errors[0].Text)}，已停止";
        }

        if (SafeNodes(observation, "twitter.guard", true) is { Count: > 0 } guards)
        {
            var text = guards[0].Text ?? "";
            return ChallengePattern().IsMatch(text)
                ? $"页面出现安全验证或验证码挑战：{Snippet(text)}，请人工完成验证后重试"
                : $"页面出现登录或验证入口元素：{Snippet(text)}，已停止";
        }
        return null;
    }

    private static string Snippet(string? value)
    {
        var singleLine = string.Join(' ', (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return singleLine.Length <= 80 ? singleLine : singleLine[..80] + "…";
    }

    private static bool IsLoginUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.AbsolutePath.StartsWith("/login", StringComparison.OrdinalIgnoreCase) ||
         uri.AbsolutePath.Contains("/flow/login", StringComparison.OrdinalIgnoreCase));

    private static bool IsSuccessText(string? text) => !string.IsNullOrWhiteSpace(text) &&
        (text.Contains("was sent", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("tweet sent", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("已发送", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("发布成功", StringComparison.OrdinalIgnoreCase));

    private static bool OnEditor(AdapterState state, Observation observation)
    {
        // 撰写框选择器 scoped 在 [role="dialog"] 内：同源且弹窗内撰写框可见即代表撰写弹窗已打开（无论 URL 是 /home 还是 /compose/post）。
        return SameOrigin(observation.Url, Text(state, "editor_url")) && Unique(observation, "twitter.body", true) is not null;
    }

    private static bool SameOrigin(string url, string entryUrl)
    {
        if (!Uri.TryCreate(entryUrl, UriKind.Absolute, out var editor) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var current)) return false;
        return string.Equals(current.Scheme, editor.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(current.Host, editor.Host, StringComparison.OrdinalIgnoreCase) &&
            current.Port == editor.Port;
    }

    private static string? UploadTarget(Observation observation, ElementSnapshot file)
    {
        // 优先点击用户可见的上传按钮：X 的 fileInput 常是透明 1-2px 隐藏框，直接点会被 hit-test 拦下或行为异常。
        var surfaces = SafeNodes(observation, "twitter.upload_surface", true);
        if (file.Attributes.GetValueOrDefault("id") is { Length: > 0 } id)
        {
            var labels = surfaces.Where(surface => surface.Attributes.GetValueOrDefault("for") == id).ToArray();
            if (labels.Length == 1) return IndexedTarget(observation, "twitter.upload_surface", labels[0]);
        }
        if (surfaces.Count == 1) return IndexedTarget(observation, "twitter.upload_surface", surfaces[0]);
        var buttons = surfaces.Where(surface => surface.Attributes.GetValueOrDefault("data-testid") == "toolBarAttachmentButton").ToArray();
        if (buttons.Length == 1) return IndexedTarget(observation, "twitter.upload_surface", buttons[0]);
        if (surfaces.Count > 1) return null;
        if (file.Visible && file.Bounds.Width >= 20 && file.Bounds.Height >= 20) return IndexedTarget(observation, "twitter.file", file);
        return null;
    }

    private static string? IndexedTarget(Observation observation, string key, ElementSnapshot target)
    {
        for (var index = 0; index < observation.Elements.Count; index++)
        {
            if (observation.Elements[index] == target) return $"{key}#{index}";
        }
        return null;
    }

    private static bool AcceptsImage(string? accept) => accept is not null && accept.Split(',').Any(part =>
    {
        var value = part.Trim().ToLowerInvariant();
        return value.StartsWith("image/", StringComparison.Ordinal) || value is ".jpg" or ".jpeg" or ".png" or ".webp";
    });

    private static AdapterState BindObservation(AdapterState previous, Observation observation)
    {
        var state = previous.DeepCopy();
        // 首次观察即锁定 tab_id，慢加载期间即使用户切走 Chrome 活动标签也不会观察错页面；非初始步骤仍跟随当前观察标签。
        if (observation.TabId is { } tabId && (state.Data["tab_id"] is null || state.Step is not ("start" or "await_editor")))
        {
            state.Data["tab_id"] = tabId;
        }
        return state;
    }

    private static ElementSnapshot RequiredField(Observation observation, string key) => Field(observation, key) ?? throw new InvalidDataException($"缺少必需页面元素：{key}");
    private static ElementSnapshot RequiredReadback(Observation observation, string key) => UniqueOrThrow(observation, key, false) ?? throw new InvalidDataException($"缺少必需页面元素：{key}");
    private static ElementSnapshot? Field(Observation observation, string key) => UniqueOrNull(observation, key, true);
    private static ElementSnapshot? UniqueOrNull(Observation observation, string key, bool visible)
    {
        var nodes = SafeNodes(observation, key, visible);
        return nodes.Count > 1 ? throw new InvalidDataException($"页面元素不唯一：{key}") : nodes.FirstOrDefault();
    }
    private static ElementSnapshot? UniqueOrThrow(Observation observation, string key, bool visible) => UniqueOrNull(observation, key, visible);
    private static ElementSnapshot? Unique(Observation observation, string key, bool visible) => UniqueOrNull(observation, key, visible);

    private static IReadOnlyList<ElementSnapshot> SafeNodes(Observation observation, string key, bool visible) =>
        observation.Elements.Where(node => node.Key == key && node.Safe && node.Enabled && (!visible || node.Visible)).ToArray();

    // 上传进度按编辑器中的预览节点总数计算，滚出视口不代表图片消失。
    private static int PreviewCount(Observation observation) => SafeNodes(observation, "twitter.preview", false).Count;

    private static AdapterDecision WaitOr(AdapterState state, string step, ulong durationMs, ulong maxAttempts, string timeoutMessage)
    {
        var attempts = Number(state, "attempts");
        if (attempts >= maxAttempts) return Human(state, timeoutMessage);
        state.Data["attempts"] = attempts + 1;
        return Act(state, step, Wait(durationMs));
    }

    private static AdapterDecision Act(AdapterState previous, string step, BrowserAction action)
    {
        var state = previous.DeepCopy();
        if (state.Step != step)
        {
            state.Data["attempts"] = 0;
            state = state with { Step = step };
        }
        return AdapterDecision.Act(state, action);
    }

    private static string text_body(string? body) => (body ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Trim();

    private static bool IsTypeaheadMode(AdapterState state) => state.Data["topic_mode"]?.GetValue<string>() == "typeahead";

    // X 的补全下拉框（[role="listbox"]）旁边常挂一块覆盖全屏的透明点击捕获层（inset:0 背景板），
    // 它盖住 Post/正文/上传按钮导致 elementFromPoint 命中检查失败。点击其左侧空白区域关闭后再观察复核。
    private static AdapterDecision? TryDismissDropdownBackdrop(AdapterState state, Observation observation)
    {
        var window = observation.Window;
        var backdrops = SafeNodes(observation, "twitter.dropdown_backdrop", true).Where(node =>
        {
            if (window is null || window.InnerWidth <= 0 || window.InnerHeight <= 0) return false;
            return node.Bounds.Width >= window.InnerWidth * 0.85 && node.Bounds.Height >= window.InnerHeight * 0.85;
        }).ToArray();
        if (backdrops.Length == 0) return null;

        var count = Number(state, "dropdown_dismiss_count");
        if (count >= 6) return Human(state, "补全下拉浮层多次点击空白区域后仍未关闭，请人工点击空白处关闭浮层后重试");
        var target = IndexedTarget(observation, "twitter.dropdown_backdrop", backdrops[0]);
        if (target is null) return Human(state, "补全浮层背景板缺少可操作目标索引");
        state.Data["dropdown_dismiss_count"] = count + 1;
        // 用户实测 Esc 关不掉该补全层，点击背景板空白区域才会触发其“点击外部关闭”。点击背景板本身是非提交动作。
        return Act(state, state.Step, new BrowserAction { Kind = ActionType.Click, Target = target, TimeoutMs = 60_000 });
    }

    private static string ExpectedBodyTarget(AdapterState state) =>
        IsTypeaheadMode(state) ? Text(state, "body") : TwitterText.BuildText(Text(state, "body"), Strings(state, "tags"));

    // 判断页面文字是否为「纯纯正文 + 仅 # 标签 token」：用于识别上次弹窗输入中断留下的 #mac 等残留，
    // 已证明标签前的正文与本草稿纯正文完全一致时才允许一次性重写为完整目标文本。
    private static bool IsOwnDraftPrefix(string current, AdapterState state)
    {
        var normCurrent = CollapseSpaces(current);
        var normBody = CollapseSpaces(Text(state, "body"));
        if (!normCurrent.StartsWith(normBody, StringComparison.Ordinal)) return false;
        var tail = normCurrent[normBody.Length..].Trim();
        if (tail.Length == 0) return true;
        var tokens = tail.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return tokens.All(t => t.StartsWith('#') && t.Length > 1 && t.IndexOfAny(['#', '\n', '\r']) < 0);
    }
    private static bool IsTopicStep(string step) => step.StartsWith("topic_", StringComparison.Ordinal);
    private static string FirstToken(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";

    private static string CollapseSpaces(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new System.Text.StringBuilder(value.Length);
        var inWs = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || ch is '\u00A0' or '\uFEFF')
            {
                if (!inWs && sb.Length > 0) { sb.Append(' '); inWs = true; }
            }
            else { sb.Append(ch); inWs = false; }
        }
        return sb.ToString().TrimEnd();
    }
    private static IReadOnlyList<string> Strings(AdapterState state, string key) => state.Data[key]?.AsArray().Select(node => node?.GetValue<string>() ?? "").ToArray() ?? [];
    private static bool SameBodyText(string? actual, string? expected) =>
        NormalizeBodyWhitespace(actual) == NormalizeBodyWhitespace(expected);

    // Draft.js/旧版 content.js 回读会在空段落（<br> 块）多出换行：只折叠连续空白字符数量差异，
    // 每个非空白字符（含 emoji、话题、文字之间的分隔）仍逐一精确比对，不放宽内容一致性。
    private static string NormalizeBodyWhitespace(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new System.Text.StringBuilder(value.Length);
        var inWhitespace = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || ch is '\u00A0' or '\uFEFF')
            {
                if (!inWhitespace && sb.Length > 0)
                {
                    sb.Append(' ');
                    inWhitespace = true;
                }
            }
            else
            {
                sb.Append(ch);
                inWhitespace = false;
            }
        }
        return sb.ToString().TrimEnd();
    }
    private static AdapterDecision Human(AdapterState state, string reason) => AdapterDecision.NeedsHuman(state, reason);
    private static BrowserAction Wait(ulong durationMs) => new() { Kind = ActionType.Wait, DurationMs = durationMs };
    private static ulong Number(AdapterState state, string key) => ulong.TryParse(state.Data[key]?.ToJsonString(), out var value) ? value : 0;
    private static ulong? NumberNullable(AdapterState state, string key) => ulong.TryParse(state.Data[key]?.ToJsonString(), out var value) ? value : null;
    private static ulong NodeNumber(JsonObject data, string key) => ulong.TryParse(data[key]?.ToJsonString(), out var value) ? value : 0;
    private static ulong? NodeNumberNullable(JsonObject data, string key) => ulong.TryParse(data[key]?.ToJsonString(), out var value) ? value : null;
    private static string Text(AdapterState state, string key) => state.Data[key]?.GetValue<string>() ?? "";
    private static ValidationIssue Issue(string code, string message, string field) => new(code, message, field);

    private static IReadOnlyList<SelectorQuery> LoadSelectors()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Moko.Publishing.Twitter.selectors.json")
            ?? throw new InvalidDataException("缺少 Twitter selectors 资源");
        return JsonSerializer.Deserialize<List<SelectorQuery>>(stream, MokoJson.Options) ?? [];
    }

    [GeneratedRegex(@"^[A-Za-z0-9_]{1,15}$")]
    private static partial Regex HandlePattern();

    [GeneratedRegex("验证码|安全验证|captcha|verify your|unusual activity", RegexOptions.IgnoreCase)]
    private static partial Regex ChallengePattern();
}
