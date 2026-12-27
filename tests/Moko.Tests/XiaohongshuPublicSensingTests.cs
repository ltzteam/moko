using Moko.Application;
using Moko.Desktop.Services;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuPublicSensingTests
{
    private static ElementSnapshot El(string key, string? text = null, string? value = null, bool visible = true, Dictionary<string, string>? attributes = null) => new()
    {
        Key = key,
        Text = text,
        Value = value ?? text,
        Visible = visible,
        Enabled = true,
        Safe = true,
        Role = "div",
        Bounds = new Rect(100, 100, 200, 120),
        Attributes = attributes ?? [],
    };

    private static Observation Obs(string url, params ElementSnapshot[] elements) => new()
    {
        Url = url,
        Title = "测试页",
        TabId = 77,
        CapturedAt = DateTimeOffset.UtcNow,
        Window = new BrowserWindowMetrics(0, 0, 1440, 900, 1440, 810, 2),
        Elements = elements.ToList(),
    };

    [Fact]
    public void Public_page_states_distinguish_home_search_and_detail_over_background_cards()
    {
        var registry = PlatformCatalog.CreateRegistry();
        var profile = registry.TryGetSensingProfile("xiaohongshu")!;
        Assert.NotNull(profile);

        var homeObs = Obs("https://www.xiaohongshu.com/explore", El("xhs.pub_feed_card", "标题一"));
        var homeState = PageStateEvaluator.Evaluate(profile, homeObs.Url, homeObs, null);
        Assert.Equal("explore_home", homeState.Id);
        Assert.Empty(homeState.Blockers);

        var searchObs = Obs("https://www.xiaohongshu.com/search_result?keyword=%E8%A3%85%E4%BF%AE&type=51", El("xhs.pub_feed_card", "搜索卡"));
        var searchState = PageStateEvaluator.Evaluate(profile, searchObs.Url, searchObs, null);
        Assert.Equal("explore_search", searchState.Id);

        // 详情弹层打开时背景仍有 30 张列表卡片，且 URL 可能保留 search_result 或变为 /explore/{id}
        var detailOnSearch = Obs("https://www.xiaohongshu.com/search_result?keyword=%E8%A3%85%E4%BF%AE&type=51",
            El("xhs.pub_note_container"), El("xhs.pub_feed_card", "背景卡"));
        Assert.Equal("explore_note_detail", PageStateEvaluator.Evaluate(profile, detailOnSearch.Url, detailOnSearch, null).Id);

        var detailOnExplore = Obs("https://www.xiaohongshu.com/explore/6b0fd40b000000003201d55d?xsec_token=abc",
            El("xhs.pub_note_container"), El("xhs.pub_feed_card", "背景卡"));
        Assert.Equal("explore_note_detail", PageStateEvaluator.Evaluate(profile, detailOnExplore.Url, detailOnExplore, null).Id);

        // 创作者中心现有页面状态不受公域规则影响
        var creatorComments = Obs("https://creator.xiaohongshu.com/new/comment-manager?noteId=abc", El("xhs.comment_row"));
        Assert.Equal("note_comments", PageStateEvaluator.Evaluate(profile, creatorComments.Url, creatorComments, null).Id);
    }

    [Fact]
    public void Public_block_rules_classify_login_modal_risk_404_and_captcha()
    {
        var registry = PlatformCatalog.CreateRegistry();
        var profile = registry.TryGetSensingProfile("xiaohongshu")!;

        var loginModal = Obs("https://www.xiaohongshu.com/explore", El("xhs.pub_login_modal", "登录小红书", visible: true), El("xhs.pub_feed_card"));
        var loginState = PageStateEvaluator.Evaluate(profile, loginModal.Url, loginModal, null);
        Assert.Contains(loginState.Blockers, b => b.Code == "login_required");

        // 隐藏的登录容器不算拦截
        var hiddenLogin = Obs("https://www.xiaohongshu.com/explore", El("xhs.pub_login_modal", "登录小红书", visible: false), El("xhs.pub_feed_card"));
        Assert.Empty(PageStateEvaluator.Evaluate(profile, hiddenLogin.Url, hiddenLogin, null).Blockers);

        var sec404 = Obs("https://www.xiaohongshu.com/404?source=/404/sec_rypgAxDM?redirectPath=https%3A%2F%2Fwww.xiaohongshu.com%2Fexplore%2Fabc&error_code=300013");
        Assert.Contains(PageStateEvaluator.Evaluate(profile, sec404.Url, sec404, null).Blockers, b => b.Code == "risk_redirect");

        var captcha = Obs("https://www.xiaohongshu.com/explore", El("xhs.guard_captcha", "安全验证", visible: true));
        Assert.Contains(PageStateEvaluator.Evaluate(profile, captcha.Url, captcha, null).Blockers, b => b.Code == "captcha_or_challenge");
    }

    [Fact]
    public void Public_follow_and_comment_submit_are_protected_commit_targets()
    {
        var registry = PlatformCatalog.CreateRegistry();
        var profile = registry.TryGetSensingProfile("xiaohongshu")!;
        Assert.Contains("xhs.pub_follow", profile.ProtectedCommitSelectorKeys);
        Assert.Contains("xhs.pub_comment_submit", profile.ProtectedCommitSelectorKeys);

        var declaredIds = profile.Features.Select(f => f.Id).ToArray();
        Assert.Contains("notes.public_detail.read", declaredIds);
        Assert.Contains("comments.public.read", declaredIds);
        Assert.Contains("feed.public.read", declaredIds);
        Assert.Contains("search.public", declaredIds);
        Assert.Contains("interaction.public.like_collect", declaredIds);
        Assert.Contains("interaction.public.comment", declaredIds);
    }

    [Fact]
    public void Public_account_identity_reads_sidebar_self_profile_link_only()
    {
        var obs = Obs("https://www.xiaohongshu.com/explore",
            El("xhs.pub_card_author", "图图", attributes: new Dictionary<string, string> { ["href"] = "/user/profile/111111111111111111111111?xsec_token=t" }),
            El("xhs.pub_profile_self_link", "我", attributes: new Dictionary<string, string> { ["href"] = "/user/profile/6561add0000000000802c0cd" }));

        Assert.Equal("6561add0000000000802c0cd", PublicAccountIdentity.ExtractUserId(obs));

        var missing = Obs("https://www.xiaohongshu.com/explore",
            El("xhs.pub_card_author", "图图", attributes: new Dictionary<string, string> { ["href"] = "/user/profile/111111111111111111111111" }));
        Assert.Null(PublicAccountIdentity.ExtractUserId(missing));

        var shortInvalid = Obs("https://www.xiaohongshu.com/explore",
            El("xhs.pub_profile_self_link", "我", attributes: new Dictionary<string, string> { ["href"] = "/user/profile/not-a-userid" }));
        Assert.Null(PublicAccountIdentity.ExtractUserId(shortInvalid));
    }
}
