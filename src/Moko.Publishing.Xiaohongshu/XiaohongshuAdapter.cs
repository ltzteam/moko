using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Publishing;

namespace Moko.Publishing.Xiaohongshu;

/// <summary>小红书图文发布的纯状态机。所有浏览器与 OS 副作用都由 Runner/Executor 执行。</summary>
public sealed partial class XiaohongshuAdapter : IPlatformAdapter, IPlatformTargetReader
{
    public const string EditorUrl = "https://creator.xiaohongshu.com/publish/publish?source=official&target=image";
    public const string VideoEditorUrl = "https://creator.xiaohongshu.com/publish/publish?source=official&target=video";
    private static readonly string[] StorageKeys = ["USER_INFO_FOR_BIZ", "USER_INFO", "snsWebPublishCurrentUser"];
    private static readonly Lazy<IReadOnlyList<SelectorQuery>> SelectorSet = new(LoadSelectors);

    public PlatformDescriptor Descriptor { get; } = new(
        "xiaohongshu",
        "小红书图文",
        "1.0.0-dotnet",
        NativeFrames.ProtocolVersion,
        ["image_text", "ordered_upload", "readback", "human_takeover"]);

    public PlatformCapability Capability { get; } = new(
        "xiaohongshu",
        "小红书图文",
        "小红书",
        true,
        SupportsTitle: true,
        TitleRequired: true,
        MaxTitleUtf16Length: 20,
        MaxBodyWithTopicsLength: 1000,
        MaxTopicCount: 10,
        UsesWeightedBodyLength: false,
        MaxWeightedBodyLength: null,
        MinMediaCount: 1,
        MaxMediaCount: 18,
        MaxMediaBytes: 10L * 1024 * 1024,
        [".jpg", ".jpeg", ".png", ".webp"],
        MeasureXiaohongshuBodyLength)
    {
        SupportsSchedule = true,
        SupportsVisibility = true,
        SupportsDeclarations = true,
        SupportsCover = true,
        SupportsLocation = true,
        SupportsMentions = true,
        SupportsCollection = true,
        AllowedVideoExtensions = [".mp4", ".mov"],
        MaxVideoBytes = 500L * 1024 * 1024,
        MinVideoDurationSeconds = 0,
        MaxVideoDurationSeconds = 1800
    };

    private static int MeasureXiaohongshuBodyLength(string body, IReadOnlyList<string> tags)
    {
        var length = body.Length;
        foreach (var raw in tags)
        {
            var tag = raw.Trim().TrimStart('#').Trim();
            length += $" #{tag}".Length;
        }
        return length;
    }

    public IReadOnlyList<ValidationIssue> Validate(PublishDraft draft)
    {
        var cap = Capability;
        var issues = new List<ValidationIssue>();
        var title = draft.Title?.Trim() ?? "";
        if (title.Length == 0) issues.Add(Issue("title_required", "标题不能为空", "title"));
        else if (cap.MaxTitleUtf16Length is { } maxTitle && title.Length > maxTitle) issues.Add(Issue("title_too_long", $"标题最多 {maxTitle} 个 UTF-16 码元", "title"));
        if (cap.MaxTopicCount is { } maxTopics && draft.Tags.Count > maxTopics) issues.Add(Issue("too_many_topics", $"话题最多 {maxTopics} 个", "tags"));
        var length = cap.MeasureBodyLength(draft.Body, draft.Tags) + MentionExtraLength(draft.Config);
        var mentionTags = ReadMentions(draft.Config);
        if (mentionTags.Count > 20) issues.Add(Issue("too_many_mentions", "用户提及最多 20 个", "mentions"));
        var seenMentions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawMention in mentionTags)
        {
            var m = rawMention.Trim().TrimStart('@').Trim();
            if (m.Length == 0 || m.IndexOfAny(['\r', '\n']) >= 0 || !seenMentions.Add(m)) issues.Add(Issue("mention_invalid", "用户提及不能为空、重复或包含换行", "mentions"));
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in draft.Tags)
        {
            var tag = raw.Trim().TrimStart('#').Trim();
            if (tag.Length == 0 || tag.IndexOfAny(['\r', '\n']) >= 0 || !seen.Add(tag)) issues.Add(Issue("topic_invalid", "话题不能为空、重复或包含换行", "tags"));
        }
        if (string.IsNullOrWhiteSpace(draft.Body) || (cap.MaxBodyWithTopicsLength is { } maxBody && length > maxBody)) issues.Add(Issue("content_length_invalid", $"正文及话题合计需在 1-{cap.MaxBodyWithTopicsLength} 字以内", "body"));
        var skipAssetChecks = draft.Config["platform_draft_mode"]?.GetValue<string>() == "restore_draft";
        if (!skipAssetChecks)
        {
            var videoExts = new HashSet<string>(cap.AllowedVideoExtensions.Concat([".avi", ".mkv", ".webm", ".flv"]), StringComparer.OrdinalIgnoreCase);
            var videoAssets = draft.AssetIds.Where(path => videoExts.Contains(Path.GetExtension(path))).ToList();
            var imageAssets = draft.AssetIds.Where(path => !videoExts.Contains(Path.GetExtension(path))).ToList();
            var noteKind = ResolveNoteKind(draft.Config, draft.AssetIds);
            if (videoAssets.Count > 0 && imageAssets.Count > 0)
            {
                issues.Add(Issue("media_mix_invalid", "小红书图文笔记与视频笔记不能混传，请只保留图片或视频其中一种", "asset_ids"));
            }
            else if (noteKind == "video" || videoAssets.Count > 0)
            {
                if (videoAssets.Count != 1) issues.Add(Issue("video_count_invalid", "视频笔记需要且仅需要 1 个视频文件", "asset_ids"));
                foreach (var path in videoAssets.Take(1))
                {
                    var ext = Path.GetExtension(path).ToLowerInvariant();
                    if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || !cap.AllowedVideoExtensions.Contains(ext))
                    {
                        issues.Add(Issue("video_invalid", "视频必须是可读的本地 MP4/MOV 文件", "asset_ids"));
                        continue;
                    }
                    if (cap.MaxVideoBytes > 0 && new FileInfo(path).Length > cap.MaxVideoBytes)
                        issues.Add(Issue("video_too_large", $"单个视频不能超过 {cap.MaxVideoBytes / (1024 * 1024)} MiB", "asset_ids"));
                    if (Mp4DurationReader.TryReadSeconds(path) is { } seconds && (seconds > cap.MaxVideoDurationSeconds || seconds < cap.MinVideoDurationSeconds))
                        issues.Add(Issue("video_duration_invalid", $"视频时长需在 {cap.MinVideoDurationSeconds:0}-{cap.MaxVideoDurationSeconds:0} 秒之间", "asset_ids"));
                }
            }
            else
            {
                if (draft.AssetIds.Count < cap.MinMediaCount || draft.AssetIds.Count > cap.MaxMediaCount) issues.Add(Issue("image_count_invalid", $"图片需要 {cap.MinMediaCount}-{cap.MaxMediaCount} 张", "asset_ids"));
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
            }
        }
        if (ReadScheduleSetting(draft.Config) is { } schedule)
        {
            if (!schedule.Enabled) { }
            else if (schedule.Time is not { } when) issues.Add(Issue("schedule_time_invalid", "已开启定时发布，请填写有效的定时时间", "schedule_time"));
            else
            {
                var now = DateTimeOffset.UtcNow;
                if (when < now.AddMinutes(30) || when > now.AddDays(7))
                    issues.Add(Issue("schedule_time_invalid", "定时发布时间需晚于当前时间至少 30 分钟，且不超过 7 天（北京时间）", "schedule_time"));
            }
        }
        if (draft.Config["platform_options"] is JsonObject opts)
        {
            var visibility = (opts["visibility"] ?? opts["Visibility"])?.GetValue<string>()?.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(visibility) && visibility is not ("public" or "private" or "friends"))
                issues.Add(Issue("visibility_invalid", "可见范围仅支持 public（公开）、private（仅自己可见）或 friends（好友可见）", "visibility"));
            var original = (opts["original_declaration"] ?? opts["OriginalDeclaration"])?.GetValue<bool>() == true;
            var repost = (opts["repost_source"] ?? opts["RepostSource"])?.GetValue<string>()?.Trim() ?? "";
            if (original && repost.Length > 0)
                issues.Add(Issue("declaration_conflict", "原创声明与转载来源声明不能同时设置，请确认内容来源", "declarations"));
            if (repost.Length > 100)
                issues.Add(Issue("declaration_invalid", "转载来源说明不能超过 100 字", "declarations"));
            var coverRatio = (opts["cover_crop_ratio"] ?? opts["CoverCropRatio"])?.GetValue<string>()?.Trim();
            var coverIdText = (opts["cover_asset_id"] ?? opts["CoverAssetId"])?.GetValue<string>();
            CheckCover(draft, coverRatio, coverIdText, issues);
        }
        if (draft.Config["platform_options"] is JsonObject locOptNode)
        {
            var loc = (locOptNode["location"] ?? locOptNode["Location"])?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(loc) && (loc.Trim().Length > 50 || loc.IndexOfAny(['\r', '\n']) >= 0))
                issues.Add(Issue("location_invalid", "地点名称需在 1-50 字以内且不能包含换行", "location"));
        }
        if (draft.Config["platform_options"] is JsonObject colOptNode)
        {
            var colName = (colOptNode["collection_name"] ?? colOptNode["CollectionName"])?.GetValue<string>()?.Trim();
            var colNew = (colOptNode["create_new_collection"] ?? colOptNode["CreateNewCollection"])?.GetValue<bool>() == true;
            if ((colNew && string.IsNullOrWhiteSpace(colName)) || (!string.IsNullOrEmpty(colName) && (colName.Length > 30 || colName.IndexOfAny(['\r', '\n']) >= 0)))
                issues.Add(Issue("collection_invalid", "合集名称需在 1-30 字以内且不能包含换行", "collection"));
        }
        if (draft.Config["platform_options"] is not JsonObject)
            CheckCover(draft, draft.Config["cover_crop_ratio"]?.GetValue<string>(), draft.Config["cover_asset_id"]?.GetValue<string>(), issues);
        return issues;
    }

    private static void CheckCover(PublishDraft draft, string? ratio, string? coverIdText, List<ValidationIssue> issues)
    {
        if (!string.IsNullOrWhiteSpace(ratio) && ratio is not ("3:4" or "1:1" or "4:3"))
            issues.Add(Issue("cover_ratio_invalid", "封面比例仅支持 3:4、1:1 或 4:3", "cover"));
        var coverPath = draft.Config["cover_asset_path"]?.GetValue<string>() ?? "";
        var coverIndex = long.TryParse(draft.Config["cover_asset_index"]?.ToJsonString(), out var ci) ? ci : -1L;
        var wantsCover = !string.IsNullOrWhiteSpace(coverIdText) || coverIndex >= 0 || coverPath.Length > 0;
        if (!wantsCover) return;
        var indexInRange = coverIndex >= 0 && coverIndex < draft.AssetIds.Count;
        var pathReadable = coverPath.Length > 0 && Path.IsPathFullyQualified(coverPath) && File.Exists(coverPath);
        if (!indexInRange && !pathReadable)
            issues.Add(Issue("cover_invalid", "封面图片需为当前配图素材之一，或提供可读的本地封面图片", "cover"));
    }

    private static string ResolveNoteKind(JsonObject config, IReadOnlyList<string> assetIds)
    {
        if ((config["platform_options"] as JsonObject)?["note_kind"]?.GetValue<string>() is { } explicitKind && explicitKind == "video")
            return "video";
        if (assetIds.Any(path => new XiaohongshuAdapter().Capability.AllowedVideoExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()))) return "video";
        return "image";
    }

    private static (bool Enabled, DateTimeOffset? Time)? ReadScheduleSetting(JsonObject config)
    {
        if (config["platform_options"] is not JsonObject options) return null;
        var enabledNode = options["schedule_enabled"] ?? options["ScheduleEnabled"];
        var enabled = enabledNode?.GetValue<bool>() ?? false;
        var timeText = (options["schedule_time"] ?? options["ScheduleTime"])?.GetValue<string>();
        DateTimeOffset? when = !string.IsNullOrWhiteSpace(timeText) && PlatformScheduleTime.TryParseShanghai(timeText, out var parsed) ? parsed : null;
        return (enabled, when);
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
            ["mention_index"] = 0,
            ["assets"] = new JsonArray(draft.AssetIds.Select(path => (JsonNode)path).ToArray()),
            ["upload_index"] = 0,
            ["topic_count"] = 0,
            ["attempts"] = 0,
            ["editor_url"] = draft.Config["editor_url"]?.GetValue<string>() ?? (ResolveNoteKind(draft.Config, draft.AssetIds) == "video" ? VideoEditorUrl : EditorUrl),
        };
        data["note_kind"] = ResolveNoteKind(draft.Config, draft.AssetIds);
        var maxTranscode = ulong.TryParse(draft.Config["transcode_max_attempts"]?.ToJsonString(), out var parsedMax) && parsedMax > 0 ? parsedMax : 380UL;
        data["transcode_max_attempts"] = maxTranscode;
        if (draft.Config["resume_state"]?.DeepClone() is { } resumeState) data["resume_state"] = resumeState;
        if (draft.Config["resume_step"]?.GetValue<string>() is { } resumeStep) data["resume_step"] = resumeStep;
        if (draft.Config["resume_required"]?.GetValue<bool>() == true) data["resume_required"] = true;
        var draftMode = draft.Config["platform_draft_mode"]?.GetValue<string>() ?? "publish";
        data["draft_mode"] = draftMode;
        if (draftMode == "restore_draft")
        {
            data["restore_title"] = draft.Config["restore_draft_title"]?.GetValue<string>() ?? draft.Title ?? "";
            data["restore_body"] = draft.Config["restore_draft_body"]?.GetValue<string>() ?? draft.Body;
            var restoreImages = draft.Config["restore_draft_image_count"]?.GetValue<int>() ?? draft.AssetIds.Count;
            data["restore_image_count"] = restoreImages;
            data["assets"] = new JsonArray();
        }
        if (draft.Config["platform_options"] is JsonObject colOpts)
        {
            var colName = (colOpts["collection_name"] ?? colOpts["CollectionName"])?.GetValue<string>()?.Trim();
            if (!string.IsNullOrWhiteSpace(colName)) data["collection_name"] = colName;
            if ((colOpts["create_new_collection"] ?? colOpts["CreateNewCollection"])?.GetValue<bool>() == true) data["create_new_collection"] = true;
            var colDesc = (colOpts["collection_description"] ?? colOpts["CollectionDescription"])?.GetValue<string>()?.Trim();
            if (!string.IsNullOrWhiteSpace(colDesc)) data["collection_description"] = colDesc;
        }
        var mentions = ReadMentions(draft.Config);
        if (mentions.Count > 0) data["mentions"] = new JsonArray(mentions.Select(m => (JsonNode)m.Trim().TrimStart('@').Trim()).ToArray());
        var locationText = draft.Config["location"]?.GetValue<string>();
        if (draft.Config["platform_options"] is JsonObject locOpts) locationText ??= (locOpts["location"] ?? locOpts["Location"])?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(locationText)) data["location_name"] = locationText.Trim();
        if (draft.Config["platform_options"] is JsonObject clrOpts && (clrOpts["clear_location"] ?? clrOpts["ClearLocation"])?.GetValue<bool>() == true) data["clear_location"] = true;
        if (draft.Config["stop_at_review"]?.GetValue<bool>() == true) data["stop_at_review"] = true;
        var coverIndex = long.TryParse(draft.Config["cover_asset_index"]?.ToJsonString(), out var parsedCoverIdx) ? (int)parsedCoverIdx : -1;
        data["cover_asset_index"] = coverIndex;
        var coverPathValue = draft.Config["cover_asset_path"]?.GetValue<string>() ?? "";
        if (coverPathValue.Length > 0) data["cover_asset_path"] = coverPathValue;
        var coverRatioText = draft.Config["cover_crop_ratio"]?.GetValue<string>();
        if (draft.Config["platform_options"] is JsonObject coverOpts)
        {
            coverRatioText ??= (coverOpts["cover_crop_ratio"] ?? coverOpts["CoverCropRatio"])?.GetValue<string>();
        }
        if (!string.IsNullOrWhiteSpace(coverRatioText)) data["cover_crop_ratio"] = coverRatioText.Trim();
        data["cover_required"] = coverIndex >= 0 || coverPathValue.Length > 0;
        var scheduleSetting = ReadScheduleSetting(draft.Config);
        if (scheduleSetting is { Enabled: true })
        {
            data["schedule_enabled"] = true;
            if (scheduleSetting.Value.Time is { } scheduledAt) data["schedule_display"] = PlatformScheduleTime.FormatShanghai(scheduledAt);
        }
        if (draft.Config["platform_options"] is JsonObject platformOptions)
        {
            var visibility = (platformOptions["visibility"] ?? platformOptions["Visibility"])?.GetValue<string>()?.Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(visibility)) data["visibility"] = visibility;
            if ((platformOptions["original_declaration"] ?? platformOptions["OriginalDeclaration"])?.GetValue<bool>() == true) data["original_declaration"] = true;
            if ((platformOptions["ai_declaration"] ?? platformOptions["AIContentDeclaration"])?.GetValue<bool>() == true ||
                (platformOptions["ai_content_declaration"] ?? platformOptions["AiContentDeclaration"])?.GetValue<bool>() == true) data["ai_declaration"] = true;
            var repost = (platformOptions["repost_source"] ?? platformOptions["RepostSource"])?.GetValue<string>()?.Trim();
            if (!string.IsNullOrWhiteSpace(repost)) data["repost_source"] = repost;
        }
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
        if (GuardPresent(state, observation)) return Human(state, "页面需要登录或验证，已停止");
        var expected = ExpectedAccount(state);
        var actual = ReadStoredAccount(observation);
        if (expected is not null && actual is not null && actual != expected) return Human(state, "发布账号已变化，已停止");
        if (expected is not null && actual is null && state.Step is not ("start" or "await_editor"))
            return Human(state, "发布账号无法确认（可能已退出登录或多处账号信息不一致），已停止操作");
        if (actual is not null) state.Data["account"] = JsonSerializer.SerializeToNode(actual, MokoJson.Options);

        switch (state.Step)
        {
            case "start":
                return OnEditor(state, observation)
                    ? WaitOr(state, "await_editor", 0, 1)
                    : Act(state, "await_editor", new BrowserAction { Kind = ActionType.Navigate, Url = Text(state, "editor_url") });
            case "await_editor":
                var uploadControlReady = IsVideoMode(state) ? SafeNodes(observation, "xhs.video_file", false).Count > 0 : UploadReady(observation);
                if (OnEditor(state, observation) && uploadControlReady && actual is not null)
                {
                    if (observation.TabId is { } tabId) state.Data["tab_id"] = tabId;
                    return Act(state, "preflight", Wait(0));
                }
                return WaitOr(state, "await_editor", 750, 120);
            case "preflight":
                if (Mode(state) == "restore_draft") return RestoreDraftStep(state, observation);
                if (IsVideoMode(state)) return VideoPreflight(state, observation, expected);
                if (expected is null) return Human(state, "创作者账号信息未就绪");
                var existingTitle = Field(observation, "xhs.title")?.Value ?? "";
                var existingBody = Field(observation, "xhs.body")?.Value ?? "";
                if (!string.IsNullOrWhiteSpace(existingTitle) && Normalize(existingTitle) != Normalize(Text(state, "title")))
                {
                    return Human(state, "发布页面已有其他草稿，未覆盖");
                }
                var uploadedCount = PreviewCount(observation);
                if (uploadedCount > Strings(state, "assets").Count) return Human(state, "页面已有图片数量超过当前草稿");
                var resume = state.Data["resume_state"]?.AsObject();
                if (uploadedCount > 0 && state.Data["resume_required"]?.GetValue<bool>() == true)
                {
                    if (resume is null || NodeNumber(resume, "upload_index") != (ulong)uploadedCount ||
                        NodeNumberNullable(resume, "tab_id") != observation.TabId)
                    {
                        return Human(state, "缺少同一任务、同一浏览器标签的可靠续跑依据");
                    }
                }
                state.Data["upload_index"] = uploadedCount;
                RecordPreviewOrder(state, observation, uploadedCount);
                if (ResumePendingTopic(state, observation, resume, existingBody) is { } resumed) return resumed;
                if (ResumeTopicVerification(state, resume) is { } resumedVerification) return resumedVerification;
                if (ResumeCompletedTopics(state, observation, resume, existingBody) is { } resumedTopics) return resumedTopics;
                if (!string.IsNullOrWhiteSpace(existingBody) && Normalize(existingBody) != Normalize(Text(state, "body")))
                {
                    return Human(state, "发布页面已有其他草稿，未覆盖");
                }
                return UploadDecision(state, observation);
            case "upload": return UploadDecision(state, observation);
            case "video_transcode": return VideoTranscodeStep(state, observation);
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
            case "mentions": return MentionStartStep(state, observation);
            case "mention_candidates": return MentionCandidatesStep(state, observation);
            case "mention_verify": return MentionVerifyStep(state, observation);
            case "topic_start": return TopicStart(state, observation);
            case "topic_input":
                var editor = RequiredField(observation, "xhs.body");
                if (!editor.Focused || !editor.CaretAtEnd) return Human(state, "话题输入焦点或光标不在正文末尾");
                state.Data["topic_input_base"] = editor.Value ?? "";
                return Act(state, "topic_candidates", new BrowserAction { Kind = ActionType.InsertText, Text = $"#{CurrentTag(state)}" });
            case "topic_candidates": return TopicCandidates(state, observation);
            case "topic_retry_delete": return TopicRetryDelete(state, observation);
            case "topic_hover":
                var candidate = TopicCandidate(observation, CurrentTag(state));
                var candidateTarget = candidate is null ? null : IndexedTarget(observation, "xhs.topic_candidate", candidate);
                return candidateTarget is not null
                    ? Act(state, "topic_verify", new BrowserAction { Kind = ActionType.Click, Target = candidateTarget })
                    : Human(state, "话题候选已变化，停止选择");
            case "topic_verify": return TopicVerify(state, observation);
            case "topic_plain_verify": return TopicPlainVerify(state, observation);
            case "restore_open": return RestoreDraftStep(state, observation);
            case "restore_verify": return RestoreVerifyStep(state, observation);
            case "save_draft_confirm": return SaveDraftConfirmStep(state, observation);
            case "collection": return CollectionStep(state, observation);
            case "collection_verify": return CollectionVerifyStep(state, observation);
            case "location": return LocationStep(state, observation);
            case "location_verify": return LocationVerifyStep(state, observation);
            case "location_clear": return LocationClearStep(state, observation);
            case "cover": return CoverStep(state, observation);
            case "cover_verify": return CoverVerifyStep(state, observation);
            case "visibility": return VisibilityStep(state, observation);
            case "declarations": return DeclarationsStep(state, observation);
            case "schedule": return ScheduleSetup(state, observation);
            case "review": return Review(state, observation);
            case "confirm":
                if (!HasSchedule(state) && (Unique(observation, "xhs.publish", true) is { } stillPublish && stillPublish.Text?.Trim() == "定时发布" ||
                    Unique(observation, "xhs.publish_host", true)?.Attributes.GetValueOrDefault("submit-text") == "定时发布"))
                {
                    return Human(state, "确认阶段页面仍处于定时发布模式，已停止提交");
                }
                if (!SameOrigin(observation.Url, Text(state, "editor_url"))) return Human(state, "成功确认页面来源不符");
                if (expected is null || actual != expected) return Human(state, "成功确认时发布账号无法确认或已变化");
                var successPath = Uri.TryCreate(observation.Url, UriKind.Absolute, out var successUri) &&
                    successUri.AbsolutePath.TrimEnd('/') is "/publish/success" or "/publish/publish-success";
                var successText = Unique(observation, "xhs.success", true)?.Text ?? "";
                return successPath || successText.Contains("发布成功", StringComparison.Ordinal) || successText.Contains("定时发布设置成功", StringComparison.Ordinal)
                    ? AdapterDecision.Succeeded(AttachNoteEvidence(state, observation), HasSchedule(state) ? $"小红书已明确确认定时发布提交（定时时间 {Text(state, "schedule_display")}）" : "小红书已明确确认提交")
                    : WaitOr(state, "confirm", 1000, 90);
            default: throw new InvalidDataException($"未知小红书步骤：{state.Step}");
        }
    }

    private static AdapterState AttachNoteEvidence(AdapterState state, Observation observation)
    {
        var candidates = new List<string> { observation.Url };
        foreach (var element in observation.Elements)
        {
            var trusted = element.Key.StartsWith("xhs.success", StringComparison.OrdinalIgnoreCase) || element.Key.StartsWith("xhs.note", StringComparison.OrdinalIgnoreCase);
            if (trusted && element.Attributes.TryGetValue("href", out var href) && !string.IsNullOrWhiteSpace(href)) candidates.Add(href);
        }
        var regex = new System.Text.RegularExpressions.Regex(@"(?:note_id=|/explore/|/discovery/item/)([A-Za-z0-9]{16,32})", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(50));
        foreach (var candidate in candidates)
        {
            var match = regex.Match(candidate);
            if (!match.Success) continue;
            var noteId = match.Groups[1].Value;
            state.Data["published_id"] = noteId;
            state.Data["published_url"] = $"https://www.xiaohongshu.com/explore/{noteId}";
            return state;
        }
        return state;
    }

    /// <summary>供只读发布预检使用，不执行导航或输入。</summary>
    public static PublishTargetIdentity? ReadAccount(Observation observation) => ReadStoredAccount(observation) is { } account
        ? new PublishTargetIdentity(account.UserId, account.RedId)
        : null;

    string IPlatformTargetReader.TargetEntryUrl => EditorUrl;
    string IPlatformTargetReader.PlatformLabel => "小红书";
    PlatformAccount? IPlatformTargetReader.ReadAccount(Observation observation) =>
        ReadAccount(observation) is { } account ? new PlatformAccount(account.AccountId, account.RedId) : null;

    private static AdapterDecision? ResumePendingTopic(AdapterState state, Observation observation, JsonObject? resume, string existingBody)
    {
        if (resume is null || Text(state, "resume_step") is not ("topic_candidates" or "topic_hover")) return null;
        state.Data["tag_index"] = NodeNumber(resume, "tag_index");
        state.Data["topic_count"] = NodeNumber(resume, "topic_count");
        state.Data["topic_retry_count"] = NodeNumber(resume, "topic_retry_count");
        state.Data["topic_input_base"] = resume["topic_input_base"]?.GetValue<string>() ?? "";
        if (CurrentTag(state).Length == 0) return Human(state, "上次话题进度无效");
        var editor = RequiredField(observation, "xhs.body");
        var expectedBody = NormalizePrefix(Text(state, "topic_input_base")) + $"#{CurrentTag(state)}";
        if (!editor.Focused || !editor.CaretAtEnd || NormalizePrefix(existingBody) != expectedBody ||
            TopicNodes(observation).Count != (int)Number(state, "topic_count"))
        {
            return Human(state, "待续跑的话题输入已与上次记录不一致");
        }
        // 只恢复到候选观察，不直接重放 Hover/Click，更不允许恢复最终提交。
        return Act(state, "topic_candidates", Wait(0));
    }

    private static AdapterDecision? ResumeTopicVerification(AdapterState state, JsonObject? resume)
    {
        var step = Text(state, "resume_step");
        if (resume is null || step is not ("topic_verify" or "topic_plain_verify")) return null;
        var tagIndex = NodeNumber(resume, "tag_index");
        if (tagIndex >= (ulong)Strings(state, "tags").Count) return Human(state, "上次话题核验进度无效");
        state.Data["tag_index"] = tagIndex;
        state.Data["topic_count"] = NodeNumber(resume, "topic_count");
        state.Data["topic_retry_count"] = NodeNumber(resume, "topic_retry_count");
        state.Data["topic_input_base"] = resume["topic_input_base"]?.GetValue<string>() ?? "";
        state.Data["filled_body"] = resume["filled_body"]?.GetValue<string>() ?? Text(state, "body");
        // 核验步骤只读取页面；不会重放候选 Hover/Click。
        return Act(state, step, Wait(0));
    }

    private static AdapterDecision? ResumeCompletedTopics(AdapterState state, Observation observation, JsonObject? resume, string existingBody)
    {
        if (resume is null || Text(state, "resume_step") is not ("topic_start" or "topic_input" or "review" or "visibility" or "declarations" or "schedule" or "cover" or "cover_verify" or "location" or "collection")) return null;
        var tagIndex = NodeNumber(resume, "tag_index");
        var mentionIndex = NodeNumber(resume, "mention_index");
        if (SafeNodes(observation, "xhs.mention_node", false).Count != (int)mentionIndex) return null;
        state.Data["mention_index"] = mentionIndex;
        if (tagIndex == 0 && Text(state, "resume_step") is not ("review" or "visibility" or "declarations" or "schedule" or "cover" or "location" or "collection")) return null;
        var filledBody = resume["filled_body"]?.GetValue<string>() ?? "";
        if (!NormalizePrefix(filledBody).StartsWith(NormalizePrefix(Text(state, "body")), StringComparison.Ordinal) ||
            Normalize(existingBody) != Normalize(filledBody))
        {
            return Human(state, "已填写正文与上次续跑记录不一致");
        }
        var nodes = TopicNodes(observation);
        if (nodes.Count != (int)NodeNumber(resume, "topic_count") || (ulong)nodes.Count != tagIndex)
            return Human(state, "话题节点与上次续跑记录不一致");
        var tags = Strings(state, "tags");
        if (tagIndex > (ulong)tags.Count) return Human(state, "上次话题进度无效");
        for (var index = 0; index < nodes.Count; index++)
        {
            if (!string.Equals(TopicNodeName(nodes[index]), tags[index].Trim().TrimStart('#').Trim(), StringComparison.OrdinalIgnoreCase))
                return Human(state, "已完成话题与当前草稿不一致");
        }
        state.Data["tag_index"] = tagIndex;
        state.Data["topic_count"] = nodes.Count;
        state.Data["filled_body"] = existingBody;
        state.Data["enter_count"] = NodeNumber(resume, "enter_count");
        state.Data["end_scroll_count"] = 0;
        state.Data["caret_scroll_count"] = 0;
        state.Data["end_click_count"] = 0;
        state.Data["end_key_count"] = 0;
        if (Text(state, "resume_step") is "topic_start" or "topic_input")
            return tagIndex >= (ulong)tags.Count ? Act(state, FirstNeededOptionStage(state), Wait(0)) : Act(state, "topic_start", Wait(0));
        return Act(state, FirstNeededOptionStage(state), Wait(0));
    }

    private static string? TopicNodeName(ElementSnapshot node)
    {
        var data = node.Attributes.GetValueOrDefault("data-topic");
        try { return data is null ? null : JsonNode.Parse(data)?["name"]?.GetValue<string>(); } catch { return null; }
    }

    private static bool IsVideoMode(AdapterState state) => Text(state, "note_kind") == "video";

    private static int VideoPreviewCount(Observation observation) => SafeNodes(observation, "xhs.video_preview", false).Count;

    private static AdapterDecision VideoPreflight(AdapterState state, Observation observation, Account? expected)
    {
        if (expected is null) return Human(state, "创作者账号信息未就绪");
        var existingTitle = Field(observation, "xhs.title")?.Value ?? "";
        if (!string.IsNullOrWhiteSpace(existingTitle) && Normalize(existingTitle) != Normalize(Text(state, "title")))
            return Human(state, "发布页面已有其他草稿，未覆盖");
        var videos = VideoPreviewCount(observation);
        if (videos > 1) return Human(state, "页面已有多个视频预览，与视频笔记要求不符");
        var existingBodyNow = Field(observation, "xhs.body")?.Value ?? "";
        if (videos == 1)
        {
            var hasResumeEvidence = state.Data["resume_required"]?.GetValue<bool>() == true && state.Data["resume_state"] is JsonObject rsObj && NodeNumber(rsObj, "upload_index") == 1;
            var matchesDraftBody = Normalize(existingBodyNow) == Normalize(Text(state, "body")) || (existingBodyNow.Trim().Length == 0 && hasResumeEvidence);
            if (!matchesDraftBody && !(hasResumeEvidence && Normalize(existingTitle) == Normalize(Text(state, "title"))))
                return Human(state, "页面已有其他视频草稿且缺少同一任务续跑依据，未覆盖");
        }
        state.Data["upload_index"] = (ulong)videos;
        if (videos == 1)
        {
            // 同一页面已存在视频预览：续跑直接跳过上传，不重复追加。
            if (SafeNodes(observation, "xhs.transcode_loading", true).Count > 0 || SafeNodes(observation, "xhs.upload_loading", true).Count > 0)
                return Act(state, "video_transcode", Wait(0));
            return Act(state, "guide", Wait(0));
        }
        return VideoUploadDecision(state, observation);
    }

    private static AdapterDecision VideoUploadDecision(AdapterState state, Observation observation)
    {
        if (UploadError(observation) is { } uploadError) return Human(state, $"视频上传失败：{uploadError}");
        if (VideoPreviewCount(observation) >= 1) return Act(state, "video_transcode", Wait(0));
        var files = observation.Elements.Where(e => e.Key == "xhs.video_file" && e.Safe && e.Enabled && AcceptsVideo(e.Attributes.GetValueOrDefault("accept"))).ToArray();
        if (files.Length != 1) return Human(state, "视频上传控件不唯一或不可用");
        string? target;
        if (files[0].Visible) target = IndexedTarget(observation, "xhs.video_file", files[0]);
        else
        {
            var surfaces = SafeNodes(observation, "xhs.upload_surface", true).Where(s => (s.Text ?? "").Contains("上传视频", StringComparison.Ordinal)).ToArray();
            target = surfaces.Length == 1 ? IndexedTarget(observation, "xhs.upload_surface", surfaces[0]) : null;
        }
        if (target is null) return Human(state, "视频上传控件缺少唯一可见上传区域");
        var videoPath = Strings(state, "assets").FirstOrDefault() ?? "";
        if (videoPath.Length == 0) return Human(state, "缺少视频素材路径");
        state.Data["upload_index"] = 1UL;
        state.Data["transcode_wait_attempts"] = 0UL;
        return Act(state, "video_transcode", new BrowserAction { Kind = ActionType.UploadFiles, Target = target, Paths = [videoPath], TimeoutMs = 600_000 });
    }

    private static AdapterDecision VideoTranscodeStep(AdapterState state, Observation observation)
    {
        if (UploadError(observation) is { } uploadError) return Human(state, $"视频上传失败：{uploadError}");
        var transcodeError = SafeNodes(observation, "xhs.transcode_error", true).Select(e => e.Text?.Trim()).FirstOrDefault(t => !string.IsNullOrEmpty(t));
        if (transcodeError is not null) return Human(state, $"视频转码失败：{transcodeError}");

        var stillLoading = SafeNodes(observation, "xhs.transcode_loading", true).Count > 0 || SafeNodes(observation, "xhs.upload_loading", true).Count > 0;
        if (!stillLoading && VideoPreviewCount(observation) == 1 && Field(observation, "xhs.title") is not null)
        {
            state.Data["upload_index"] = 1UL;
            return Act(state, "guide", Wait(0));
        }

        var attempts = Number(state, "transcode_wait_attempts");
        var maxAttempts = Number(state, "transcode_max_attempts") > 0 ? Number(state, "transcode_max_attempts") : 380UL;
        if (attempts >= maxAttempts) return Human(state, "视频上传或转码等待超时，请人工在页面核对进度");
        state.Data["transcode_wait_attempts"] = attempts + 1;
        return Act(state, "video_transcode", Wait(500));
    }

    private static bool AcceptsVideo(string? accept) =>
        accept is { Length: > 0 } && (accept.Contains("video", StringComparison.OrdinalIgnoreCase) || accept.Contains(".mp4", StringComparison.OrdinalIgnoreCase) || accept.Contains(".mov", StringComparison.OrdinalIgnoreCase));

    private static AdapterDecision UploadDecision(AdapterState state, Observation observation)
    {
        if (IsVideoMode(state)) return VideoUploadDecision(state, observation);
        if (UploadError(observation) is { } uploadError) return Human(state, $"图片上传失败：{uploadError}");
        var index = (int)Number(state, "upload_index");
        if (PreviewCount(observation) != index) return Human(state, "图片预览数量与上传进度不符");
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
        string? target;
        if (index > 0)
        {
            var appendControls = SafeNodes(observation, "xhs.append_upload", true)
                .Where(node => (node.Text ?? "").Contains("上传", StringComparison.Ordinal) || HasClassToken(node, "entry")).ToArray();
            if (appendControls.Length > 1) return Human(state, "追加图片上传按钮不唯一");
            target = appendControls.Length == 1
                ? IndexedTarget(observation, "xhs.append_upload", appendControls[0])
                : UploadTarget(observation, selected);
        }
        else
        {
            target = UploadTarget(observation, selected);
        }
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
        if (UploadError(observation) is { } uploadError) return Human(state, $"图片上传失败：{uploadError}");
        if (SafeNodes(observation, "xhs.upload_loading", true).Count > 0) return WaitOr(state, "upload_settle", 500, 120);
        var pending = (int)Number(state, "pending_count");
        var actual = PreviewCount(observation);
        if (actual == pending)
        {
            state.Data["upload_index"] = pending;
            state.Data["attempts"] = 0;
            RecordPreviewOrder(state, observation, pending);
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
        state.Data["topic_count"] = TopicNodes(observation).Count;
        if (Number(state, "mention_index") < (ulong)MentionList(state).Count) return Act(state, "mentions", Wait(0));
        return ContinueTopicsOrOptions(state, observation);
    }

    private static AdapterDecision ContinueTopicsOrOptions(AdapterState state, Observation observation)
    {
        _ = observation;
        if (Number(state, "tag_index") >= (ulong)Strings(state, "tags").Count) return Act(state, FirstNeededOptionStage(state), Wait(0));
        state.Data["enter_count"] = 0;
        state.Data["end_scroll_count"] = 0;
        state.Data["caret_scroll_count"] = 0;
        state.Data["end_click_count"] = 0;
        state.Data["end_key_count"] = 0;
        state.Data["attempts"] = 0;
        return Act(state, "topic_start", Wait(0));
    }

    private static IReadOnlyList<string> ReadMentions(JsonObject config)
    {
        if (config["platform_options"] is not JsonObject options) return [];
        if ((options["mentions"] ?? options["Mentions"]) is not JsonArray arr) return [];
        return arr.Select(n => n?.GetValue<string>() ?? "").ToList();
    }

    private static int MentionExtraLength(JsonObject config) => ReadMentions(config).Sum(m => m.Trim().TrimStart('@').Trim().Length + 1);

    private static IReadOnlyList<string> MentionList(AdapterState state) =>
        state.Data["mentions"] as JsonArray is { } arr ? arr.Select(n => n?.GetValue<string>() ?? "").ToList() : [];

    private static string CurrentMention(AdapterState state) =>
        MentionList(state).ElementAtOrDefault((int)Number(state, "mention_index"))?.Trim().TrimStart('@').Trim() ?? "";

    private static AdapterDecision MentionStartStep(AdapterState state, Observation observation)
    {
        var editor = RequiredField(observation, "xhs.body");
        if (!editor.Focused || !editor.CaretAtEnd)
        {
            if (Number(state, "attempts") >= 6) return Human(state, "无法确认正文末尾光标以插入用户提及");
            state.Data["attempts"] = Number(state, "attempts") + 1;
            return Act(state, "mentions", new BrowserAction { Kind = editor.Focused ? ActionType.KeyPress : ActionType.Click, Target = "xhs.body", Key = editor.Focused ? "MoveToEnd" : null });
        }
        var value = editor.Value ?? "";
        if (value.Length > 0 && !char.IsWhiteSpace(value[^1]))
            return Act(state, "mentions", new BrowserAction { Kind = ActionType.InsertText, Text = " " });

        state.Data["mention_input_base"] = value;
        state.Data["mention_node_base_count"] = SafeNodes(observation, "xhs.mention_node", false).Count;
        state.Data["mention_wait_attempts"] = 0;
        return Act(state, "mention_candidates", new BrowserAction { Kind = ActionType.InsertText, Text = "@" + CurrentMention(state) });
    }

    private static AdapterDecision MentionCandidatesStep(AdapterState state, Observation observation)
    {
        var current = CurrentMention(state);
        var candidates = SafeNodes(observation, "xhs.mention_candidate", true).ToList();
        var exact = candidates.Where(c => FirstLineOf(c.Text).TrimStart('@').Trim().Equals(current, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 1) return Human(state, "用户提及候选存在多个同名结果，已停止选择");
        if (exact.Count == 1)
        {
            var target = IndexedTarget(observation, "xhs.mention_candidate", exact[0]);
            return Act(state, "mention_verify", new BrowserAction { Kind = ActionType.Click, Target = target, Committing = false });
        }
        // 候选超时时直接交人工，不发送 Backspace 删除字符，绝不冒险改动正文。
        return WaitOr(state, "mention_candidates", 250, 15);
    }

    private static AdapterDecision MentionVerifyStep(AdapterState state, Observation observation)
    {
        var baseCount = (int)Number(state, "mention_node_base_count");
        var nodes = SafeNodes(observation, "xhs.mention_node", false);
        if (nodes.Count > baseCount + 1) return Human(state, "用户提及节点数量异常");
        if (nodes.Count == baseCount + 1)
        {
            var addedName = (nodes[baseCount].Text ?? "").Trim().TrimStart('@').Trim();
            if (!addedName.Equals(CurrentMention(state), StringComparison.OrdinalIgnoreCase))
                return Human(state, "插入的 @用户与请求昵称不一致");
            var editor = RequiredField(observation, "xhs.body");
            if (!NormalizePrefix(editor.Value).StartsWith(NormalizePrefix(Text(state, "mention_input_base")), StringComparison.Ordinal))
                return Human(state, "插入用户提及时原正文前缀发生变化");
            state.Data["mention_index"] = Number(state, "mention_index") + 1;
            state.Data["filled_body"] = editor.Value ?? "";
            state.Data["attempts"] = 0;
            return Number(state, "mention_index") < (ulong)MentionList(state).Count
                ? Act(state, "mentions", Wait(0))
                : ContinueTopicsOrOptions(state, observation);
        }
        return WaitOr(state, "mention_verify", 250, 20);
    }

    private static AdapterDecision TopicStart(AdapterState state, Observation observation)
    {
        var editor = RequiredField(observation, "xhs.body");
        var window = observation.Window ?? throw new InvalidDataException("页面观察缺少窗口信息");
        var bodyEnd = editor.Bounds.Y + editor.Bounds.Height;
        // 只要正文末尾本身在视口内即可；靠近视口底部不需要再强行滚动到舒适区。
        var endVisible = bodyEnd >= Math.Min(24, window.InnerHeight) && bodyEnd <= window.InnerHeight;
        var scrollCount = Number(state, "end_scroll_count");
        // 光标在末尾比元素矩形更可靠：换行、边框和亚像素布局可能让底边略微超出视口。
        if (!editor.CaretAtEnd && (!endVisible || scrollCount == 0))
        {
            if (scrollCount >= 8) return Human(state, "无法把正文末尾滚动到可视区域");
            state.Data["end_scroll_count"] = scrollCount + 1;
            var delta = bodyEnd - window.InnerHeight * 0.55;
            // 固定高度的正文编辑器可能只有内部滚动条；先向下滚动到底再点击末尾可见区域。
            if (!editor.CaretAtEnd && Math.Abs(delta) < 300) delta = 300;
            return Act(state, "topic_start", new BrowserAction { Kind = ActionType.Scroll, Target = "xhs.body", DeltaY = delta });
        }
        if (!editor.Focused || !editor.CaretAtEnd)
        {
            if (Number(state, "end_click_count") == 0)
            {
                state.Data["end_click_count"] = 1;
                return Act(state, "topic_start", new BrowserAction { Kind = ActionType.Click, Target = "xhs.body" });
            }
            if (Number(state, "end_key_count") == 0)
            {
                state.Data["end_key_count"] = 1;
                return Act(state, "topic_start", new BrowserAction { Kind = ActionType.KeyPress, Key = "MoveToEnd" });
            }
            return Human(state, "无法确认正文末尾光标");
        }
        var caretScrollCount = Number(state, "caret_scroll_count");
        double? caretBottom = null;
        if (editor.CaretBounds is { } caret && double.IsFinite(caret.Y) && double.IsFinite(caret.Height) && caret.Height > 0)
        {
            caretBottom = caret.Y + caret.Height;
            var caretVisible = caretBottom > 0 && caret.Y < window.InnerHeight;
            if (!caretVisible && caretScrollCount > 0) return Human(state, "正文末尾光标仍不在可视区域");
        }
        // 没有光标矩形时也要滚动长正文，避免扩展数据缺省导致话题始终留在屏幕底部。
        var tailPosition = caretBottom ?? bodyEnd;
        if (caretScrollCount == 0 && (tailPosition < window.InnerHeight * 0.1 || tailPosition > window.InnerHeight * 0.5))
        {
            state.Data["caret_scroll_count"] = 1;
            var delta = tailPosition - window.InnerHeight * 0.45;
            return Act(state, "topic_start", new BrowserAction { Kind = ActionType.Scroll, Target = "xhs.body", DeltaY = delta });
        }
        var value = editor.Value ?? "";
        var firstTopic = Number(state, "tag_index") == 0;
        var separatorReady = firstTopic ? value.EndsWith("\n\n", StringComparison.Ordinal) : value.Length > 0 && char.IsWhiteSpace(value[^1]);
        if (!separatorReady)
        {
            var separatorCount = Number(state, "enter_count");
            if (separatorCount >= (firstTopic ? 2UL : 1UL)) return Human(state, firstTopic ? "正文与首个话题之间的空行未写入" : "话题之间的分隔空格未写入");
            state.Data["enter_count"] = separatorCount + 1;
            return Act(state, "topic_start", firstTopic
                ? new BrowserAction { Kind = ActionType.KeyPress, Key = "Enter" }
                : new BrowserAction { Kind = ActionType.InsertText, Text = " " });
        }
        return Act(state, "topic_input", Wait(0));
    }

    private static AdapterDecision TopicCandidates(AdapterState state, Observation observation)
    {
        if (TopicCandidate(observation, CurrentTag(state)) is { } candidate)
        {
            var target = IndexedTarget(observation, "xhs.topic_candidate", candidate) ?? throw new InvalidDataException("话题候选索引缺失");
            return Act(state, "topic_hover", new BrowserAction { Kind = ActionType.Hover, Target = target, DurationMs = 2500 });
        }
        if (Number(state, "attempts") < 20)
        {
            var offscreen = TopicCandidate(observation, CurrentTag(state), false);
            var scrollCount = Number(state, "candidate_scroll_count");
            if (offscreen is not null && offscreen.Bounds.Width > 0 && offscreen.Bounds.Height > 0 && scrollCount < 2 && observation.Window is { } window)
            {
                state.Data["candidate_scroll_count"] = scrollCount + 1;
                var delta = offscreen.Bounds.Y + offscreen.Bounds.Height / 2 - window.InnerHeight * 0.5;
                return Act(state, "topic_candidates", new BrowserAction { Kind = ActionType.Scroll, Target = "xhs.body", DeltaY = delta });
            }
            return WaitOr(state, "topic_candidates", 250, 20);
        }
        var editor = RequiredField(observation, "xhs.body");
        var expectedInput = NormalizePrefix(Text(state, "topic_input_base")) + $"#{CurrentTag(state)}";
        if (!editor.Focused || !editor.CaretAtEnd || NormalizePrefix(editor.Value) != expectedInput ||
            TopicNodes(observation).Count != (int)Number(state, "topic_count"))
        {
            return Human(state, "话题候选超时且本次输入已变化，停止删除或重试");
        }
        var markerLength = new System.Globalization.StringInfo($"#{CurrentTag(state)}").LengthInTextElements;
        return Act(state, "topic_retry_delete", new BrowserAction { Kind = ActionType.KeyPress, Key = "Backspace", Repeat = markerLength });
    }

    private static AdapterDecision TopicRetryDelete(AdapterState state, Observation observation)
    {
        var editor = RequiredField(observation, "xhs.body");
        if (!editor.Focused || !editor.CaretAtEnd || NormalizePrefix(editor.Value) != NormalizePrefix(Text(state, "topic_input_base")) ||
            TopicNodes(observation).Count != (int)Number(state, "topic_count"))
        {
            return Human(state, "话题输入未被完整安全删除");
        }
        var retries = Number(state, "topic_retry_count");
        if (retries >= 3)
        {
            return Act(state, "topic_plain_verify", new BrowserAction { Kind = ActionType.InsertText, Text = $"#{CurrentTag(state)} " });
        }
        state.Data["topic_retry_count"] = retries + 1;
        return Act(state, "topic_candidates", new BrowserAction { Kind = ActionType.InsertText, Text = $"#{CurrentTag(state)}" });
    }

    private static AdapterDecision TopicVerify(AdapterState state, Observation observation)
    {
        var previous = (int)Number(state, "topic_count");
        var nodes = TopicNodes(observation);
        if (nodes.Count == previous + 1)
        {
            string? name = TopicNodeName(nodes[previous]);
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
        if (!(field.Value ?? "").EndsWith(expected, StringComparison.Ordinal) || TopicNodes(observation).Count != (int)Number(state, "topic_count"))
        {
            return Human(state, "纯文本话题写入结果不符");
        }
        return AdvanceTopic(state, observation, TopicNodes(observation).Count);
    }

    private static AdapterDecision AdvanceTopic(AdapterState state, Observation observation, int topicCount)
    {
        var field = RequiredField(observation, "xhs.body");
        if (!NormalizePrefix(field.Value).StartsWith(NormalizePrefix(Text(state, "body")), StringComparison.Ordinal))
        {
            return Human(state, "话题插入后原正文前缀已变化");
        }
        state.Data["tag_index"] = Number(state, "tag_index") + 1;
        state.Data["topic_count"] = topicCount;
        state.Data["enter_count"] = 0;
        state.Data["end_scroll_count"] = 0;
        state.Data["caret_scroll_count"] = 0;
        state.Data["end_click_count"] = 0;
        state.Data["end_key_count"] = 0;
        state.Data["topic_retry_count"] = 0;
        state.Data["candidate_scroll_count"] = 0;
        state.Data["topic_input_base"] = "";
        state.Data["attempts"] = 0;
        state.Data["filled_body"] = field.Value ?? "";
        return Number(state, "tag_index") >= (ulong)Strings(state, "tags").Count
            ? Act(state, FirstNeededOptionStage(state), Wait(0))
            : Act(state, "topic_start", Wait(0));
    }

    private static AdapterDecision Review(AdapterState state, Observation observation)
    {
        if (!OnEditor(state, observation)) return Human(state, "页面已离开发布编辑器");
        var expected = ExpectedAccount(state);
        if (expected is not null && ReadStoredAccount(observation) != expected) return Human(state, "提交前发布账号无法确认或已变化");
        var title = RequiredReadback(observation, "xhs.title").Value ?? "";
        var body = RequiredReadback(observation, "xhs.body").Value ?? "";
        if (Normalize(title) != Normalize(Text(state, "title")) || Normalize(body) != Normalize(Text(state, "filled_body"))) return Human(state, "提交前标题或正文与填写结果不符");
        var reviewImageCount = Mode(state) == "restore_draft" ? (int)Number(state, "restore_image_count") : Strings(state, "assets").Count;
        if (IsVideoMode(state))
        {
            if (VideoPreviewCount(observation) != 1) return Human(state, "提交前视频预览数量不符");
        }
        else if (PreviewCount(observation) != reviewImageCount) return Human(state, "提交前图片数量不符");
        if (Unique(observation, "xhs.title_hint", true) is not null || Unique(observation, "xhs.content_hint", true) is not null) return Human(state, "页面显示标题或正文长度错误");
        if (Mode(state) == "save_only") return SaveDraftReview(state, observation);
        var scheduled = HasSchedule(state);
        if (scheduled)
        {
            if (EnsureExpectedScheduleMode(state, observation) is { } expectedGuard) return expectedGuard;
        }
        else if (EnsureUnscheduledMode(state, observation) is { } scheduleGuard) return scheduleGuard;

        if (EnsureVisibilityAndDeclarationsMatch(state, observation) is { } vdGuard) return vdGuard;
        if (HasCover(state) && !VerifyCoverReadback(state, observation)) return Human(state, "提交前封面回读与目标封面不符");
        if (BoolData(state, "clear_location") && SafeNodes(observation, "xhs.location_chip", false).Count > 0)
            return Human(state, "提交前地点标签未能移除");
        if (!BoolData(state, "clear_location") && HasLocation(state) && !SafeNodes(observation, "xhs.location_chip", false).Any(chip => (chip.Text ?? "").Contains(Text(state, "location_name"), StringComparison.Ordinal)))
            return Human(state, "提交前地点定位与目标不符");
        if (HasCollection(state) && !CollectionChipAttached(state, observation))
            return Human(state, "提交前合集归属与目标不符");
        var publish = Unique(observation, "xhs.publish", true);
        if (publish is null && Unique(observation, "xhs.publish_host", true) is { } host)
        {
            var submitText = host.Attributes.GetValueOrDefault("submit-text");
            if (scheduled ? submitText == "定时发布" : submitText is "发布" or "立即发布")
            {
                return CommitAfterOrderCheck(state, observation, "xhs.publish_host");
            }
        }
        if (publish is null)
        {
            if ((Unique(observation, "xhs.publish", false) ?? Unique(observation, "xhs.publish_host", false)) is not null && Number(state, "attempts") < 8)
            {
                state.Data["attempts"] = Number(state, "attempts") + 1;
                return Act(state, "review", new BrowserAction { Kind = ActionType.Scroll, DeltaY = 400 });
            }
            return Human(state, "没有唯一可用的发布按钮");
        }
        var publishText = publish.Text?.Trim() ?? "";
        if (publish.Role != "button") return Human(state, "发布按钮身份不明确，停止提交");
        if (scheduled)
        {
            if (publishText != "定时发布")
            {
                var labelAttempts = Number(state, "schedule_label_attempts");
                if (labelAttempts >= 12) return Human(state, "已设置定时时间但发布按钮未进入定时发布模式，已停止提交");
                state.Data["schedule_label_attempts"] = labelAttempts + 1;
                return Act(state, "review", Wait(250));
            }
            return CommitAfterOrderCheck(state, observation, "xhs.publish");
        }
        if (publishText is not ("发布" or "立即发布")) return Human(state, "发布按钮身份不明确，停止提交");
        return CommitAfterOrderCheck(state, observation, "xhs.publish");
    }

    private static string Mode(AdapterState state) => Text(state, "draft_mode") is { Length: > 0 } m ? m : "publish";

    private static bool HasCover(AdapterState state) => BoolData(state, "cover_required") || IntData(state, "cover_asset_index") >= 0 || Text(state, "cover_asset_path").Length > 0;

    private static int IntData(AdapterState state, string key) => long.TryParse(state.Data[key]?.ToJsonString(), out var l) ? (int)l : -1;

    private static bool HasLocation(AdapterState state) => Text(state, "location_name").Length > 0;

    private static AdapterDecision CoverStep(AdapterState state, Observation observation)
    {
        if (!HasCover(state)) return Act(state, NextOptionStageAfter(state, "cover"), Wait(0));
        if (BoolData(state, "cover_done") || VerifyCoverReadback(state, observation))
        {
            state.Data["cover_done"] = true;
            return Act(state, NextOptionStageAfter(state, "cover"), Wait(0));
        }
        var confirmAll = Unique(observation, "xhs.cover_confirm", false);
        if (confirmAll is null)
        {
            var trigger = Unique(observation, "xhs.cover_edit_trigger", true);
            if (trigger is null) return WaitOr(state, "cover", 300, 10);
            if (Number(state, "attempts") >= 6) return Human(state, "封面编辑弹窗未能打开，已停止");
            state.Data["attempts"] = Number(state, "attempts") + 1;
            return Act(state, "cover", new BrowserAction { Kind = ActionType.Click, Target = "xhs.cover_edit_trigger" });
        }

        state.Data["attempts"] = 0;
        var coverIndex = IntData(state, "cover_asset_index");
        if (coverIndex >= 0)
        {
            var items = SafeNodes(observation, "xhs.cover_item", true).ToList();
            var byAttr = items.Where(item => item.Attributes.GetValueOrDefault("data-cover-index") == coverIndex.ToString()).ToList();
            var candidate = byAttr.Count == 1 ? byAttr[0] : byAttr.Count == 0 ? items.ElementAtOrDefault(coverIndex) : null;
            if (candidate is null) return Human(state, "封面候选缩略图数量不足或不唯一，无法定位目标图片");
            if (!IsCoverCandidateSelected(candidate))
            {
                var pickAttempts = Number(state, "cover_pick_attempts");
                if (pickAttempts >= 3) return Human(state, "点击封面候选后未进入选中状态");
                state.Data["cover_pick_attempts"] = pickAttempts + 1;
                return Act(state, "cover", new BrowserAction { Kind = ActionType.Click, Target = IndexedTarget(observation, "xhs.cover_item", candidate) });
            }
        }
        else
        {
            var coverPath = Text(state, "cover_asset_path");
            if (coverPath.Length == 0) return Human(state, "缺少可读的视频封面图片路径");
            if (Number(state, "cover_upload_attempts") >= 2) return Human(state, "封面上传后未确认就绪");
            var uploadInput = observation.Elements.FirstOrDefault(e => e.Key == "xhs.cover_upload_input" && e.Safe && e.Enabled);
            if (uploadInput is not null && Number(state, "cover_uploaded_once") == 0)
            {
                state.Data["cover_upload_attempts"] = Number(state, "cover_upload_attempts") + 1;
                state.Data["cover_uploaded_once"] = 1;
                var uploadTarget = uploadInput.Visible ? "xhs.cover_upload_input" : null;
                if (uploadTarget is null) return Human(state, "封面上传控件不可见，需人工上传封面");
                return Act(state, "cover", new BrowserAction { Kind = ActionType.UploadFiles, Target = uploadTarget, Paths = [coverPath], TimeoutMs = 120_000 });
            }
        }

        var ratio = Text(state, "cover_crop_ratio");
        if (ratio.Length > 0)
        {
            var ratioNodes = SafeNodes(observation, "xhs.cover_ratio_option", true)
                .Where(node => (node.Attributes.GetValueOrDefault("data-cover-ratio") ?? (node.Text ?? "").Trim().Replace("\n", "", StringComparison.Ordinal)) == ratio).ToArray();
            if (ratioNodes.Length > 1) return Human(state, "封面比例选项不唯一");
            if (ratioNodes.Length == 0) return WaitOr(state, "cover", 250, 10);
            if (!IsOptionSelected(ratioNodes[0], allowActiveToken: true))
            {
                var ratioAttempts = Number(state, "cover_ratio_attempts");
                if (ratioAttempts >= 3) return Human(state, "封面比例选择后未生效");
                state.Data["cover_ratio_attempts"] = ratioAttempts + 1;
                return Act(state, "cover", new BrowserAction { Kind = ActionType.Click, Target = IndexedTarget(observation, "xhs.cover_ratio_option", ratioNodes[0]) });
            }
        }

        var confirm = Unique(observation, "xhs.cover_confirm", true);
        if (confirm is null) return Human(state, "封面确认按钮当前不可用，已停止");
        state.Data["cover_modal_confirmed"] = true;
        return Act(state, "cover_verify", new BrowserAction { Kind = ActionType.Click, Target = "xhs.cover_confirm", Committing = false });
    }

    private static AdapterDecision CoverVerifyStep(AdapterState state, Observation observation)
    {
        if (Unique(observation, "xhs.cover_confirm", false) is not null)
        {
            if (Number(state, "attempts") >= 3) return Human(state, "封面确认弹窗未关闭，无法确认封面设置结果");
            state.Data["attempts"] = Number(state, "attempts") + 1;
            var confirm = Unique(observation, "xhs.cover_confirm", true);
            return confirm is null ? WaitOr(state, "cover_verify", 250, 10) : Act(state, "cover_verify", new BrowserAction { Kind = ActionType.Click, Target = "xhs.cover_confirm" });
        }
        if (!VerifyCoverReadback(state, observation)) return WaitOr(state, "cover_verify", 300, 15);
        state.Data["cover_done"] = true;
        state.Data["attempts"] = 0;
        return Act(state, NextOptionStageAfter(state, "cover"), Wait(0));
    }

    private static bool VerifyCoverReadback(AdapterState state, Observation observation)
    {
        var current = observation.Elements.FirstOrDefault(e => e.Key == "xhs.cover_current" && e.Safe);
        if (current is null) return false;
        var coverIndex = IntData(state, "cover_asset_index");
        var indexAttr = current.Attributes.GetValueOrDefault("data-cover-index");
        // 真实页面没有 data-cover-index 属性：封面弹窗已关闭且已执行过确认时，以弹窗关闭 + 封面预览容器仍存在作为回退回读。
        if (indexAttr is null)
        {
            return BoolData(state, "cover_modal_confirmed");
        }
        if (coverIndex >= 0 && indexAttr != coverIndex.ToString()) return false;
        var ratio = Text(state, "cover_crop_ratio");
        var ratioAttr = current.Attributes.GetValueOrDefault("data-cover-ratio");
        if (ratio.Length > 0 && !string.IsNullOrWhiteSpace(ratioAttr) && ratioAttr != ratio) return false;
        return true;
    }

    private static bool IsCoverCandidateSelected(ElementSnapshot node) => IsOptionSelected(node, allowActiveToken: true);

    private static bool HasCollection(AdapterState state) => Text(state, "collection_name").Length > 0;

    private static string FirstLineOf(string? text) => (text ?? "").Split('\n')[0].Trim().TrimStart('#').Trim();

    private static AdapterDecision LocationStep(AdapterState state, Observation observation)
    {
        if (BoolData(state, "clear_location"))
        {
            var attachedChips = SafeNodes(observation, "xhs.location_chip", false).Where(c => !string.IsNullOrWhiteSpace(c.Text)).ToArray();
            if (attachedChips.Length == 0) return Act(state, NextOptionStageAfter(state, "location"), Wait(0));
            var removeBtn = Unique(observation, "xhs.location_remove", true);
            if (removeBtn is null)
            {
                // 线上 clearable 清除图标仅在鼠标悬停到 select 上时渲染：先 hover 触发器再读清除按钮。
                var locTrigger = SafeNodes(observation, "xhs.location_add_trigger", false).FirstOrDefault();
                if (locTrigger is not null && locTrigger.Visible && Number(state, "location_hover_attempts") < 4)
                {
                    state.Data["location_hover_attempts"] = Number(state, "location_hover_attempts") + 1;
                    return Act(state, "location", new BrowserAction { Kind = ActionType.Hover, Target = "xhs.location_add_trigger", DurationMs = 350 });
                }
                if (locTrigger is not null && !locTrigger.Visible && Number(state, "location_hover_attempts") < 8)
                {
                    state.Data["location_hover_attempts"] = Number(state, "location_hover_attempts") + 1;
                    return Act(state, "location", new BrowserAction { Kind = ActionType.Scroll, DeltaY = 300 });
                }
            }
            if (removeBtn is null) return Human(state, "已挂地点未找到唯一可点击的移除控件");
            if (Number(state, "location_chip_clear_attempts") >= 4) return Human(state, "多次移除后地点标签仍存在");
            state.Data["location_chip_clear_attempts"] = Number(state, "location_chip_clear_attempts") + 1;
            return Act(state, "location", new BrowserAction { Kind = ActionType.Click, Target = "xhs.location_remove" });
        }
        var expected = Text(state, "location_name");
        if (expected.Length == 0) return Act(state, NextOptionStageAfter(state, "location"), Wait(0));
        var chips = SafeNodes(observation, "xhs.location_chip", false).Where(c => !string.IsNullOrWhiteSpace(c.Text)).ToArray();
        if (chips.Any(chip => (chip.Text ?? "").Contains(expected, StringComparison.Ordinal)))
            return Act(state, NextOptionStageAfter(state, "location"), Wait(0));
        if (chips.Length > 0) return Human(state, "页面已挂其他地点，未覆盖，需人工核对");

        var input = Unique(observation, "xhs.location_search_input", true);
        if (input is null)
        {
            var trigger = SafeNodes(observation, "xhs.location_add_trigger", false).FirstOrDefault();
            if (trigger is null) return Human(state, "未找到添加地点入口按钮");
            if (Number(state, "attempts") >= 6) return Human(state, "地点搜索面板未能打开");
            state.Data["attempts"] = Number(state, "attempts") + 1;
            if (!trigger.Visible)
                return Act(state, "location", new BrowserAction { Kind = ActionType.Scroll, DeltaY = 300 });
            return Act(state, "location", new BrowserAction { Kind = ActionType.Click, Target = "xhs.location_add_trigger" });
        }

        var current = input.Value ?? "";
        if (!string.Equals(current.Trim(), expected, StringComparison.Ordinal))
        {
            var inputAttempts = Number(state, "location_input_attempts");
            if (inputAttempts >= 4) return Human(state, "地点关键词写入后未正确回显");
            state.Data["location_input_attempts"] = inputAttempts + 1;
            state.Data["location_empty_wait"] = 0UL;
            return Act(state, "location", new BrowserAction { Kind = ActionType.PasteText, Target = "xhs.location_search_input", Text = expected });
        }

        var candidates = SafeNodes(observation, "xhs.location_candidate", true).ToList();
        var exact = candidates.Where(c => FirstLineOf(c.Text).Equals(expected, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 1) return Human(state, "地点候选存在多个同名结果，无法唯一确定，已停止选择");
        if (exact.Count == 1)
        {
            var target = IndexedTarget(observation, "xhs.location_candidate", exact[0]);
            return Act(state, "location_verify", new BrowserAction { Kind = ActionType.Click, Target = target, Committing = false });
        }

        var emptyWait = Number(state, "location_empty_wait");
        if (emptyWait >= 15) return Act(state, "location_clear", Wait(0));
        state.Data["location_empty_wait"] = emptyWait + 1;
        return Act(state, "location", Wait(300));
    }

    private static AdapterDecision LocationClearStep(AdapterState state, Observation observation)
    {
        var input = Unique(observation, "xhs.location_search_input", true);
        var value = input?.Value ?? "";
        if (value.Length == 0)
        {
            var bodyNow = Field(observation, "xhs.body")?.Value ?? "";
            var expectedBody = Text(state, "filled_body").Length > 0 ? Text(state, "filled_body") : Text(state, "body");
            var topicOk = TopicNodes(observation).Count == (int)Number(state, "topic_count");
            if (Normalize(bodyNow) != Normalize(expectedBody) || !topicOk)
                return Human(state, "地点搜索清理后正文或话题节点与原记录不一致，请立即人工核对");
            return Human(state, "未找到匹配的地点候选，已安全清空地点搜索词并停止（正文与话题已核验未受影响）");
        }
        if (Number(state, "location_clear_attempts") >= 5) return Human(state, "地点搜索词未能安全清空，需人工核对（未点击发布）");
        state.Data["location_clear_attempts"] = Number(state, "location_clear_attempts") + 1;
        return Act(state, "location_clear", new BrowserAction { Kind = ActionType.KeyPress, Key = "Backspace", Repeat = value.Length });
    }

    private static AdapterDecision LocationVerifyStep(AdapterState state, Observation observation)
    {
        var expected = Text(state, "location_name");
        var attached = SafeNodes(observation, "xhs.location_chip", false).Any(chip => (chip.Text ?? "").Contains(expected, StringComparison.Ordinal));
        if (attached)
        {
            if (Unique(observation, "xhs.location_search_input", true) is not null && Number(state, "location_esc_sent") == 0)
            {
                state.Data["location_esc_sent"] = 1;
                return Act(state, "location_verify", new BrowserAction { Kind = ActionType.KeyPress, Key = "Escape" });
            }
            return Act(state, NextOptionStageAfter(state, "location"), Wait(0));
        }
        return WaitOr(state, "location_verify", 300, 15);
    }

    private static bool CollectionChipAttached(AdapterState state, Observation observation) =>
        SafeNodes(observation, "xhs.collection_selected", false).Any(chip => (chip.Text ?? "").Contains(Text(state, "collection_name"), StringComparison.Ordinal));

    private static AdapterDecision CollectionStep(AdapterState state, Observation observation)
    {
        var name = Text(state, "collection_name");
        if (name.Length == 0 || CollectionChipAttached(state, observation)) return Act(state, NextOptionStageAfter(state, "collection"), Wait(0));

        if (BoolData(state, "create_new_collection"))
        {
            var nameInput = Unique(observation, "xhs.collection_name_input", true);
            if (nameInput is not null)
            {
                if ((nameInput.Value ?? "") != name)
                {
                    if (Number(state, "collection_name_attempts") >= 4) return Human(state, "新建合集名称写入后未回显");
                    state.Data["collection_name_attempts"] = Number(state, "collection_name_attempts") + 1;
                    return Act(state, "collection", new BrowserAction { Kind = ActionType.PasteText, Target = "xhs.collection_name_input", Text = name });
                }
                var desc = Text(state, "collection_description");
                var descInput = Unique(observation, "xhs.collection_desc_input", true);
                if (desc.Length > 0 && descInput is not null && (descInput.Value ?? "") != desc)
                {
                    if (Number(state, "collection_desc_attempts") >= 3) return Human(state, "新建合集简介写入后未回显");
                    state.Data["collection_desc_attempts"] = Number(state, "collection_desc_attempts") + 1;
                    return Act(state, "collection", new BrowserAction { Kind = ActionType.PasteText, Target = "xhs.collection_desc_input", Text = desc });
                }
                var createSubmit = Unique(observation, "xhs.collection_create_submit", true);
                if (createSubmit is null) return Human(state, "创建合集确认按钮当前不可用");
                // 创建合集是配置写操作，绝不带 Committing（最终发布保护标记）。
                return Act(state, "collection_verify", new BrowserAction { Kind = ActionType.Click, Target = "xhs.collection_create_submit", Committing = false });
            }

            if (Unique(observation, "xhs.collection_new_trigger", true) is { } newTrigger)
            {
                if (Number(state, "attempts") >= 5) return Human(state, "新建合集表单未能打开");
                state.Data["attempts"] = Number(state, "attempts") + 1;
                return Act(state, "collection", new BrowserAction { Kind = ActionType.Click, Target = "xhs.collection_new_trigger" });
            }
            return ClickCollectionTrigger(state, observation);
        }

        var options = SafeNodes(observation, "xhs.collection_option", true).ToList();
        var panelOpen = options.Count > 0 || Unique(observation, "xhs.collection_new_trigger", false) is not null;
        if (panelOpen)
        {
            var exact = options.Where(option =>
                option.Attributes.GetValueOrDefault("data-collection-name") == name ||
                FirstLineOf(option.Text).Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (exact.Count > 1) return Human(state, "平台存在多个同名合集，无法唯一选择");
            if (exact.Count == 1)
            {
                var target = IndexedTarget(observation, "xhs.collection_option", exact[0]);
                return Act(state, "collection_verify", new BrowserAction { Kind = ActionType.Click, Target = target, Committing = false });
            }
            return WaitOr(state, "collection", 300, 12);
        }
        return ClickCollectionTrigger(state, observation);
    }

    private static AdapterDecision ClickCollectionTrigger(AdapterState state, Observation observation)
    {
        var trigger = SafeNodes(observation, "xhs.collection_trigger", false).FirstOrDefault();
        if (trigger is null) return Human(state, "未找到选择合集入口");
        if (Number(state, "attempts") >= 6) return Human(state, "合集选择面板未能打开");
        state.Data["attempts"] = Number(state, "attempts") + 1;
        if (!trigger.Visible)
            return Act(state, "collection", new BrowserAction { Kind = ActionType.Scroll, DeltaY = 300 });
        return Act(state, "collection", new BrowserAction { Kind = ActionType.Click, Target = "xhs.collection_trigger" });
    }

    private static AdapterDecision CollectionVerifyStep(AdapterState state, Observation observation)
    {
        if (CollectionChipAttached(state, observation)) return Act(state, NextOptionStageAfter(state, "collection"), Wait(0));

        var name = Text(state, "collection_name");
        var exact = SafeNodes(observation, "xhs.collection_option", true)
            .Where(option => option.Attributes.GetValueOrDefault("data-collection-name") == name || FirstLineOf(option.Text).Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1 && Number(state, "collection_auto_select") == 0)
        {
            state.Data["collection_auto_select"] = 1;
            return Act(state, "collection_verify", new BrowserAction { Kind = ActionType.Click, Target = IndexedTarget(observation, "xhs.collection_option", exact[0]) });
        }
        return WaitOr(state, "collection_verify", 300, 12);
    }

    private static readonly string[] OptionStageOrder = ["cover", "location", "collection", "visibility", "declarations", "schedule"];

    private static bool IsOptionStageNeeded(AdapterState state, string stage) => stage switch
    {
        "cover" => HasCover(state),
        "location" => HasLocation(state) || BoolData(state, "clear_location"),
        "collection" => HasCollection(state),
        "visibility" => HasVisibility(state),
        "declarations" => HasDeclarations(state),
        "schedule" => HasSchedule(state) && Mode(state) != "save_only",
        _ => false,
    };

    private static string FirstNeededOptionStage(AdapterState state)
    {
        foreach (var stage in OptionStageOrder)
            if (IsOptionStageNeeded(state, stage)) return stage;
        return "review";
    }

    private static string NextOptionStageAfter(AdapterState state, string current)
    {
        var idx = Array.IndexOf(OptionStageOrder, current);
        for (var i = idx + 1; i < OptionStageOrder.Length; i++)
            if (IsOptionStageNeeded(state, OptionStageOrder[i])) return OptionStageOrder[i];
        return "review";
    }

    private static bool HasVisibility(AdapterState state) => Text(state, "visibility").Length > 0;

    private static bool HasDeclarations(AdapterState state) =>
        BoolData(state, "original_declaration") || BoolData(state, "ai_declaration") || Text(state, "repost_source").Length > 0;

    private static bool BoolData(AdapterState state, string key) => state.Data[key]?.GetValue<bool>() == true;

    private static AdapterDecision VisibilityStep(AdapterState state, Observation observation)
    {
        var expected = Text(state, "visibility");
        if (expected.Length == 0) return Act(state, NextOptionStageAfter(state, "visibility"), Wait(0));
        var visibleOptions = SafeNodes(observation, "xhs.visibility_option", true).Where(node => MatchesVisibilityLabel(node.Text, expected)).ToArray();
        var trigger = Unique(observation, "xhs.visibility_trigger", true);

        if (visibleOptions.Length > 1) return Human(state, "目标可见范围选项不唯一");
        if (visibleOptions.Length == 1)
        {
            if (IsOptionSelected(visibleOptions[0])) return Act(state, NextOptionStageAfter(state, "visibility"), Wait(0));
            if (Number(state, "attempts") >= 8) return Human(state, "可见范围选择后回读仍不一致");
            state.Data["attempts"] = Number(state, "attempts") + 1;
            return Act(state, "visibility", new BrowserAction { Kind = ActionType.Click, Target = IndexedTarget(observation, "xhs.visibility_option", visibleOptions[0]) });
        }

        // 弹层未展开或已收起：先看触发器摘要是否已符合预期
        if (trigger is not null && MatchesVisibilityLabel(trigger.Text, expected))
            return Act(state, NextOptionStageAfter(state, "visibility"), Wait(0));
        trigger ??= SafeNodes(observation, "xhs.visibility_trigger", false).FirstOrDefault();
        if (trigger is not null)
        {
            if (Number(state, "attempts") >= 8) return Human(state, "无法打开或确认可见范围选择弹层");
            state.Data["attempts"] = Number(state, "attempts") + 1;
            if (!trigger.Visible)
                return Act(state, "visibility", new BrowserAction { Kind = ActionType.Scroll, DeltaY = 300 });
            return Act(state, "visibility", new BrowserAction { Kind = ActionType.Click, Target = "xhs.visibility_trigger" });
        }
        return Human(state, "页面未找到可见范围设置控件，已停止提交");
    }

    private static AdapterDecision DeclarationsStep(AdapterState state, Observation observation)
    {
        var nextStep = NextOptionStageAfter(state, "declarations");
        var realControl = observation.Elements.FirstOrDefault(e => e.Key == "xhs.declaration_control" && e.Safe);
        if (realControl is not null) return RealDeclarationsStep(state, observation, realControl, nextStep);

        if (Unique(observation, "xhs.declaration_confirm", true) is not null)
            return Act(state, "declarations", new BrowserAction { Kind = ActionType.Click, Target = "xhs.declaration_confirm", Committing = false });
        if (BoolData(state, "original_declaration"))
        {
            var switches = SafeNodes(observation, "xhs.original_switch", true).ToArray();
            var allSwitches = observation.Elements.Count(e => e.Key == "xhs.original_switch");
            if (allSwitches != 1 || switches.Length != 1) return Human(state, "原创声明开关不可用或不唯一");
            var isOn = ReadSwitchOn(switches[0]);
            if (isOn is null) return Human(state, "原创声明开关状态无法确认");
            if (!isOn.Value)
            {
                if (Number(state, "attempts") >= 5) return Human(state, "原创声明勾选后状态未生效");
                state.Data["attempts"] = Number(state, "attempts") + 1;
                return Act(state, "declarations", new BrowserAction { Kind = ActionType.Click, Target = "xhs.original_switch" });
            }
        }

        if (BoolData(state, "ai_declaration"))
        {
            var candidates = SafeNodes(observation, "xhs.ai_declaration_option", true)
                .Where(node => (node.Text ?? "").Contains("AI", StringComparison.OrdinalIgnoreCase) || (node.Text ?? "").Contains("人工智能", StringComparison.Ordinal)).ToArray();
            if (candidates.Length > 1) return Human(state, "AI 生成内容声明选项不唯一");
            if (candidates.Length == 0)
            {
                if (Number(state, "attempts") >= 6) return Human(state, "未找到 AI 生成内容声明选项");
                state.Data["attempts"] = Number(state, "attempts") + 1;
                var trigger = Unique(observation, "xhs.declaration_add_trigger", true);
                if (trigger is not null) return Act(state, "declarations", new BrowserAction { Kind = ActionType.Click, Target = "xhs.declaration_add_trigger" });
                return Act(state, "declarations", Wait(300));
            }
            var option = candidates[0];
            if (!IsOptionSelected(option))
            {
                if (Number(state, "attempts") >= 6) return Human(state, "AI 生成内容声明勾选后未生效");
                state.Data["attempts"] = Number(state, "attempts") + 1;
                return Act(state, "declarations", new BrowserAction { Kind = ActionType.Click, Target = IndexedTarget(observation, "xhs.ai_declaration_option", option) });
            }
        }

        var repost = Text(state, "repost_source");
        if (repost.Length > 0)
        {
            var input = Unique(observation, "xhs.repost_input", true);
            if (input is null) return WaitOr(state, "declarations", 300, 10);
            if (input.Value == repost) return Act(state, nextStep, Wait(0));
            if (Number(state, "attempts") >= 5) return Human(state, "转载来源写入后回读不符");
            state.Data["attempts"] = Number(state, "attempts") + 1;
            return Act(state, "declarations", new BrowserAction { Kind = ActionType.PasteText, Target = "xhs.repost_input", Text = repost });
        }

        return Act(state, nextStep, Wait(0));
    }

    /// <summary>真实小红书创作页的内容声明结构：AI 声明与转载来源走下拉选择（选中后下拉收起、以触发器文本回读），转载会弹「来源媒体」输入框。</summary>
    private static AdapterDecision RealDeclarationsStep(AdapterState state, Observation observation, ElementSnapshot control, string nextStep)
    {
        if (BoolData(state, "original_declaration"))
        {
            if (SafeNodes(observation, "xhs.original_agree_checkbox", true).FirstOrDefault() is { } agreeBox)
            {
                if (Number(state, "original_agree_attempts") >= 8) return Human(state, "原创声明协议勾选后确认按钮未就绪");
                state.Data["original_agree_attempts"] = Number(state, "original_agree_attempts") + 1;
                return Act(state, "declarations", new BrowserAction { Kind = ActionType.Click, Target = IndexedTarget(observation, "xhs.original_agree_checkbox", agreeBox), Committing = false });
            }

            var switches = SafeNodes(observation, "xhs.original_switch", true).ToArray();
            if (switches.Length != 1) return Human(state, "原创声明开关不可用或不唯一");
            var isOn = ReadSwitchOn(switches[0]);
            if (isOn is null) return Human(state, "原创声明开关状态无法确认");
            if (!isOn.Value)
            {
                if (Number(state, "original_switch_attempts") >= 6) return Human(state, "原创声明勾选后状态未生效");
                state.Data["original_switch_attempts"] = Number(state, "original_switch_attempts") + 1;
                return Act(state, "declarations", new BrowserAction { Kind = ActionType.Click, Target = "xhs.original_switch", Committing = false });
            }
        }

        if (BoolData(state, "ai_declaration") && !(control.Text ?? "").Contains("AI", StringComparison.OrdinalIgnoreCase))
        {
            var visibleOptions = SafeNodes(observation, "xhs.ai_declaration_option", true)
                .Where(node => (node.Text ?? "").Contains("AI", StringComparison.OrdinalIgnoreCase) || (node.Text ?? "").Contains("人工智能", StringComparison.Ordinal)).ToArray();
            if (visibleOptions.Length > 1) return Human(state, "AI 生成内容声明选项不唯一");
            if (visibleOptions.Length == 1)
            {
                if (Number(state, "ai_option_attempts") >= 5) return Human(state, "AI 生成内容声明勾选后未生效");
                state.Data["ai_option_attempts"] = Number(state, "ai_option_attempts") + 1;
                return Act(state, "declarations", new BrowserAction { Kind = ActionType.Click, Target = IndexedTarget(observation, "xhs.ai_declaration_option", visibleOptions[0]), Committing = false });
            }
            return OpenDeclarationDropdown(state, observation, "AI 生成内容声明下拉未能打开");
        }

        var repost = Text(state, "repost_source");
        if (repost.Length > 0)
        {
            var input = Unique(observation, "xhs.repost_input", true);
            if (input is not null)
            {
                if (!string.Equals(input.Value, repost, StringComparison.Ordinal))
                {
                    if (Number(state, "repost_paste_attempts") >= 5) return Human(state, "转载来源写入后回读不符");
                    state.Data["repost_paste_attempts"] = Number(state, "repost_paste_attempts") + 1;
                    return Act(state, "declarations", new BrowserAction { Kind = ActionType.PasteText, Target = "xhs.repost_input", Text = repost, Committing = false });
                }
                var modalConfirm = Unique(observation, "xhs.declaration_confirm", true);
                if (modalConfirm is null) return WaitOr(state, "declarations", 300, 10);
                state.Data["repost_confirmed_value"] = repost;
                return Act(state, "declarations", new BrowserAction { Kind = ActionType.Click, Target = IndexedTarget(observation, "xhs.declaration_confirm", modalConfirm), Committing = false });
            }

            if (!string.Equals(Text(state, "repost_confirmed_value"), repost, StringComparison.Ordinal))
            {
                var visibleOptions = SafeNodes(observation, "xhs.ai_declaration_option", true).ToArray();
                var repostLeaf = visibleOptions.Where(o => (o.Text ?? "").Contains("来源转载", StringComparison.Ordinal)).ToArray();
                if (repostLeaf.Length == 1)
                {
                    if (Number(state, "repost_menu_attempts") >= 8) return Human(state, "来源转载子菜单点击未生效");
                    state.Data["repost_menu_attempts"] = Number(state, "repost_menu_attempts") + 1;
                    return Act(state, "declarations", new BrowserAction { Kind = ActionType.Click, Target = IndexedTarget(observation, "xhs.ai_declaration_option", repostLeaf[0]), Committing = false });
                }
                var sourceMenu = visibleOptions.Where(o => (o.Text ?? "").Contains("内容来源声明", StringComparison.Ordinal)).ToArray();
                if (sourceMenu.Length == 1)
                {
                    if (Number(state, "repost_menu_attempts") >= 8) return Human(state, "内容来源声明菜单点击未生效");
                    state.Data["repost_menu_attempts"] = Number(state, "repost_menu_attempts") + 1;
                    return Act(state, "declarations", new BrowserAction { Kind = ActionType.Click, Target = IndexedTarget(observation, "xhs.ai_declaration_option", sourceMenu[0]), Committing = false });
                }
                return OpenDeclarationDropdown(state, observation, "转载来源选择下拉未能打开");
            }
        }

        return Act(state, nextStep, Wait(0));
    }

    private static AdapterDecision OpenDeclarationDropdown(AdapterState state, Observation observation, string failureMessage)
    {
        if (Number(state, "decl_dropdown_attempts") >= 8) return Human(state, failureMessage);
        state.Data["decl_dropdown_attempts"] = Number(state, "decl_dropdown_attempts") + 1;
        var trigger = SafeNodes(observation, "xhs.declaration_add_trigger", false).FirstOrDefault();
        if (trigger is null) return Human(state, "未找到内容类型声明入口");
        if (!trigger.Visible)
            return Act(state, "declarations", new BrowserAction { Kind = ActionType.Scroll, DeltaY = 250 });
        return Act(state, "declarations", new BrowserAction { Kind = ActionType.Click, Target = IndexedTarget(observation, "xhs.declaration_add_trigger", trigger), Committing = false });
    }

    private static AdapterDecision? EnsureVisibilityAndDeclarationsMatch(AdapterState state, Observation observation)
    {
        var realControl = observation.Elements.FirstOrDefault(e => e.Key == "xhs.declaration_control" && e.Safe);
        if (HasVisibility(state))
        {
            var expected = Text(state, "visibility");
            var matching = observation.Elements.Where(e => e.Key == "xhs.visibility_option" && e.Safe && MatchesVisibilityLabel(e.Text, expected)).ToArray();
            var trigger = Unique(observation, "xhs.visibility_trigger", true);
            var selectedMatch = matching.Length == 1 && IsOptionSelected(matching[0]);
            var triggerMatch = trigger is not null && MatchesVisibilityLabel(trigger.Text, expected);
            if (!selectedMatch && !triggerMatch) return Human(state, "提交前可见范围与目标不符");
        }
        if (BoolData(state, "original_declaration"))
        {
            var switches = observation.Elements.Where(e => e.Key == "xhs.original_switch").ToArray();
            if (switches.Length != 1 || ReadSwitchOn(switches[0]) != true) return Human(state, "提交前原创声明未生效");
        }
        if (BoolData(state, "ai_declaration"))
        {
            if (realControl is not null)
            {
                if (!(realControl.Text ?? "").Contains("AI", StringComparison.OrdinalIgnoreCase))
                    return Human(state, "提交前 AI 生成内容声明未生效");
            }
            else
            {
                var selectedCount = SafeNodes(observation, "xhs.ai_declaration_option", false)
                    .Count(node => ((node.Text ?? "").Contains("AI", StringComparison.OrdinalIgnoreCase) || (node.Text ?? "").Contains("人工智能", StringComparison.Ordinal)) && IsOptionSelected(node));
                if (selectedCount != 1) return Human(state, "提交前 AI 生成内容声明未生效");
            }
        }
        var repost = Text(state, "repost_source");
        if (repost.Length > 0)
        {
            var repostMatched = realControl is not null
                ? (string.Equals(Text(state, "repost_confirmed_value"), repost, StringComparison.Ordinal) &&
                   !observation.Elements.Any(e => e.Key == "xhs.repost_input" && e.Safe && e.Visible)) ||
                  string.Equals(Unique(observation, "xhs.repost_input", false)?.Value, repost, StringComparison.Ordinal)
                : string.Equals(Unique(observation, "xhs.repost_input", false)?.Value, repost, StringComparison.Ordinal);
            if (!repostMatched) return Human(state, "提交前转载来源与目标不符");
        }
        return null;
    }

    private static bool IsOptionSelected(ElementSnapshot node, bool allowActiveToken = false)
    {
        if (node.Attributes.GetValueOrDefault("aria-checked") == "true") return true;
        if (node.Attributes.GetValueOrDefault("data-checked") == "true") return true;
        // 必须按空格分词匹配 token：真实开关关态类名为 unchecked，子串 Contains("checked") 会把关态误判为开。
        return HasClassToken(node, "checked", "selected", "is-checked", "is-selected", "--color-primary") ||
            (allowActiveToken && HasClassToken(node, "active", "is-active"));
    }

    private static bool HasClassToken(ElementSnapshot node, params string[] tokens)
    {
        var cls = node.Attributes.GetValueOrDefault("class");
        if (string.IsNullOrWhiteSpace(cls)) return false;
        var parts = cls.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return tokens.Any(t => parts.Contains(t, StringComparer.OrdinalIgnoreCase));
    }

    private static bool MatchesVisibilityLabel(string? text, string visibility)
    {
        var value = text ?? "";
        return visibility switch
        {
            "public" => value.Contains("公开", StringComparison.Ordinal) && !value.Contains("不公开", StringComparison.Ordinal),
            "private" => value.Contains("仅自己", StringComparison.Ordinal),
            "friends" => value.Contains("好友可见", StringComparison.Ordinal),
            _ => false,
        };
    }

    private static bool HasSchedule(AdapterState state) => Text(state, "schedule_display").Length > 0;

    private static bool IsScheduledSubmitLabel(Observation observation) =>
        Unique(observation, "xhs.publish", true)?.Text?.Trim() == "定时发布" ||
        Unique(observation, "xhs.publish_host", true)?.Attributes.GetValueOrDefault("submit-text") == "定时发布";

    private static string NormalizeScheduleText(string? value) => PlatformScheduleTime.NormalizeDisplay(value);

    private static AdapterDecision ScheduleSetup(AdapterState state, Observation observation)
    {
        var expected = Text(state, "schedule_display");
        if (expected.Length == 0) return Act(state, "review", Wait(0));
        var switches = observation.Elements.Where(e => e.Key == "xhs.schedule_switch").ToArray();
        if (switches.Length > 1) return Human(state, "页面存在多个定时开关，无法设置定时发布");
        var input = Unique(observation, "xhs.schedule_input", true);

        if (input is not null && NormalizeScheduleText(input.Value ?? input.Text) == expected && IsScheduledSubmitLabel(observation))
            return Act(state, "review", Wait(0));

        if (switches.Length == 0) return Human(state, "未找到可操作的定时发布开关，无法设置定时时间");
        var node = switches[0];
        var isOn = ReadSwitchOn(node);
        if (isOn is null) return Human(state, "定时开关开启状态无法确认，无法设置定时时间");
        if (!isOn.Value)
        {
            var attempts = Number(state, "schedule_switch_attempts");
            if (attempts >= 6) return Human(state, "开启定时发布开关超时，需人工核对");
            state.Data["schedule_switch_attempts"] = attempts + 1;
            if (!node.Visible || !node.Enabled || !node.Safe)
                return Act(state, "schedule", new BrowserAction { Kind = ActionType.Scroll, DeltaY = 300 });
            return Act(state, "schedule", new BrowserAction { Kind = ActionType.Click, Target = "xhs.schedule_switch" });
        }

        if (input is null) return ScheduleWait(state, "定时时间输入框未出现");
        if (!input.Enabled || !input.Safe) return Human(state, "定时时间输入框当前不可操作");
        if (NormalizeScheduleText(input.Value ?? input.Text) != expected)
        {
            var fillAttempts = Number(state, "schedule_fill_attempts");
            if (fillAttempts >= 4) return Human(state, "定时时间写入后回读与目标不符，已停止提交");
            state.Data["schedule_fill_attempts"] = fillAttempts + 1;
            state.Data["schedule_wait_attempts"] = 0;
            return Act(state, "schedule", new BrowserAction { Kind = ActionType.PasteText, Target = "xhs.schedule_input", Text = expected });
        }
        return ScheduleWait(state, "定时发布模式尚未生效");
    }

    private static AdapterDecision ScheduleWait(AdapterState state, string reason)
    {
        var attempts = Number(state, "schedule_wait_attempts");
        if (attempts >= 20) return Human(state, "等待定时设置生效超时：" + reason);
        state.Data["schedule_wait_attempts"] = attempts + 1;
        return Act(state, "schedule", Wait(250));
    }

    private static AdapterDecision? EnsureExpectedScheduleMode(AdapterState state, Observation observation)
    {
        var expected = Text(state, "schedule_display");
        var switches = observation.Elements.Where(e => e.Key == "xhs.schedule_switch").ToArray();
        if (switches.Length > 1) return Human(state, "页面存在多个定时开关，无法确认定时状态");
        if (switches.Length == 1 && ReadSwitchOn(switches[0]) != true)
            return Human(state, "提交前定时开关未保持开启，已停止提交");
        var input = Unique(observation, "xhs.schedule_input", true);
        if (input is not null && NormalizeScheduleText(input.Value ?? input.Text) != expected)
            return Human(state, "提交前定时时间与目标定时时间不符，已停止提交");
        return null;
    }

    private static AdapterDecision SaveDraftReview(AdapterState state, Observation observation)
    {
        var save = Unique(observation, "xhs.save_draft", true);
        if (save is null) return Human(state, "未找到唯一且身份明确的保存草稿按钮，已停止");
        if (save.Attributes.ContainsKey("save-text") || save.Role != "button")
        {
            // 真实页面按钮位于 closed shadow 内：宿主 xhs-publish-btn 的 save-text 属性标识暂存文案，坐标点击由执行器投影到左侧白按钮。
            var hostSaveText = (save.Attributes.GetValueOrDefault("save-text") ?? "").Trim();
            if (hostSaveText is not ("暂存离开" or "保存草稿" or "保存为草稿"))
                return Human(state, "未找到唯一且身份明确的保存草稿按钮，已停止");
            return Act(state, "save_draft_confirm", new BrowserAction { Kind = ActionType.Click, Target = "xhs.save_draft", Committing = false });
        }
        if (save.Text?.Trim() is not ("暂存离开" or "保存草稿" or "保存为草稿"))
            return Human(state, "未找到唯一且身份明确的保存草稿按钮，已停止");
        // 非最终发布提交：Committing=false，绝不写入最终提交防重标记。
        return Act(state, "save_draft_confirm", new BrowserAction { Kind = ActionType.Click, Target = "xhs.save_draft", Committing = false });
    }

    private static AdapterDecision SaveDraftConfirmStep(AdapterState state, Observation observation)
    {
        var toast = Unique(observation, "xhs.draft_saved", true);
        var toastText = toast?.Text?.Trim() ?? "";
        if ((toastText.Contains("草稿", StringComparison.Ordinal) && (toastText.Contains("成功", StringComparison.Ordinal) || toastText.Contains("已保存", StringComparison.Ordinal))) ||
            toastText.Contains("保存成功", StringComparison.Ordinal))
        {
            return AdapterDecision.Succeeded(state, "已保存到小红书平台草稿箱（未发布）");
        }
        var successText = Unique(observation, "xhs.success", true)?.Text ?? "";
        if (observation.Url.Contains("/publish/success", StringComparison.Ordinal) || successText.Contains("发布成功", StringComparison.Ordinal))
            return Human(state, "点击保存草稿后页面却进入发布成功状态，请立即人工核对是否误发布");
        return WaitOr(state, "save_draft_confirm", 500, 20);
    }

    private static AdapterDecision RestoreDraftStep(AdapterState state, Observation observation)
    {
        if (ReadStoredAccount(observation) is null || (ExpectedAccount(state) is { } expAcc && ReadStoredAccount(observation) != expAcc))
            return Human(state, "恢复草稿前无法确认当前页面登录账号与目标账号一致，已停止");
        var draftBoxOpenAlready = SafeNodes(observation, "xhs.draft_box_item", true).Count > 0;
        var curTitle = Field(observation, "xhs.title")?.Value ?? "";
        var curBody = Field(observation, "xhs.body")?.Value ?? "";
        if (!draftBoxOpenAlready && (Normalize(curTitle).Length > 0 && Normalize(curTitle) != Normalize(Text(state, "restore_title"))))
            return Human(state, "发布页面已有其他草稿内容，未点击草稿箱覆盖");
        if (!draftBoxOpenAlready && curBody.Trim().Length > 0 && !Normalize(curBody).StartsWith(Normalize(Text(state, "restore_body"))))
            return Human(state, "发布页面已有未确认正文内容，未点击草稿箱恢复");
        var expectedTitle = Text(state, "restore_title");
        var currentTitle = Field(observation, "xhs.title")?.Value ?? "";
        var currentBody = Field(observation, "xhs.body")?.Value ?? "";
        if (!string.IsNullOrWhiteSpace(currentTitle) && currentTitle.Trim() == expectedTitle.Trim())
            return Act(state, "restore_verify", Wait(0));

        var items = SafeNodes(observation, "xhs.draft_box_item", true).ToArray();
        if (items.Length == 0)
        {
            var trigger = Unique(observation, "xhs.draft_box_trigger", true);
            if (trigger is null) return Human(state, "未找到草稿箱入口按钮");
            if (Number(state, "attempts") >= 5) return Human(state, "无法打开平台草稿箱列表");
            state.Data["attempts"] = Number(state, "attempts") + 1;
            return Act(state, "restore_open", new BrowserAction { Kind = ActionType.Click, Target = "xhs.draft_box_trigger" });
        }

        var probe = expectedTitle.Length > 0 ? expectedTitle : Text(state, "restore_body");
        var compactProbe = CompactText(probe);
        var matching = items.Where(item => CompactText(item.Text ?? "").Contains(compactProbe, StringComparison.Ordinal)).ToArray();
        if (matching.Length > 1) return Human(state, "草稿箱中匹配草稿不唯一，无法确定恢复目标");
        if (matching.Length == 0) return WaitOr(state, "restore_open", 400, 15);
        var item = matching[0];
        // 线上草稿项整行无 click 回调，恢复入口是项内文本为「编辑」的按钮（同项还有「删除」，必须精确区分）。
        var rowRect = item.Bounds;
        var editButtons = SafeNodes(observation, "xhs.draft_box_edit", true)
            .Where(b => (b.Text ?? "").Trim() == "编辑" &&
                        b.Bounds.X >= rowRect.X - 2 && b.Bounds.X + b.Bounds.Width <= rowRect.X + rowRect.Width + 2 &&
                        b.Bounds.Y >= rowRect.Y - 2 && b.Bounds.Y + b.Bounds.Height <= rowRect.Y + rowRect.Height + 2)
            .ToList();
        var restoreTarget = editButtons.Count == 1
            ? IndexedTarget(observation, "xhs.draft_box_edit", editButtons[0])
            : IndexedTarget(observation, "xhs.draft_box_item", item);
        return Act(state, "restore_verify", new BrowserAction { Kind = ActionType.Click, Target = restoreTarget, Committing = false });
    }

    private static AdapterDecision RestoreVerifyStep(AdapterState state, Observation observation)
    {
        var expectedTitle = Text(state, "restore_title").Trim();
        var expectedBody = Text(state, "restore_body").Trim();
        var expectedImages = (int)Number(state, "restore_image_count");
        var actualTitle = (Field(observation, "xhs.title")?.Value ?? "").Trim();
        var actualBody = (Field(observation, "xhs.body")?.Value ?? "").Trim();

        if (actualTitle.Length == 0 || PreviewCount(observation) < expectedImages)
            return WaitOr(state, "restore_verify", 300, 20);

        if ((expectedTitle.Length > 0 && Normalize(actualTitle) != Normalize(expectedTitle)) ||
            (expectedBody.Length > 0 && Normalize(actualBody) != Normalize(expectedBody)) ||
            PreviewCount(observation) != expectedImages)
        {
            return Human(state, "平台草稿加载后的标题/正文/图片与目标指纹不一致，未继续操作");
        }

        state.Data["title"] = actualTitle;
        state.Data["body"] = actualBody;
        state.Data["filled_body"] = actualBody;
        RecordPreviewOrder(state, observation, expectedImages);
        return Act(state, FirstNeededOptionStage(state), Wait(0));
    }

    private static string CompactText(string text) => string.Concat(text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static AdapterDecision CommitAfterOrderCheck(AdapterState state, Observation observation, string target)
    {
        if (BoolData(state, "stop_at_review"))
            return Human(state, "已从平台草稿恢复并完成提交前复核，请人工确认后再发布");
        if (IsVideoMode(state)) return Act(state, "confirm", new BrowserAction { Kind = ActionType.Click, Target = target, Committing = true });
        var expectedCount = Mode(state) == "restore_draft" ? (int)Number(state, "restore_image_count") : Strings(state, "assets").Count;
        if (expectedCount > 0)
        {
            var recorded = Strings(state, "preview_order");
            var current = ReadPreviewOrder(observation, expectedCount);
            if (recorded.Count != expectedCount || current is null)
                return Human(state, "缺少稳定的图片顺序证据，无法核对首图与顺序");
            if (!current.SequenceEqual(recorded, StringComparer.Ordinal))
                return Human(state, "提交前图片顺序或首图与上传记录不一致");
        }
        return Act(state, "confirm", new BrowserAction { Kind = ActionType.Click, Target = target, Committing = true });
    }

    private static void RecordPreviewOrder(AdapterState state, Observation observation, int count)
    {
        if (count <= 0) return;
        if (ReadPreviewOrder(observation, count) is { } order)
            state.Data["preview_order"] = new JsonArray(order.Select(id => (JsonNode)id).ToArray());
    }

    // 优先用 <img src> 序列作为身份；纯数字的 .img-idx 角标只是位置序号，不能证明图片没有被换序。
    private static List<string>? ReadPreviewOrder(Observation observation, int count)
    {
        if (count <= 0) return null;
        var images = observation.Elements.Where(node => node.Key == "xhs.preview_image" && node.Safe && node.Enabled).ToList();
        if (images.Count == count)
        {
            var srcs = images.Select(image => image.Attributes.GetValueOrDefault("src") is { Length: > 0 } src ? src : image.Attributes.GetValueOrDefault("data-src") ?? "").ToList();
            if (srcs.All(src => !string.IsNullOrWhiteSpace(src)) && srcs.Distinct(StringComparer.Ordinal).Count() == count) return srcs;
        }
        var nodes = observation.Elements.Where(node => node.Key == "xhs.preview" && node.Safe && node.Enabled).ToList();
        if (nodes.Count == count)
        {
            var values = nodes.Select(node => node.Attributes.GetValueOrDefault("src") is { Length: > 0 } src ? src : (node.Text ?? "").Trim()).ToList();
            if (values.All(value => value.Length > 0 && !value.All(char.IsDigit)) && values.Distinct(StringComparer.Ordinal).Count() == count) return values;
        }
        return null;
    }

    /// <summary>未配置定时发布时，宁可停止交人工也绝不带着开启的定时或「定时发布」按钮提交。</summary>
    private static AdapterDecision? EnsureUnscheduledMode(AdapterState state, Observation observation)
    {
        var switches = observation.Elements.Where(element => element.Key == "xhs.schedule_switch").ToArray();
        var publishText = Unique(observation, "xhs.publish", true)?.Text?.Trim();
        var hostSubmitText = Unique(observation, "xhs.publish_host", true)?.Attributes.GetValueOrDefault("submit-text");
        var scheduledLabel = publishText == "定时发布" || hostSubmitText == "定时发布";

        if (switches.Length > 1) return Human(state, "页面存在多个定时开关，定时状态无法确认，已停止提交");
        if (switches.Length == 1)
        {
            var node = switches[0];
            bool? isOn = ReadSwitchOn(node);
            if (isOn is null) return Human(state, "定时开关开启状态无法确认，已停止提交");
            if (isOn.Value)
            {
                if (!node.Safe || !node.Enabled || !node.Visible) return Human(state, "定时开关已开启但当前不可操作，需人工关闭");
                var closeAttempts = Number(state, "schedule_close_attempts");
                if (closeAttempts >= 3) return Human(state, "多次关闭定时开关仍未生效，需人工核对定时状态");
                state.Data["schedule_close_attempts"] = closeAttempts + 1;
                return Act(state, "review", new BrowserAction { Kind = ActionType.Click, Target = "xhs.schedule_switch" });
            }
        }
        if (scheduledLabel) return Human(state, "发布按钮处于定时发布状态但未找到可关闭的开启中定时开关，已停止提交");
        return null;
    }

    private static bool? ReadSwitchOn(ElementSnapshot node)
    {
        var aria = (node.Attributes.GetValueOrDefault("aria-checked") ?? node.Attributes.GetValueOrDefault("data-checked"))?.Trim().ToLowerInvariant();
        if (aria == "true") return true;
        if (aria == "false") return false;
        if (HasClassToken(node, "unchecked")) return false;
        if (HasClassToken(node, "checked")) return true;
        var cls = node.Attributes.GetValueOrDefault("class") ?? "";
        return cls.Contains("switch", StringComparison.OrdinalIgnoreCase) ? false : null;
    }

    private static AdapterState BindObservation(AdapterState previous, Observation observation)
    {
        var state = previous.DeepCopy();
        if (state.Step is not ("start" or "await_editor") && observation.TabId is { } tabId) state.Data["tab_id"] = tabId;
        return state;
    }

    private static IReadOnlyList<ElementSnapshot> TopicNodes(Observation observation) => SafeNodes(observation, "xhs.topic_node", false);

    private static ElementSnapshot? TopicCandidate(Observation observation, string tag, bool visible = true)
    {
        var candidates = SafeNodes(observation, "xhs.topic_candidate", visible)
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
    private static string? UploadError(Observation observation) => SafeNodes(observation, "xhs.upload_error", true)
        .Select(node => node.Text?.Trim()).FirstOrDefault(text => !string.IsNullOrEmpty(text));
    private static bool OnEditor(AdapterState state, Observation observation)
    {
        var configured = Text(state, "editor_url");
        if (Uri.TryCreate(configured, UriKind.Absolute, out var editor))
        {
            var prefix = editor.GetLeftPart(UriPartial.Path);
            if (!observation.Url.StartsWith(prefix, StringComparison.Ordinal)) return false;
            if (editor.Query.Contains("target=video", StringComparison.OrdinalIgnoreCase) &&
                !observation.Url.Contains("target=video", StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }
        return observation.Url.StartsWith("https://creator.xiaohongshu.com/publish/publish", StringComparison.Ordinal);
    }

    private static bool SameOrigin(string url, string configuredEditor)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var actual) || !Uri.TryCreate(configuredEditor, UriKind.Absolute, out var expected)) return false;
        return string.Equals(actual.Scheme, expected.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(actual.Host, expected.Host, StringComparison.OrdinalIgnoreCase) && actual.Port == expected.Port;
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

    private static bool GuardPresent(AdapterState state, Observation observation)
    {
        var dialogText = observation.PageState.GetValueOrDefault("dialog_text")?.GetValue<string>() ?? "";
        var knownGuide = SafeNodes(observation, "xhs.guide", true).Any(guide =>
            (guide.Text ?? "").Contains("图片可以编辑啦", StringComparison.Ordinal) &&
            (guide.Text ?? "").Contains("我知道了", StringComparison.Ordinal));
        if (dialogText.Length > 0 && !IsBenignFeatureDialog(state, dialogText) && !knownGuide) return true;
        return observation.Url.Contains("login", StringComparison.Ordinal) ||
            observation.PageState.GetValueOrDefault("challenge")?.GetValue<bool>() == true ||
            !string.IsNullOrEmpty(observation.PageState.GetValueOrDefault("error")?.GetValue<string>()) ||
            SafeNodes(observation, "xhs.guard", true).Count > 0;
    }

    private static bool IsBenignFeatureDialog(AdapterState state, string dialogText)
    {
        if (dialogText.Contains("验证", StringComparison.Ordinal) || dialogText.Contains("安全", StringComparison.Ordinal) ||
            dialogText.Contains("登录", StringComparison.Ordinal) || dialogText.Contains("captcha", StringComparison.OrdinalIgnoreCase)) return false;
        return state.Step switch
        {
            "cover" or "cover_verify" => dialogText.Contains("封面", StringComparison.Ordinal),
            "declarations" => dialogText.Contains("声明", StringComparison.Ordinal),
            "restore_open" or "restore_verify" => dialogText.Contains("草稿", StringComparison.Ordinal),
            _ => false,
        };
    }

    private static bool AcceptsImage(string? accept) => accept?.Split(',').Any(part =>
    {
        var value = part.Trim().ToLowerInvariant();
        return value.StartsWith("image/", StringComparison.Ordinal) || value is ".jpg" or ".jpeg" or ".png" or ".webp";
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
    private static ElementSnapshot RequiredReadback(Observation observation, string key) => Unique(observation, key, false) ?? throw new InvalidDataException($"缺少必需页面元素：{key}");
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

    // 上传进度按编辑器中的预览节点总数计算，滚出视口不代表图片消失。
    private static int PreviewCount(Observation observation) => SafeNodes(observation, "xhs.preview", false).Count;

    private static AdapterDecision WaitOr(AdapterState state, string step, ulong durationMs, ulong maxAttempts)
    {
        var attempts = Number(state, "attempts");
        if (attempts >= maxAttempts) return Human(state, $"等待页面状态超时（{state.Step}），需要人工核对");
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
    private static ulong? NodeNumberNullable(JsonObject data, string key) => ulong.TryParse(data[key]?.ToJsonString(), out var value) ? value : null;
    private static ulong NodeNumber(JsonObject data, string key) => NodeNumberNullable(data, key) ?? 0;
    private static string Text(AdapterState state, string key) => state.Data[key]?.GetValue<string>() ?? "";
    private static ulong Number(AdapterState state, string key) => ulong.TryParse(state.Data[key]?.ToJsonString(), out var value) ? value : 0;
    private static ulong? NumberNullable(AdapterState state, string key) => ulong.TryParse(state.Data[key]?.ToJsonString(), out var value) ? value : null;
    private static string NormalizePrefix(string? value) => (value ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace(' ', ' ');
    private static string Normalize(string? value) => NormalizePrefix(value).Trim();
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
