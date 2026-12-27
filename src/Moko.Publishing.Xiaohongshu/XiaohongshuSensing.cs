using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Moko.Publishing.Xiaohongshu;

public sealed partial class XiaohongshuAdapter : IPlatformSensingProvider, IPlatformSelectorSource
{
    private static readonly Lazy<string> ManifestFixtureStatus = new(() =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Moko.Publishing.Xiaohongshu.manifest.json");
        if (stream is null) return "synthetic_live_capture_pending";
        var node = JsonNode.Parse(stream);
        return node?["fixture_status"]?.GetValue<string>() ?? "synthetic_live_capture_pending";
    });

    public IReadOnlyList<SelectorQuery> Selectors => SelectorSet.Value;

    public PlatformSensingProfile SensingProfile { get; } = new()
    {
        PlatformId = "xiaohongshu",
        DisplayName = "小红书图文",
        IsAuthoring = true,
        IsFixturePlatform = false,
        EntryUrl = EditorUrl,
        FixtureStatus = ManifestFixtureStatus.Value,
        Hostnames = ["creator.xiaohongshu.com", "www.xiaohongshu.com"],
        PathPatterns = [],
        FixtureRoutes =
        [
            new FixtureRouteRule { Hostnames = ["localhost", "127.0.0.1"], PathPrefix = "/fixtures/xiaohongshu-creator" },
        ],
        BlockRules =
        [
            new BlockRule { Code = "login_required", Message = "当前页面弹出小红书登录窗口，请先人工登录后再继续。", SelectorKeys = ["xhs.pub_login_modal"] },
            new BlockRule { Code = "login_required", Message = "当前页面需要登录后才能继续，请先登录小红书。", UrlIncludes = ["/login"] },
            new BlockRule { Code = "risk_redirect", Message = "页面疑似跳转至风控/异常页，请人工检查页面状态。", UrlIncludes = ["/404", "risk_redirect", "err_code"] },
            new BlockRule { Code = "captcha_or_challenge", Message = "页面出现验证码或安全验证，需要人工完成验证。", SelectorKeys = ["xhs.guard_captcha"], CheckObservationChallenge = true },
        ],
        PageStates =
        [
            new PageStateRule { Id = "published", Label = "发布成功", Priority = 90, RequiredSelectorKeys = ["xhs.success"] },
            new PageStateRule { Id = "published", Label = "发布成功", Priority = 89, PageStateFlag = "published" },
            new PageStateRule { Id = "published", Label = "发布成功", Priority = 88, PageStateFlag = "submission_succeeded" },
            new PageStateRule { Id = "note_comments", Label = "笔记评论管理", Priority = 74, UrlIncludes = "comment-manager" },
            new PageStateRule { Id = "data_analytics", Label = "数据中心/笔记数据", Priority = 72, UrlIncludes = "data-analysis" },
            new PageStateRule { Id = "data_analytics", Label = "数据中心/笔记数据", Priority = 71, UrlIncludes = "/statistics" },
            new PageStateRule { Id = "topic_inspiration", Label = "创作灵感/热点话题", Priority = 75, UrlIncludes = "inspiration" },
            new PageStateRule { Id = "note_management", Label = "笔记管理列表", Priority = 71, UrlIncludes = "/new/note-manager" },
            new PageStateRule { Id = "note_management", Label = "笔记管理列表", Priority = 70, UrlIncludes = "notemanage" },
            // 公域详情弹层优先级高于搜索/首页（弹层打开时背景仍挂载列表卡片且 URL 带 /explore 或 search_result）
            new PageStateRule { Id = "explore_note_detail", Label = "公域笔记详情", Priority = 69, RequiredSelectorKeys = ["xhs.pub_note_container"], ForbiddenSelectorKeys = ["xhs.video_file"] },
            new PageStateRule { Id = "explore_search", Label = "公域搜索结果", Priority = 68, UrlIncludes = "search_result", ForbiddenSelectorKeys = ["xhs.pub_note_container"] },
            new PageStateRule { Id = "explore_home", Label = "公域发现页", Priority = 66, UrlIncludes = "/explore", ForbiddenSelectorKeys = ["xhs.pub_note_container"] },
            new PageStateRule { Id = "compose_video_editor", Label = "视频发布编辑器", Priority = 60, UrlIncludes = "target=video" },
            new PageStateRule { Id = "compose_video_editor", Label = "视频发布编辑器", Priority = 55, RequiredSelectorKeys = ["xhs.title", "xhs.video_file"] },
            new PageStateRule { Id = "compose_editor", Label = "图文发布编辑器", Priority = 50, UrlIncludes = "/publish", ForbiddenSelectorKeys = ["xhs.video_file"] },
            new PageStateRule { Id = "compose_editor", Label = "图文发布编辑器", Priority = 45, RequiredSelectorKeys = ["xhs.title", "xhs.body"], ForbiddenSelectorKeys = ["xhs.video_file"] },
        ],
        EditorReadySelectorKeys = ["xhs.title", "xhs.body"],
        Features =
        [
            new PlatformFeatureDefinition
            {
                Id = "notes.public_detail.read", DisplayName = "公域笔记详情只读", Category = "notes",
                Description = "在当前已打开的公域笔记详情弹层只读标题、正文、话题、作者与赞藏数据；不自动导航或打开帖子。",
                EntryUrl = "https://www.xiaohongshu.com/explore", ApplicablePageStateIds = ["explore_note_detail"],
                RequiredControlSelectorKeys = ["xhs.pub_note_title"],
                OptionalControlSelectorKeys = ["xhs.pub_note_desc", "xhs.pub_note_like"],
                ReadbackSelectorKeys = ["xhs.pub_note_title", "xhs.pub_note_desc"],
            },
            new PlatformFeatureDefinition
            {
                Id = "comments.public.read", DisplayName = "公域评论只读读取", Category = "comments",
                Description = "在当前已打开的公域笔记详情弹层只读已挂载评论；无评论或未展开回复属正常状态。",
                EntryUrl = "https://www.xiaohongshu.com/explore", ApplicablePageStateIds = ["explore_note_detail"],
                OptionalControlSelectorKeys = ["xhs.pub_comment_thread", "xhs.pub_comment_item"],
                ReadbackSelectorKeys = ["xhs.pub_comment_body"],
                OnDemandTrigger = true,
            },
            new PlatformFeatureDefinition
            {
                Id = "feed.public.read", DisplayName = "公域发现页列表只读", Category = "notes",
                Description = "在公域发现页只读当前已加载的卡片列表；卡片仅在列表页加载后触发。",
                EntryUrl = "https://www.xiaohongshu.com/explore", ApplicablePageStateIds = ["explore_home"],
                OptionalControlSelectorKeys = ["xhs.pub_feed_card"],
                ReadbackSelectorKeys = ["xhs.pub_card_title"],
                OnDemandTrigger = true,
            },
            new PlatformFeatureDefinition
            {
                Id = "search.public", DisplayName = "公域关键词搜索", Category = "notes",
                Description = "按关键词导航到搜索页并读取结果卡片（驱动型工具，会导航与有限滚动）；筛选标签用于确认结果已加载。",
                EntryUrl = "https://www.xiaohongshu.com/search_result", ApplicablePageStateIds = ["explore_search"],
                RequiredControlSelectorKeys = ["xhs.pub_search_layout"],
                OptionalControlSelectorKeys = ["xhs.pub_feed_card", "xhs.pub_search_type_active"],
                ReadbackSelectorKeys = ["xhs.pub_search_type_active"],
            },
            new PlatformFeatureDefinition
            {
                Id = "interaction.public.like_collect", DisplayName = "公域点赞与收藏（受控确认）", Category = "interaction",
                Description = "模型窄语义工具发起，默认需人工确认卡，开启免确认设置后仍受频率与回读护栏约束；不由诊断实验室直点。",
                EntryUrl = "https://www.xiaohongshu.com/explore", ApplicablePageStateIds = ["explore_note_detail"],
                RequiredControlSelectorKeys = ["xhs.pub_note_like", "xhs.pub_note_collect"],
                ReadbackSelectorKeys = ["xhs.pub_note_like_count", "xhs.pub_note_collect_count"],
            },
            new PlatformFeatureDefinition
            {
                Id = "interaction.public.comment", DisplayName = "公域评论与回评（强制人工确认）", Category = "interaction",
                Description = "模型只生成待确认草稿，用户确认票据后在公域详情弹层填写并提交，强制人工确认不可关闭。",
                EntryUrl = "https://www.xiaohongshu.com/explore", ApplicablePageStateIds = ["explore_note_detail"],
                RequiredControlSelectorKeys = ["xhs.pub_comment_input", "xhs.pub_comment_submit"],
                ReadbackSelectorKeys = ["xhs.pub_comment_input"],
            },
            new PlatformFeatureDefinition
            {
                Id = "comments.read", DisplayName = "评论只读读取", Category = "comments",
                Description = "在评论管理页只读读取评论列表；无评论时报告未触发而非选择器损坏。",
                EntryUrl = "https://creator.xiaohongshu.com/new/comment-manager", ApplicablePageStateIds = ["note_comments"],
                OptionalControlSelectorKeys = ["xhs.comment_row"],
                ReadbackSelectorKeys = ["xhs.comment_row"],
                OnDemandTrigger = true,
            },
            new PlatformFeatureDefinition
            {
                Id = "analytics.note", DisplayName = "笔记数据读取", Category = "analytics",
                Description = "在数据中心只读读取笔记曝光/观看/互动/完播指标；空列表或未加载时报告未触发而非选择器损坏。",
                EntryUrl = "https://creator.xiaohongshu.com/statistics/data-analysis", ApplicablePageStateIds = ["data_analytics"],
                OptionalControlSelectorKeys = ["xhs.analytics_row"],
                ReadbackSelectorKeys = ["xhs.analytics_row"],
                OnDemandTrigger = true,
            },
            new PlatformFeatureDefinition
            {
                Id = "notes.manage", DisplayName = "笔记管理列表读取", Category = "notes",
                Description = "只读列出笔记管理页中的笔记条目与审核状态；空列表不视为功能失效。",
                EntryUrl = XiaohongshuNoteLookup.NoteManagementUrl, ApplicablePageStateIds = [XiaohongshuNoteLookup.NoteManagementPageStateId],
                OptionalControlSelectorKeys = ["xhs.note_row"],
                ReadbackSelectorKeys = ["xhs.note_row"],
            },
            new PlatformFeatureDefinition
            {
                Id = "account.read", DisplayName = "账号身份读取", Category = "account",
                Description = "读取当前页面可识别的登录账号标识与名称。",
            },
            new PlatformFeatureDefinition
            {
                Id = "compose.post", DisplayName = "图文编辑与发布", Category = "compose",
                Description = "在图文编辑器填写标题与正文并准备发布；最终发布仍需人工确认。",
                EntryUrl = EditorUrl, ApplicablePageStateIds = ["compose_editor"],
                RequiredControlSelectorKeys = ["xhs.title", "xhs.body"],
                OptionalControlSelectorKeys = ["xhs.creator_tab", "xhs.schedule_switch"],
                ReadbackSelectorKeys = ["xhs.title", "xhs.body"],
                FinalSubmitSelectorKeys = ["xhs.publish", "xhs.publish_host"],
            },
            new PlatformFeatureDefinition
            {
                Id = "media.upload", DisplayName = "图片上传与预览", Category = "media",
                Description = "上传图片并回读预览数量与上传状态。",
                EntryUrl = EditorUrl, ApplicablePageStateIds = ["compose_editor"],
                RequiredControlSelectorKeys = ["xhs.file"],
                OptionalControlSelectorKeys = ["xhs.upload_surface", "xhs.append_upload"],
                ReadbackSelectorKeys = ["xhs.preview", "xhs.upload_loading", "xhs.upload_error"],
            },
            new PlatformFeatureDefinition
            {
                Id = "compose.visibility", DisplayName = "可见范围设置", Category = "compose",
                Description = "设置并回读公开、仅自己可见或好友可见；未展开选项时可选控件数为 0 属正常。",
                EntryUrl = EditorUrl, ApplicablePageStateIds = ["compose_editor"],
                RequiredControlSelectorKeys = ["xhs.visibility_trigger"],
                OptionalControlSelectorKeys = ["xhs.visibility_option"],
                ReadbackSelectorKeys = ["xhs.visibility_trigger"],
            },
            new PlatformFeatureDefinition
            {
                Id = "compose.declaration", DisplayName = "内容声明（原创/AI/转载）", Category = "compose",
                Description = "设置并回读原创声明、AI 生成内容声明与转载来源；弹层内控件未展开时不误报失效。",
                EntryUrl = EditorUrl, ApplicablePageStateIds = ["compose_editor"],
                RequiredControlSelectorKeys = ["xhs.original_switch"],
                OptionalControlSelectorKeys = ["xhs.ai_declaration_option", "xhs.declaration_add_trigger", "xhs.declaration_confirm", "xhs.repost_input"],
                ReadbackSelectorKeys = ["xhs.original_switch"],
            },
            new PlatformFeatureDefinition
            {
                Id = "compose.location", DisplayName = "地点 POI 设置", Category = "compose",
                Description = "搜索地点候选并回读已挂地点标签；候选列表仅在搜索时出现。",
                EntryUrl = EditorUrl, ApplicablePageStateIds = ["compose_editor", "compose_video_editor"],
                RequiredControlSelectorKeys = ["xhs.location_add_trigger"],
                OptionalControlSelectorKeys = ["xhs.location_search_input", "xhs.location_candidate", "xhs.location_remove"],
                ReadbackSelectorKeys = ["xhs.location_chip"],
            },
            new PlatformFeatureDefinition
            {
                Id = "compose.cover", DisplayName = "自定义封面与比例", Category = "compose",
                Description = "打开封面编辑、选择非首图封面与比例并回读；弹窗未打开时候选缩略图数为 0 属正常。",
                EntryUrl = EditorUrl, ApplicablePageStateIds = ["compose_editor", "compose_video_editor"],
                RequiredControlSelectorKeys = ["xhs.cover_edit_trigger"],
                OptionalControlSelectorKeys = ["xhs.cover_item", "xhs.cover_ratio_option", "xhs.cover_confirm"],
                ReadbackSelectorKeys = ["xhs.cover_current"],
            },
            new PlatformFeatureDefinition
            {
                Id = "compose.save_draft", DisplayName = "保存草稿到平台草稿箱", Category = "compose",
                Description = "暂存草稿按钮独立于发布按钮，受保护目标策略拦截实验室误点。",
                EntryUrl = EditorUrl, ApplicablePageStateIds = ["compose_editor"],
                RequiredControlSelectorKeys = ["xhs.save_draft"],
                FinalSubmitSelectorKeys = [],
            },
            new PlatformFeatureDefinition
            {
                Id = "draftbox.list", DisplayName = "草稿箱列表读取", Category = "compose",
                Description = "打开草稿箱入口与读取草稿条目；未打开弹窗时草稿条目为 0 属正常。",
                EntryUrl = EditorUrl, ApplicablePageStateIds = ["compose_editor"],
                RequiredControlSelectorKeys = ["xhs.draft_box_trigger"],
                OptionalControlSelectorKeys = ["xhs.draft_box_item"],
                ReadbackSelectorKeys = ["xhs.draft_box_item"],
            },
            new PlatformFeatureDefinition
            {
                Id = "compose.schedule", DisplayName = "定时发布设置", Category = "compose",
                Description = "读取定时开关与时间输入框；未开启定时时时间输入框未展开属于正常状态。",
                EntryUrl = EditorUrl, ApplicablePageStateIds = ["compose_editor"],
                RequiredControlSelectorKeys = ["xhs.schedule_switch"],
                OptionalControlSelectorKeys = ["xhs.schedule_input"],
                ReadbackSelectorKeys = ["xhs.schedule_switch", "xhs.schedule_input"],
            },
            new PlatformFeatureDefinition
            {
                Id = "topics.insight", DisplayName = "话题候选与热度读取", Category = "topics",
                Description = "读取已弹出话题候选的名称与浏览量；候选弹层未弹出时报告未触发而非选择器失效。",
                EntryUrl = EditorUrl, ApplicablePageStateIds = ["compose_editor"],
                OptionalControlSelectorKeys = ["xhs.topic_candidate"],
                ReadbackSelectorKeys = ["xhs.topic_candidate"],
                OnDemandTrigger = true,
            },
            new PlatformFeatureDefinition
            {
                Id = "inspiration.read", DisplayName = "创作灵感热点读取", Category = "topics",
                Description = "在创作灵感页面只读读取热点话题与热度列表。",
                EntryUrl = "https://creator.xiaohongshu.com/new/inspiration", ApplicablePageStateIds = ["topic_inspiration"],
                OptionalControlSelectorKeys = ["xhs.inspiration_item"],
                ReadbackSelectorKeys = ["xhs.inspiration_item"],
            },
            new PlatformFeatureDefinition
            {
                Id = "media.video_upload", DisplayName = "视频上传与转码状态", Category = "media",
                Description = "上传视频并回读预览、传输与转码状态；转码进行中 loading 选择器命中属正常。",
                EntryUrl = VideoEditorUrl, ApplicablePageStateIds = ["compose_video_editor"],
                RequiredControlSelectorKeys = ["xhs.video_file"],
                OptionalControlSelectorKeys = ["xhs.transcode_loading"],
                ReadbackSelectorKeys = ["xhs.video_preview", "xhs.transcode_loading", "xhs.upload_error", "xhs.title", "xhs.body"],
            },
            new PlatformFeatureDefinition
            {
                Id = "compose.collection", DisplayName = "合集归属设置", Category = "compose",
                Description = "选择已有合集或新建合集并回读合集标签；合集弹层未打开时列表项为 0 属正常。",
                EntryUrl = EditorUrl, ApplicablePageStateIds = ["compose_editor", "compose_video_editor"],
                RequiredControlSelectorKeys = ["xhs.collection_trigger"],
                OptionalControlSelectorKeys = ["xhs.collection_option", "xhs.collection_new_trigger", "xhs.collection_name_input", "xhs.collection_desc_input", "xhs.collection_create_submit"],
                ReadbackSelectorKeys = ["xhs.collection_selected"],
            },
            new PlatformFeatureDefinition
            {
                Id = "compose.mention", DisplayName = "@用户提及", Category = "compose",
                Description = "输入 @ 触发用户候选并插入 mention 节点；候选弹层未出现时节点数为 0 属正常。",
                EntryUrl = EditorUrl, ApplicablePageStateIds = ["compose_editor", "compose_video_editor"],
                RequiredControlSelectorKeys = ["xhs.body"],
                OptionalControlSelectorKeys = ["xhs.mention_candidate"],
                ReadbackSelectorKeys = ["xhs.mention_node"],
            },
            new PlatformFeatureDefinition
            {
                Id = "topics.suggest", DisplayName = "话题候选与回读", Category = "topics",
                Description = "在正文中输入话题触发候选；候选弹窗仅在输入话题时出现，当前候选数为 0 不代表功能失效。",
                EntryUrl = EditorUrl, ApplicablePageStateIds = ["compose_editor"],
                RequiredControlSelectorKeys = ["xhs.body"],
                OptionalControlSelectorKeys = ["xhs.topic_candidate"],
                ReadbackSelectorKeys = ["xhs.body", "xhs.topic_node"],
            },
        ],
        ProtectedCommitSelectorKeys = ["xhs.publish", "xhs.publish_host", "xhs.pub_follow", "xhs.pub_comment_submit"],
        ProtectedCommitSelectors = ["xhs-publish-btn button.ce-btn.white", ".ce-btn.white", "xhs-publish-btn[is-save-draft=\"true\"]", ".cancel-schedule-btn, [data-cancel-schedule]", ".confirm-modal button.confirm, .confirm-dialog button.confirm", ".comment-reply-submit, .reply-submit-btn", ".comment-reply-input__footer button.d-button-primary", "#noteContainer .follow-button, .follow-button", "#noteContainer .btn.submit"],
        AccountStorageKeys = ["USER_INFO_FOR_BIZ", "USER_INFO", "snsWebPublishCurrentUser"],
    };
}
