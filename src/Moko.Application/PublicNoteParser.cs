using System.Globalization;
using System.Text.RegularExpressions;
using Moko.Publishing;

namespace Moko.Application;

/// <summary>
/// 公域小红书笔记详情解析（严格限定 #noteContainer 作用域，忽略弹层背后的列表卡片）。
/// </summary>
public static partial class PublicNoteParser
{
    public const int MaxBodyLength = 4000;

    public static PublicNoteDetail? Parse(Observation observation)
    {
        if (!observation.Elements.Any(e => e.Key == "xhs.pub_note_container" && e.Safe)) return null;

        var noteId = ExtractNoteId(observation.Url);
        var rawBody = FirstValue(observation, "xhs.pub_note_desc") ?? "";
        var trimmedBody = rawBody.Trim();
        var bodyTruncated = trimmedBody.Length > MaxBodyLength;
        var body = bodyTruncated ? trimmedBody[..MaxBodyLength] : trimmedBody;

        var tags = observation.Elements
            .Where(e => e.Key == "xhs.pub_note_tag" && e.Safe)
            .Select(e => Text(e).Trim().TrimStart('#').Trim())
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var likeText = FirstValue(observation, "xhs.pub_note_like_count");
        var collectText = FirstValue(observation, "xhs.pub_note_collect_count");
        var chatText = FirstValue(observation, "xhs.pub_note_chat");

        var titleText = (FirstValue(observation, "xhs.pub_note_title") ?? "").Trim();
        return new PublicNoteDetail
        {
            NoteId = noteId,
            Url = noteId is not null ? $"https://www.xiaohongshu.com/explore/{noteId}" : StripQuery(observation.Url),
            Title = titleText,
            Body = body,
            BodyTruncated = bodyTruncated,
            Tags = tags,
            AuthorName = (FirstValue(observation, "xhs.pub_note_author") ?? "").Trim(),
            PublishedOrEditedText = Clean(FirstValue(observation, "xhs.pub_note_date")),
            LikeCountText = Clean(likeText),
            LikeCount = ParseCount(likeText),
            CollectCountText = Clean(collectText),
            CollectCount = ParseCount(collectText),
            CommentCountText = Clean(chatText),
            CommentCount = ParseCount(chatText),
            IsLiked = ReadUseState(observation, "xhs.pub_note_like_use", "#liked", "#like_b"),
            IsCollected = ReadUseState(observation, "xhs.pub_note_collect_use", "#collected", "#collect"),
            MediaKind = observation.Elements.Any(e => e.Key == "xhs.pub_video_player" && e.Safe) ? "video" : (titleText.Length == 0 && body.Length == 0 ? "unknown" : "image"),
            AccountId = PublicAccountIdentity.ExtractUserId(observation),
        };
    }

    public static string? ExtractNoteId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var m = NotePathRegex().Match(url);
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
    }

    public static long? ParseCount(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var m = CountRegex().Match(raw.Trim().Replace(",", "", StringComparison.Ordinal));
        if (!m.Success) return null;
        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return null;
        if (m.Groups[2].Success) value *= 10000;
        if (value < 0 || value > long.MaxValue) return null;
        return (long)Math.Round(value, MidpointRounding.AwayFromZero);
    }

    private static bool? ReadUseState(Observation obs, string key, string onSuffix, string offSuffix)
    {
        var node = obs.Elements.FirstOrDefault(e => e.Key == key && e.Safe);
        if (node is null) return null;
        var href = node.Attributes.GetValueOrDefault("href") ?? node.Attributes.GetValueOrDefault("xlink:href");
        if (string.IsNullOrWhiteSpace(href)) return null;
        if (href.EndsWith(onSuffix, StringComparison.OrdinalIgnoreCase)) return true;
        if (href.EndsWith(offSuffix, StringComparison.OrdinalIgnoreCase)) return false;
        return null;
    }

    private static string? FirstValue(Observation obs, string key)
    {
        var node = obs.Elements.FirstOrDefault(e => e.Key == key && e.Safe);
        return node is null ? null : Text(node);
    }

    private static string Text(ElementSnapshot node) =>
        !string.IsNullOrEmpty(node.Value) ? node.Value : node.Text ?? "";

    private static string? Clean(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();

    private static string? StripQuery(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var idx = url.IndexOfAny(['?', '#']);
        return idx >= 0 ? url[..idx] : url;
    }

    [GeneratedRegex(@"/(?:explore|search_result)/([0-9a-fA-F]{24})(?:[/?#]|$)", RegexOptions.CultureInvariant, 100)]
    private static partial Regex NotePathRegex();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*([万wW])?", RegexOptions.CultureInvariant, 100)]
    private static partial Regex CountRegex();
}
