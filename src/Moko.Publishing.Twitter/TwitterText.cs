using System.Text.RegularExpressions;

namespace Moko.Publishing.Twitter;

/// <summary>Twitter 文本长度与话题拼接规则：CJK 等按 2 计，链接按 23 计，上限 280。</summary>
public static partial class TwitterText
{
    public const int MaxWeightedLength = 280;

    public static string BuildText(string? body, IEnumerable<string> tags)
    {
        var normalizedBody = (body ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hashtags = tags
            .Select(CleanTag)
            .Where(tag => tag.Length > 0 && seen.Add(tag))
            .Select(tag => $"#{tag}")
            .ToArray();
        var tagLine = string.Join(' ', hashtags);
        return string.Join('\n', new[] { normalizedBody, tagLine }.Where(part => part.Length > 0));
    }

    public static string CleanTag(string? tag) => (tag ?? "").Trim().TrimStart('#').Trim();

    public static int WeightedLength(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var weight = 0;
        var cursor = 0;
        foreach (Match match in UrlPattern().Matches(text))
        {
            if (match.Index > cursor) weight += SegmentWeight(text.AsSpan(cursor, match.Index - cursor));
            weight += 23;
            cursor = match.Index + match.Length;
        }
        if (cursor < text.Length) weight += SegmentWeight(text.AsSpan(cursor));
        return weight;
    }

    private static int SegmentWeight(ReadOnlySpan<char> segment)
    {
        var weight = 0;
        foreach (var rune in segment.EnumerateRunes())
        {
            var value = rune.Value;
            var isSingleWeight = value is <= 0x10FF or >= 0x2000 and <= 0x200D or >= 0x2010 and <= 0x201F or >= 0x2032 and <= 0x2037;
            weight += isSingleWeight ? 1 : 2;
        }
        return weight;
    }

    [GeneratedRegex(@"(?:https?://|www\.)[A-Za-z0-9\-._~:/?#\[\]@!$&'()*+,;=%]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();
}
