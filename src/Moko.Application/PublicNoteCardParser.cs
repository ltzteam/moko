using Moko.Publishing;

namespace Moko.Application;

public sealed record PublicNoteCardSummary
{
    public string NoteId { get; init; } = "";
    public string Title { get; init; } = "";
    public string AuthorName { get; init; } = "";
    public string? AuthorProfileHref { get; init; }
    public string? LikeCountText { get; init; }
    public long? LikeCount { get; init; }
    /// <summary>卡片原始 href（可能是 /search_result/{id} 或 /explore/{id}，保留页面自带 xsec_token 会话参数）。</summary>
    public string CardHref { get; init; } = "";
}

public sealed record PublicSearchRequest
{
    public string Keyword { get; init; } = "";
    public string Type { get; init; } = "all";
    public string Sort { get; init; } = "general";
    public ulong? TabId { get; init; }
    public int Limit { get; init; } = 20;
    public int MaxScrolls { get; init; } = 1;
}

public sealed record PublicSearchResult
{
    public bool Ok { get; init; } = true;
    public string Keyword { get; init; } = "";
    public string Type { get; init; } = "all";
    public string Sort { get; init; } = "general";
    public ulong? TabId { get; init; }
    public string Url { get; init; } = "";
    public IReadOnlyList<PublicNoteCardSummary> Notes { get; init; } = [];
    public int ScrolledCount { get; init; }
    public string StopReason { get; init; } = "";
    public string ActiveTypeLabel { get; init; } = "";
    public string ActiveSortLabel { get; init; } = "";
    public SensingErrorInfo? Error { get; init; }
}

/// <summary>
/// 搜索结果 / 发现页卡片解析。observe 返回扁平 ElementSnapshot 列表，
/// 这里通过子元素中心点落在卡片矩形内的空间包含关系归组，容忍广告卡缺标题/缺封面，不跨列串数据。
/// </summary>
public static class PublicNoteCardParser
{
    public static IReadOnlyList<PublicNoteCardSummary> ParseCards(Observation observation)
    {
        var cardContainers = observation.Elements.Where(e => e.Key == "xhs.pub_feed_card").ToList();
        if (cardContainers.Count == 0) return [];

        var coversByCard = GroupByContainer(cardContainers, observation.Elements.Where(e => e.Key == "xhs.pub_card_cover"));
        var titlesByCard = GroupByContainer(cardContainers, observation.Elements.Where(e => e.Key == "xhs.pub_card_title"));
        var authorsByCard = GroupByContainer(cardContainers, observation.Elements.Where(e => e.Key == "xhs.pub_card_author"));
        var likesByCard = GroupByContainer(cardContainers, observation.Elements.Where(e => e.Key == "xhs.pub_card_like"));

        var result = new List<PublicNoteCardSummary>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < cardContainers.Count; i++)
        {
            var cover = coversByCard[i].FirstOrDefault();
            var title = titlesByCard[i].FirstOrDefault();
            var author = authorsByCard[i].FirstOrDefault();
            var like = likesByCard[i].FirstOrDefault();

            var coverHref = cover?.Attributes.GetValueOrDefault("href");
            var titleHref = title?.Attributes.GetValueOrDefault("href");
            var noteId = PublicNoteParser.ExtractNoteId(coverHref) ?? PublicNoteParser.ExtractNoteId(titleHref);
            if (noteId is null || !seen.Add(noteId)) continue;

            var cardHref = !string.IsNullOrWhiteSpace(coverHref) && PublicNoteParser.ExtractNoteId(coverHref) is not null ? coverHref : titleHref ?? coverHref ?? "";
            var authorName = author is null ? "" : FirstLine(Text(author));
            var likeText = like is null ? null : Text(like).Trim();

            result.Add(new PublicNoteCardSummary
            {
                NoteId = noteId,
                Title = title is null ? "" : Text(title).Trim(),
                AuthorName = authorName,
                AuthorProfileHref = author?.Attributes.GetValueOrDefault("href"),
                LikeCountText = string.IsNullOrEmpty(likeText) ? null : likeText,
                LikeCount = PublicNoteParser.ParseCount(likeText),
                CardHref = cardHref,
            });
        }

        return result;
    }

    private static Dictionary<int, List<ElementSnapshot>> GroupByContainer(List<ElementSnapshot> containers, IEnumerable<ElementSnapshot> children)
    {
        var map = Enumerable.Range(0, containers.Count).ToDictionary(i => i, _ => new List<ElementSnapshot>());
        foreach (var child in children)
        {
            var cx = child.Bounds.X + child.Bounds.Width / 2;
            var cy = child.Bounds.Y + child.Bounds.Height / 2;
            var bestIdx = -1;
            var bestArea = double.MaxValue;
            for (var i = 0; i < containers.Count; i++)
            {
                var b = containers[i].Bounds;
                if (cx < b.X || cx > b.X + b.Width || cy < b.Y || cy > b.Y + b.Height) continue;
                var area = b.Width * b.Height;
                if (area < bestArea) { bestArea = area; bestIdx = i; }
            }
            if (bestIdx >= 0) map[bestIdx].Add(child);
        }
        return map;
    }

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";

    private static string Text(ElementSnapshot node) =>
        !string.IsNullOrEmpty(node.Value) ? node.Value : node.Text ?? "";
}
