using System.Reflection;
using System.Text.Json.Nodes;

namespace Moko.Publishing.Twitter;

public sealed partial class TwitterAdapter : IPlatformSensingProvider, IPlatformSelectorSource
{
    private static readonly Lazy<string> ManifestFixtureStatus = new(() =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Moko.Publishing.Twitter.manifest.json");
        if (stream is null) return "synthetic_live_capture_pending";
        var node = JsonNode.Parse(stream);
        return node?["fixture_status"]?.GetValue<string>() ?? "synthetic_live_capture_pending";
    });

    public IReadOnlyList<SelectorQuery> Selectors => SelectorSet.Value;

    public PlatformSensingProfile SensingProfile { get; } = new()
    {
        PlatformId = "twitter",
        DisplayName = "Twitter / X",
        IsAuthoring = true,
        IsFixturePlatform = false,
        EntryUrl = HomeUrl,
        FixtureStatus = ManifestFixtureStatus.Value,
        Hostnames = ["x.com", "*.x.com", "twitter.com", "*.twitter.com"],
        PathPatterns = [],
        FixtureRoutes =
        [
            new FixtureRouteRule { Hostnames = ["localhost", "127.0.0.1"], PathPrefix = "/fixtures/twitter" },
        ],
        BlockRules =
        [
            new BlockRule { Code = "login_required", Message = "当前页面需要登录后才能继续，请先登录 X。", UrlIncludes = ["/login", "/i/flow/login"] },
            new BlockRule { Code = "risk_redirect", Message = "页面疑似跳转至风控或账号受限页面，请人工检查。", UrlIncludes = ["/account/access", "/404", "suspended"] },
            new BlockRule { Code = "captcha_or_challenge", Message = "页面出现验证码或安全验证，需要人工完成验证。", CheckObservationChallenge = true },
        ],
        PageStates =
        [
            new PageStateRule { Id = "published", Label = "推文发布成功", Priority = 90, PageStateFlag = "submission_succeeded" },
            new PageStateRule { Id = "compose_editor", Label = "推文编辑器", Priority = 50, UrlIncludes = "/compose/post" },
            new PageStateRule { Id = "compose_editor", Label = "推文编辑器", Priority = 45, RequiredSelectorKeys = ["twitter.body"] },
            new PageStateRule { Id = "timeline", Label = "首页时间线（未打开编辑器）", Priority = 20, UrlIncludes = "/home" },
        ],
        EditorReadySelectorKeys = ["twitter.body"],
        Features =
        [
            new PlatformFeatureDefinition
            {
                Id = "account.read", DisplayName = "账号身份读取", Category = "account",
                Description = "读取当前页面可识别的 X handle 账号标识。",
            },
            new PlatformFeatureDefinition
            {
                Id = "compose.post", DisplayName = "推文撰写与发布", Category = "compose",
                Description = "在撰写框输入正文并准备发布；最终发布仍需人工确认。",
                EntryUrl = EditorUrl, ApplicablePageStateIds = ["compose_editor"],
                RequiredControlSelectorKeys = ["twitter.body"],
                OptionalControlSelectorKeys = ["twitter.open_composer"],
                ReadbackSelectorKeys = ["twitter.body", "twitter.toast"],
                FinalSubmitSelectorKeys = ["twitter.post"],
            },
            new PlatformFeatureDefinition
            {
                Id = "media.upload", DisplayName = "图片上传与进度回读", Category = "media",
                Description = "上传图片并读取预览与进度状态。",
                EntryUrl = EditorUrl, ApplicablePageStateIds = ["compose_editor"],
                RequiredControlSelectorKeys = ["twitter.file"],
                OptionalControlSelectorKeys = ["twitter.upload_surface"],
                ReadbackSelectorKeys = ["twitter.preview", "twitter.upload_loading"],
            },
            new PlatformFeatureDefinition
            {
                Id = "topics.suggest", DisplayName = "话题与回读", Category = "topics",
                Description = "默认使用纯文本 #话题 拼接回读，不强依赖候选弹窗；候选数为 0 不代表功能失效。",
                EntryUrl = EditorUrl, ApplicablePageStateIds = ["compose_editor"],
                RequiredControlSelectorKeys = ["twitter.body"],
                OptionalControlSelectorKeys = ["twitter.topic_candidate"],
                ReadbackSelectorKeys = ["twitter.body"],
            },
        ],
        ProtectedCommitSelectorKeys = ["twitter.post"],
        ProtectedCommitSelectors = ["[data-testid=\"tweetButton\"]", "[data-testid=\"tweetButtonInline\"]", "[data-testid=\"confirmationSheetConfirm\"]"],
        AccountStorageKeys = [],
    };
}
