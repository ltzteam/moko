using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Publishing;

namespace Moko.Publishing.Xiaohongshu;

/// <summary>小红书图文发布的纯状态机。所有浏览器与 OS 副作用都由 Runner/Executor 执行。</summary>
public sealed class XiaohongshuAdapter : IPlatformAdapter
{
    public const string EditorUrl = "https://creator.xiaohongshu.com/publish/publish?source=official&target=image";
    private static readonly string[] StorageKeys = ["USER_INFO_FOR_BIZ", "USER_INFO", "snsWebPublishCurrentUser"];
    private static readonly Lazy<IReadOnlyList<SelectorQuery>> SelectorSet = new(LoadSelectors);

    public PlatformDescriptor Descriptor { get; } = new(
        "xiaohongshu",
        "小红书图文",
        "1.0.0-dotnet",
        NativeFrames.ProtocolVersion,
        ["image_text", "ordered_upload", "readback", "human_takeover"]);

    public IReadOnlyList<ValidationIssue> Validate(PublishDraft draft)
    {
        var issues = new List<ValidationIssue>();
        var title = draft.Title?.Trim() ?? "";
        if (title.Length == 0) issues.Add(Issue("title_required", "标题不能为空", "title"));
        else if (title.Length > 20) issues.Add(Issue("title_too_long", "标题最多 20 个 UTF-16 码元", "title"));
        if (draft.Tags.Count > 10) issues.Add(Issue("too_many_topics", "话题最多 10 个", "tags"));
        var length = draft.Body.Length;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in draft.Tags)
        {
            var tag = raw.Trim().TrimStart('#').Trim();
            if (tag.Length == 0 || tag.IndexOfAny(['\r', '\n']) >= 0 || !seen.Add(tag)) issues.Add(Issue("topic_invalid", "话题不能为空、重复或包含换行", "tags"));
            length += $" #{tag}".Length;
        }
        if (string.IsNullOrWhiteSpace(draft.Body) || length > 1000) issues.Add(Issue("content_length_invalid", "正文及话题合计需在 1-1000 字以内", "body"));
        if (draft.AssetIds.Count is < 1 or > 18) issues.Add(Issue("image_count_invalid", "图片需要 1-18 张", "asset_ids"));
        foreach (var path in draft.AssetIds)
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();
            var validExtension = extension is ".jpg" or ".jpeg" or ".png" or ".webp";
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || !validExtension)
            {
                issues.Add(Issue("image_invalid", "图片必须是可读的本地 JPEG/PNG/WebP", "asset_ids"));
            }
            else if (new FileInfo(path).Length > 10 * 1024 * 1024)
            {
                issues.Add(Issue("image_too_large", "单张图片不能超过 10 MiB", "asset_ids"));
            }
        }
        return issues;
    }

    public AdapterState InitialState(PublishDraft draft)
    {
        var data = new JsonObject
        {
            ["title"] = draft.Title,
            ["body"] = draft.Body,
            ["filled_body"] = draft.Body,
            ["tags"] = new JsonArray(draft.Tags.Select(tag => (JsonNode)tag).ToArray()),
            ["tag_index"] = 0,
            ["assets"] = new JsonArray(draft.AssetIds.Select(path => (JsonNode)path).ToArray()),
            ["upload_index"] = 0,
            ["topic_count"] = 0,
            ["attempts"] = 0,
            ["editor_url"] = draft.Config["editor_url"]?.GetValue<string>() ?? EditorUrl,
        };
        if (draft.Config["account_id"]?.GetValue<string>() is { } accountId)
        {
            data["account"] = new JsonObject
            {
                ["user_id"] = accountId,
                ["red_id"] = draft.Config["red_id"]?.GetValue<string>() ?? accountId,
            };
        }
        return new AdapterState("start", data);
    }

    public string? EntryUrl(AdapterState state) => Text(state, "editor_url");

    public ObservationQuery ObservationQuery(AdapterState state) => new()
    {
        TabId = NumberNullable(state, "tab_id"),
        Selectors = SelectorSet.Value,
        StorageKeys = StorageKeys,
    };

    public AdapterDecision Next(AdapterState previous, Observation observation)
    {
        var state = BindObservation(previous, observation);
        if (GuardPresent(observation)) return Human(state, "页面需要登录或验证，已停止");
        var expected = ExpectedAccount(state);
        var actual = ReadStoredAccount(observation);
        if (expected is not null && actual is not null && actual != expected) return Human(state, "发布账号已变化，已停止");
        if (actual is not null) state.Data["account"] = JsonSerializer.SerializeToNode(actual, MokoJson.Options);

        switch (state.Step)
        {
            case "start":
                return OnEditor(state, observation)
                    ? WaitOr(state, "await_editor", 0, 1)
                    : Act(state, "await_editor", new BrowserAction { Kind = ActionType.Navigate, Url = Text(state, "editor_url") });
            case "await_editor":
                if (OnEditor(state, observation) && UploadReady(observation) && actual is not null)
                {
                    if (observation.TabId is { } tabId) state.Data["tab_id"] = tabId;
                    return Act(state, "preflight", Wait(0));
                }
                return WaitOr(state, "await_editor", 750, 120);
            case "preflight":
                if (expected is null) return Human(state, "创作者账号信息未就绪");
                var existingTitle = Field(observation, "xhs.title")?.Value ?? "";
                var existingBody = Field(observation, "xhs.body")?.Value ?? "";
                if (!string.IsNullOrWhiteSpace(existingTitle) || !string.IsNullOrWhiteSpace(existingBody) || Count(observation, "xhs.preview") != 0)
                {
                    return Human(state, "发布页面已有草稿，未覆盖");
                }
                return UploadDecision(state, observation);
            case "upload": return UploadDecision(state, observation);
            case "upload_settle": return UploadSettle(state, observation);
            case "guide": return GuideDecision(state, observation);
            case "guide_wait":
                return Unique(observation, "xhs.guide", true) is not null ? WaitOr(state, "guide_wait", 250, 20) : TitleDecision(state, observation);
            case "title": return TitleDecision(state, observation);
            case "title_verify":
                return Normalize(Field(observation, "xhs.title")?.Value) == Normalize(Text(state, "title"))
                    ? BodyDecision(state, observation)
                    : WaitOr(state, "title_verify", 250, 20);
            case "body": return BodyDecision(state, observation);
            case "body_verify":
                return Normalize(Field(observation, "xhs.body")?.Value) == Normalize(Text(state, "body"))
                    ? AfterBody(state, observation)
                    : WaitOr(state, "body_verify", 250, 20);
            case "topic_start": return TopicStart(state, observation);
            case "topic_input":
                var editor = RequiredField(observation, "xhs.body");
                if (!editor.Focused || !editor.CaretAtEnd) return Human(state, "话题输入焦点或光标不在正文末尾");
                return Act(state, "topic_candidates", new BrowserAction { Kind = ActionType.InsertText, Text = $"#{CurrentTag(state)}" });
            case "topic_candidates": return TopicCandidates(state, observation);
            case "topic_hover":
                return TopicCandidate(observation, CurrentTag(state)) is not null
                    ? Act(state, "topic_verify", new BrowserAction { Kind = ActionType.Click, Target = "xhs.topic_candidate" })
                    : Human(state, "话题候选已变化，停止选择");
            case "topic_verify": return TopicVerify(state, observation);
            case "topic_plain_verify": return TopicPlainVerify(state, observation);
            case "review": return Review(state, observation);
            case "confirm":
                var successPath = observation.Url.Contains("/publish/success", StringComparison.Ordinal) || observation.Url.Contains("/publish/publish-success", StringComparison.Ordinal);
                var successText = Unique(observation, "xhs.success", true)?.Text ?? "";
                return successPath || successText.Contains("发布成功", StringComparison.Ordinal) || successText.Contains("定时发布设置成功", StringComparison.Ordinal)
                    ? AdapterDecision.Succeeded(state, "小红书已明确确认提交")
                    : WaitOr(state, "confirm", 1000, 90);
            default: throw new InvalidDataException($"未知小红书步骤：{state.Step}");
        }
    }

    /// <summary>供只读发布预检使用，不执行导航或输入。</summary>
    public static PublishTargetIdentity? ReadAccount(Observation observation) => ReadStoredAccount(observation) is { } account
        ? new PublishTargetIdentity(account.UserId, account.RedId)
        : null;

    private static AdapterDecision UploadDecision(AdapterState state, Observation observation)
    {
        var index = (int)Number(state, "upload_index");
        if (Count(observation, "xhs.preview") != index) return Human(state, "图片预览数量与上传进度不符");
        var assets = Strings(state, "assets");
        if (index >= assets.Count) return Act(state, "guide", Wait(0));
        var files = SafeNodes(observation, "xhs.file", false).Where(node => node.Enabled && AcceptsImage(node.Attributes.GetValueOrDefault("accept"))).ToArray();
        ElementSnapshot selected;
        if (index == 0)
        {
            if (files.Length != 1) return Human(state, "首张图片上传控件不唯一");
            selected = files[0];
        }
        else
        {
            var multiple = files.Where(file => file.Multiple == true).ToArray();
            if (multiple.Length == 1) selected = multiple[0];
            else if (files.Length == 1) selected = files[0];
            else return Human(state, "追加图片上传控件不唯一");
        }
        var target = UploadTarget(observation, selected);
        if (target is null) return Human(state, "隐藏上传控件缺少唯一可见上传区域");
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
        var pending = (int)Number(state, "pending_count");
        var actual = Count(observation, "xhs.preview");
        if (actual == pending)
        {
            state.Data["upload_index"] = pending;
            state.Data["attempts"] = 0;
            return Act(state, "upload", Wait(250));
        }
        if (actual > pending) return Human(state, "图片数量意外增加");
        return WaitOr(state, "upload_settle", 500, 120);
    }

    private static AdapterDecision GuideDecision(AdapterState state, Observation observation)
    {
        if (Unique(observation, "xhs.guide", true) is { } guide)
        {
            var text = guide.Text ?? "";
            if (!text.Contains("图片可以编辑啦", StringComparison.Ordinal) || !text.Contains("我知道了", StringComparison.Ordinal)) return Human(state, "图片编辑引导内容不符，未关闭");
            return Act(state, "guide_wait", new BrowserAction { Kind = ActionType.Click, Target = "xhs.guide_button" });
        }
        return TitleDecision(state, observation);
    }

    private static AdapterDecision TitleDecision(AdapterState state, Observation observation)
    {
        var field = RequiredField(observation, "xhs.title");
        var expected = Text(state, "title");
        var current = field.Value ?? "";
        if (!string.IsNullOrWhiteSpace(current) && Normalize(current) != Normalize(expected)) return Human(state, "标题已有其他内容，未覆盖");
        if (Normalize(current) == Normalize(expected)) return BodyDecision(state, observation);
        return Act(state, "title_verify", new BrowserAction { Kind = ActionType.PasteText, Target = "xhs.title", Text = expected });
    }

    private static AdapterDecision BodyDecision(AdapterState state, Observation observation)
    {
        var field = RequiredField(observation, "xhs.body");
        var expected = Text(state, "body");
        var current = field.Value ?? "";
        if (!string.IsNullOrWhiteSpace(current) && Normalize(current) != Normalize(expected)) return Human(state, "正文已有其他内容，未覆盖");
        if (Normalize(current) == Normalize(expected)) return AfterBody(state, observation);
        return Act(state, "body_verify", new BrowserAction { Kind = ActionType.PasteText, Target = "xhs.body", Text = expected });
    }

    private static AdapterDecision AfterBody(AdapterState state, Observation observation)
    {
        if (Field(observation, "xhs.body") is { } field) state.Data["filled_body"] = field.Value ?? "";
        state.Data["topic_count"] = Count(observation, "xhs.topic_node");
        if (Number(state, "tag_index") >= (ulong)Strings(state, "tags").Count) return Act(state, "review", Wait(0));
        state.Data["enter_count"] = 0;
        return Act(state, "topic_start", Wait(0));
    }

    private static AdapterDecision TopicStart(AdapterState state, Observation observation)
    {
        var editor = RequiredField(observation, "xhs.body");
        if (!editor.Focused) return Act(state, "topic_start", new BrowserAction { Kind = ActionType.Click, Target = "xhs.body" });
        if (!editor.CaretAtEnd)
        {
            if (Number(state, "arrow_count") >= 20) return Human(state, "无法确认正文末尾光标");
            state.Data["arrow_count"] = Number(state, "arrow_count") + 1;
            return Act(state, "topic_start", new BrowserAction { Kind = ActionType.KeyPress, Key = "ArrowDown" });
        }
        if (Number(state, "enter_count") < 2)
        {
            state.Data["enter_count"] = Number(state, "enter_count") + 1;
            return Act(state, "topic_start", new BrowserAction { Kind = ActionType.KeyPress, Key = "Enter" });
        }
        return Act(state, "topic_input", Wait(0));
    }

    private static AdapterDecision TopicCandidates(AdapterState state, Observation observation)
    {
        if (TopicCandidate(observation, CurrentTag(state)) is not null)
        {
            return Act(state, "topic_hover", new BrowserAction { Kind = ActionType.Hover, Target = "xhs.topic_candidate", DurationMs = 2500 });
        }
        if (Number(state, "attempts") < 20) return WaitOr(state, "topic_candidates", 250, 20);
        return Act(state, "topic_plain_verify", new BrowserAction { Kind = ActionType.InsertText, Text = " " });
    }

    private static AdapterDecision TopicVerify(AdapterState state, Observation observation)
    {
        var previous = (int)Number(state, "topic_count");
        var nodes = SafeNodes(observation, "xhs.topic_node", false);
        if (nodes.Count == previous + 1)
        {
            var data = nodes[previous].Attributes.GetValueOrDefault("data-topic");
            string? name = null;
            try { name = data is null ? null : JsonNode.Parse(data)?["name"]?.GetValue<string>(); } catch { }
            if (!string.Equals(name, CurrentTag(state), StringComparison.OrdinalIgnoreCase)) return Human(state, "插入的话题与请求不符");
            return AdvanceTopic(state, observation, nodes.Count);
        }
        if (nodes.Count > previous + 1) return Human(state, "话题节点数量异常");
        return WaitOr(state, "topic_verify", 250, 20);
    }

    private static AdapterDecision TopicPlainVerify(AdapterState state, Observation observation)
    {
        var field = RequiredField(observation, "xhs.body");
        var expected = $"#{CurrentTag(state)} ";
        if (!(field.Value ?? "").EndsWith(expected, StringComparison.Ordinal) || Count(observation, "xhs.topic_node") != (int)Number(state, "topic_count"))
        {
            return Human(state, "纯文本话题写入结果不符");
        }
        return AdvanceTopic(state, observation, Count(observation, "xhs.topic_node"));
    }

    private static AdapterDecision AdvanceTopic(AdapterState state, Observation observation, int topicCount)
    {
        state.Data["tag_index"] = Number(state, "tag_index") + 1;
        state.Data["topic_count"] = topicCount;
        state.Data["enter_count"] = 0;
        state.Data["arrow_count"] = 0;
        state.Data["attempts"] = 0;
        if (Field(observation, "xhs.body") is { } field) state.Data["filled_body"] = field.Value ?? "";
        return Number(state, "tag_index") >= (ulong)Strings(state, "tags").Count
            ? Act(state, "review", Wait(0))
            : Act(state, "topic_start", Wait(0));
    }

    private static AdapterDecision Review(AdapterState state, Observation observation)
    {
        if (!OnEditor(state, observation)) return Human(state, "页面已离开发布编辑器");
        var expected = ExpectedAccount(state);
        if (expected is not null && ReadStoredAccount(observation) != expected) return Human(state, "提交前发布账号无法确认或已变化");
        var title = RequiredField(observation, "xhs.title").Value ?? "";
        var body = RequiredField(observation, "xhs.body").Value ?? "";
        if (Normalize(title) != Normalize(Text(state, "title")) || Normalize(body) != Normalize(Text(state, "filled_body"))) return Human(state, "提交前标题或正文与填写结果不符");
        if (Count(observation, "xhs.preview") != Strings(state, "assets").Count) return Human(state, "提交前图片数量不符");
        if (Unique(observation, "xhs.title_hint", true) is not null || Unique(observation, "xhs.content_hint", true) is not null) return Human(state, "页面显示标题或正文长度错误");
        if (Unique(observation, "xhs.publish", true) is null)
        {
            if (Unique(observation, "xhs.publish", false) is not null && Number(state, "attempts") < 8)
            {
                state.Data["attempts"] = Number(state, "attempts") + 1;
                return Act(state, "review", new BrowserAction { Kind = ActionType.Scroll, DeltaY = 400 });
            }
            return Human(state, "没有唯一可用的发布按钮");
        }
        return Act(state, "confirm", new BrowserAction { Kind = ActionType.Click, Target = "xhs.publish", Committing = true });
    }

    private static AdapterState BindObservation(AdapterState previous, Observation observation)
    {
        var state = previous.DeepCopy();
        if (state.Step is not ("start" or "await_editor") && observation.TabId is { } tabId) state.Data["tab_id"] = tabId;
        return state;
    }

    private static ElementSnapshot? TopicCandidate(Observation observation, string tag)
    {
        var candidates = SafeNodes(observation, "xhs.topic_candidate", true)
            .Where(node => CandidateName(node.Text ?? "").Equals(tag, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (candidates.Length > 1) throw new InvalidDataException("同名话题候选不唯一");
        return candidates.FirstOrDefault();
    }

    /// <summary>候选项首行是话题名，第二行是浏览量或「新建话题」等说明。</summary>
    private static string CandidateName(string text)
    {
        var firstLine = text.Split('\n', StringSplitOptions.None)[0];
        return firstLine.Trim().TrimStart('#').Trim();
    }

    private static string CurrentTag(AdapterState state) => Strings(state, "tags").ElementAtOrDefault((int)Number(state, "tag_index"))?.Trim().TrimStart('#').Trim() ?? "";

    private static IReadOnlyList<string> Strings(AdapterState state, string key) => state.Data[key]?.AsArray().Select(node => node?.GetValue<string>() ?? "").ToArray() ?? [];

    private static bool UploadReady(Observation observation) => SafeNodes(observation, "xhs.file", false).Count > 0;
    private static bool OnEditor(AdapterState state, Observation observation)
    {
        var configured = Text(state, "editor_url");
        if (Uri.TryCreate(configured, UriKind.Absolute, out var editor))
        {
            var prefix = editor.GetLeftPart(UriPartial.Path);
            return observation.Url.StartsWith(prefix, StringComparison.Ordinal);
        }
        return observation.Url.StartsWith("https://creator.xiaohongshu.com/publish/publish", StringComparison.Ordinal);
    }

    private static Account? ReadStoredAccount(Observation observation)
    {
        try
        {
            if (!observation.Storage.TryGetValue("USER_INFO_FOR_BIZ", out var raw)) return null;
            var biz = JsonNode.Parse(raw);
            var userId = biz?["userId"]?.GetValue<string>();
            var redId = biz?["redId"]?.GetValue<string>();
            if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(redId)) return null;
            foreach (var key in new[] { "USER_INFO", "snsWebPublishCurrentUser" })
            {
                if (!observation.Storage.TryGetValue(key, out var otherRaw) || otherRaw.Length == 0) continue;
                var otherId = key == "USER_INFO"
                    ? JsonNode.Parse(otherRaw)?["user"]?["value"]?["userId"]?.GetValue<string>()
                    : otherRaw;
                if (otherId != userId) return null;
            }
            return new Account(userId, redId);
        }
        catch { return null; }
    }

    private static Account? ExpectedAccount(AdapterState state)
    {
        try { return state.Data["account"]?.Deserialize<Account>(MokoJson.Options); } catch { return null; }
    }

    private static bool GuardPresent(Observation observation)
    {
        var knownGuide = SafeNodes(observation, "xhs.guide", true).Any(guide =>
            (guide.Text ?? "").Contains("图片可以编辑啦", StringComparison.Ordinal) &&
            (guide.Text ?? "").Contains("我知道了", StringComparison.Ordinal));
        return observation.Url.Contains("login", StringComparison.Ordinal) ||
            observation.PageState.GetValueOrDefault("challenge")?.GetValue<bool>() == true ||
            !string.IsNullOrEmpty(observation.PageState.GetValueOrDefault("error")?.GetValue<string>()) ||
            (!string.IsNullOrEmpty(observation.PageState.GetValueOrDefault("dialog_text")?.GetValue<string>()) && !knownGuide) ||
            SafeNodes(observation, "xhs.guard", true).Count > 0;
    }

    private static bool AcceptsImage(string? accept) => accept?.Split(',').Any(part =>
    {
        var value = part.Trim().ToLowerInvariant();
        return value.StartsWith("image/", StringComparison.Ordinal) || value is ".jpg" or ".jpeg" or ".png" or ".webp" or ".heic";
    }) == true;

    private static string? UploadTarget(Observation observation, ElementSnapshot file)
    {
        if (file.Visible)
        {
            var position = observation.Elements.ToList().FindIndex(node => node == file);
            return position >= 0 ? $"xhs.file#{position}" : null;
        }
        var surfaces = SafeNodes(observation, "xhs.upload_surface", true);
        if (file.Attributes.GetValueOrDefault("id") is { } id)
        {
            var labels = surfaces.Where(surface => surface.Attributes.GetValueOrDefault("for") == id).ToArray();
            if (labels.Length == 1) return IndexedTarget(observation, "xhs.upload_surface", labels[0]);
        }
        var uploadSurfaces = surfaces.Where(surface => (surface.Text ?? "").Contains("上传图片", StringComparison.Ordinal)).ToArray();
        var candidates = uploadSurfaces.Length == 0 ? surfaces : uploadSurfaces;
        var selected = candidates.OrderBy(surface => surface.Bounds.Width * surface.Bounds.Height).FirstOrDefault();
        return selected is null ? null : IndexedTarget(observation, "xhs.upload_surface", selected);
    }

    private static string? IndexedTarget(Observation observation, string key, ElementSnapshot target)
    {
        for (var index = 0; index < observation.Elements.Count; index++)
        {
            if (observation.Elements[index] == target) return $"{key}#{index}";
        }
        return null;
    }

    private static ElementSnapshot RequiredField(Observation observation, string key) => Field(observation, key) ?? throw new InvalidDataException($"缺少必需页面元素：{key}");
    private static ElementSnapshot? Field(Observation observation, string key) => Unique(observation, key, true);

    private static ElementSnapshot? Unique(Observation observation, string key, bool visible)
    {
        var nodes = SafeNodes(observation, key, visible);
        if (nodes.Count > 1) throw new InvalidDataException($"页面元素不唯一：{key}");
        return nodes.FirstOrDefault();
    }

    private static IReadOnlyList<ElementSnapshot> SafeNodes(Observation observation, string key, bool visible) =>
        observation.Elements.Where(node => node.Key == key && node.Safe && node.Enabled && (!visible || node.Visible)).ToArray();

    private static int Count(Observation observation, string key) => SafeNodes(observation, key, true).Count;

    private static AdapterDecision WaitOr(AdapterState state, string step, ulong durationMs, ulong maxAttempts)
    {
        var attempts = Number(state, "attempts");
        if (attempts >= maxAttempts) return Human(state, "等待页面状态超时，需要人工核对");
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

    private static AdapterDecision Human(AdapterState state, string reason) => AdapterDecision.NeedsHuman(state, reason);
    private static BrowserAction Wait(ulong durationMs) => new() { Kind = ActionType.Wait, DurationMs = durationMs };
    private static string Text(AdapterState state, string key) => state.Data[key]?.GetValue<string>() ?? "";
    private static ulong Number(AdapterState state, string key) => ulong.TryParse(state.Data[key]?.ToJsonString(), out var value) ? value : 0;
    private static ulong? NumberNullable(AdapterState state, string key) => ulong.TryParse(state.Data[key]?.ToJsonString(), out var value) ? value : null;
    private static string Normalize(string? value) => (value ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace(' ', ' ').Trim();
    private static ValidationIssue Issue(string code, string message, string field) => new(code, message, field);

    private static IReadOnlyList<SelectorQuery> LoadSelectors()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Moko.Publishing.Xiaohongshu.selectors.json")
            ?? throw new InvalidDataException("缺少小红书 selectors 资源");
        return JsonSerializer.Deserialize<List<SelectorQuery>>(stream, MokoJson.Options) ?? [];
    }

    private sealed record Account(string UserId, string RedId);
}

public sealed record PublishTargetIdentity(string AccountId, string RedId);
