namespace Moko.Application;

public sealed record PublicNoteCommentParseResult
{
    public IReadOnlyList<PublicNoteCommentItem> Threads { get; init; } = [];
    public int LoadedCount { get; init; }
    public bool HasMoreExpandable { get; init; }
    public bool PartialParse { get; init; }
    public int UnattachedRepliesCount { get; init; }
}

/// <summary>
/// 公域笔记详情评论区解析：按文档顺序将 .comment-item 与 .comment-item.comment-item-sub 重建为主评论 + replies 树。
/// 叶子子选择器（.note-text/.author/.date/.like）数量与行数不一致时宁可留空对应字段并标 PartialParse，绝不错位串评论。
/// </summary>
public static class PublicNoteCommentParser
{
    public const int MaxBodyLength = 1000;

    public static PublicNoteCommentParseResult Parse(Moko.Publishing.Observation observation, int limit)
    {
        var safeLimit = Math.Clamp(limit, 1, 100);
        var items = observation.Elements.Where(e => e.Key == "xhs.pub_comment_item" && e.Safe).ToList();
        var bodies = observation.Elements.Where(e => e.Key == "xhs.pub_comment_body" && e.Safe).ToList();
        var authors = observation.Elements.Where(e => e.Key == "xhs.pub_comment_author" && e.Safe).ToList();
        var dates = observation.Elements.Where(e => e.Key == "xhs.pub_comment_date" && e.Safe).ToList();
        var likes = observation.Elements.Where(e => e.Key == "xhs.pub_comment_like" && e.Safe).ToList();

        var partial = items.Count == 0 && observation.Elements.Any(e => e.Key == "xhs.pub_comment_thread" && e.Safe);
        var bodyOk = bodies.Count == items.Count;
        var authorOk = authors.Count == items.Count;
        var dateOk = dates.Count == items.Count;
        var likeOk = likes.Count == items.Count;
        if (!bodyOk || !authorOk || !dateOk || !likeOk) partial = true;

        var threads = new List<PublicNoteCommentItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lastMainIncluded = false;
        var unattached = 0;

        for (var i = 0; i < items.Count; i++)
        {
            var node = items[i];
            var rawId = node.Attributes.GetValueOrDefault("id") ?? "";
            var commentId = rawId.StartsWith("comment-", StringComparison.Ordinal) ? rawId["comment-".Length..] : rawId;
            if (commentId.Length == 0 || !seen.Add(commentId)) continue;

            var classes = node.Attributes.GetValueOrDefault("class") ?? "";
            var isSub = classes.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("comment-item-sub", StringComparer.Ordinal);

            var bodyRaw = bodyOk ? Text(bodies[i]).Trim() : "";
            var bodyTruncated = bodyRaw.Length > MaxBodyLength;
            if (bodyTruncated) partial = true;
            var body = bodyTruncated ? bodyRaw[..MaxBodyLength] : bodyRaw;

            var authorRaw = authorOk ? Text(authors[i]).Trim() : "";
            var authorLines = authorRaw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var author = authorLines.FirstOrDefault() ?? "";
            var isAuthor = authorLines.Skip(1).Any(l => l == "作者") || authorRaw == "作者" || node.Attributes.GetValueOrDefault("data-is-author") == "true";
            var likeText = likeOk ? Text(likes[i]).Trim() : null;

            if (!isSub)
            {
                lastMainIncluded = threads.Count < safeLimit;
                if (lastMainIncluded)
                {
                    threads.Add(new PublicNoteCommentItem
                    {
                        CommentId = commentId,
                        ParentCommentId = null,
                        Author = author,
                        IsAuthor = isAuthor,
                        Body = body,
                        LikeText = string.IsNullOrEmpty(likeText) ? null : likeText,
                        LikeCountText = string.IsNullOrEmpty(likeText) ? null : likeText,
                        LikeCount = PublicNoteParser.ParseCount(likeText),
                        TimeLocationText = dateOk && !string.IsNullOrWhiteSpace(Text(dates[i])) ? Text(dates[i]).Trim() : null,
                    });
                }
            }
            else
            {
                // 子评论挂到最近一个已收录的主评论下；若所属主评论被 limit 跳过则一并跳过，绝不错挂到上一条主评论下
                if (lastMainIncluded && threads.Count > 0)
                {
                    var parent = threads[^1];
                    parent.Replies.Add(new PublicNoteCommentItem
                    {
                        CommentId = commentId,
                        ParentCommentId = parent.CommentId,
                        Author = author,
                        IsAuthor = isAuthor,
                        Body = body,
                        LikeText = string.IsNullOrEmpty(likeText) ? null : likeText,
                        LikeCountText = string.IsNullOrEmpty(likeText) ? null : likeText,
                        LikeCount = PublicNoteParser.ParseCount(likeText),
                        TimeLocationText = dateOk && !string.IsNullOrWhiteSpace(Text(dates[i])) ? Text(dates[i]).Trim() : null,
                    });
                }
                else unattached++;
            }
        }

        return new PublicNoteCommentParseResult
        {
            Threads = threads,
            LoadedCount = items.Count,
            HasMoreExpandable = observation.Elements.Any(e => e.Key == "xhs.pub_comment_expand" && e.Safe),
            PartialParse = partial,
            UnattachedRepliesCount = unattached,
        };
    }

    private static string Text(Moko.Publishing.ElementSnapshot node) =>
        !string.IsNullOrEmpty(node.Value) ? node.Value : node.Text ?? "";
}
