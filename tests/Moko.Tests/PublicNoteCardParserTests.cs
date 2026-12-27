using Moko.Application;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class PublicNoteCardParserTests
{
    private static ElementSnapshot El(string key, double x, double y, double w, double h, string? text = null, string? href = null) => new()
    {
        Key = key,
        Text = text,
        Value = text,
        Visible = true,
        Enabled = true,
        Safe = true,
        Bounds = new Rect(x, y, w, h),
        Attributes = href is null ? [] : new Dictionary<string, string> { ["href"] = href },
    };

    [Fact]
    public void ParseCards_maps_children_by_spatial_containment_skips_ads_and_dedupes()
    {
        // 模拟两列瀑布流卡片；第 2 张卡缺少标题（广告/特殊卡但仍有 noteId），第 3 张卡无 noteId（纯广告）应跳过，第 4 张是重复 noteId
        var elements = new List<ElementSnapshot>
        {
            El("xhs.pub_feed_card", 196, 285, 231, 350),
            El("xhs.pub_card_cover", 196, 285, 231, 300, href: "/explore/6b0fd40b000000003201d55d?xsec_token=t1&xsec_source="),
            El("xhs.pub_card_title", 208, 595, 207, 20, "第一张笔记", "/search_result/6b0fd40b000000003201d55d?xsec_token=t1"),
            El("xhs.pub_card_author", 208, 625, 120, 18, "作者甲", "/user/profile/aaaaaaaaaaaaaaaaaaaaaaaa"),
            El("xhs.pub_card_like", 370, 625, 45, 18, "2.1万"),

            El("xhs.pub_feed_card", 459, 285, 231, 350),
            El("xhs.pub_card_cover", 459, 285, 231, 300, href: "/search_result/6ae838e3000000002500a931?xsec_token=t2"),
            // 无 title，仅有 author/like
            El("xhs.pub_card_author", 471, 595, 120, 18, "作者乙"),
            El("xhs.pub_card_like", 630, 595, 45, 18, "4281"),

            // 广告卡：有 section.note-item 但内部没有 /explore/ 或 /search_result/ 24hex 链接
            El("xhs.pub_feed_card", 722, 285, 231, 350),
            El("xhs.pub_card_cover", 722, 285, 231, 300, href: "https://www.xiaohongshu.com/ad_landing/xyz"),
            El("xhs.pub_card_title", 734, 595, 207, 20, "广告卡片"),

            // 重复 noteId 卡片（取第一张）
            El("xhs.pub_feed_card", 196, 660, 231, 350),
            El("xhs.pub_card_cover", 196, 660, 231, 300, href: "/explore/6b0fd40b000000003201d55d?xsec_token=other"),
            El("xhs.pub_card_title", 208, 970, 207, 20, "重复标题", "/explore/6b0fd40b000000003201d55d?xsec_token=other"),
        };

        var cards = PublicNoteCardParser.ParseCards(new Observation { Url = "https://www.xiaohongshu.com/search_result?keyword=x", Elements = elements });

        Assert.Equal(2, cards.Count);
        Assert.Equal("6b0fd40b000000003201d55d", cards[0].NoteId);
        Assert.Equal("第一张笔记", cards[0].Title);
        Assert.Equal("作者甲", cards[0].AuthorName);
        Assert.Equal("2.1万", cards[0].LikeCountText);
        Assert.Equal(21000L, cards[0].LikeCount);
        Assert.StartsWith("/explore/6b0fd40b000000003201d55d", cards[0].CardHref);

        Assert.Equal("6ae838e3000000002500a931", cards[1].NoteId);
        Assert.Equal("", cards[1].Title); // 缺失标题降级为空串不串到别的卡
        Assert.Equal("作者乙", cards[1].AuthorName);
        Assert.StartsWith("/search_result/6ae838e3000000002500a931", cards[1].CardHref); // 保留搜索页原始 href 形态
    }
}
