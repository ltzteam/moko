using System.Text.RegularExpressions;
using Moko.Domain;
using Moko.Publishing;

namespace Moko.Application;

public static partial class NoteCommentParser
{
    public static IReadOnlyList<NoteCommentItem> Parse(Observation observation)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<NoteCommentItem>();
        foreach (var node in observation.Elements.Where(e => e.Key == "xhs.comment_row" && e.Safe))
        {
            var id = node.Attributes.GetValueOrDefault("data-comment-id");
            if (string.IsNullOrWhiteSpace(id)) id = node.Attributes.GetValueOrDefault("id");
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
            var text = node.Text ?? "";
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var author = node.Attributes.GetValueOrDefault("data-author") is { Length: > 0 } a ? a : lines.FirstOrDefault() ?? "";
            var bodyLines = lines.Length > 1 ? lines.Skip(1).ToArray() : lines;
            var body = string.Join("\n", bodyLines.Where(l => !Regex.IsMatch(l, @"^\d+\s*赞$"))).Trim();
            if (body.Length == 0) body = text.Trim();
            var likeMatch = Regex.Match(text, @"(\d[\d,]*)\s*赞", RegexOptions.None, TimeSpan.FromMilliseconds(50));
            var like = likeMatch.Success ? likeMatch.Value : null;
            var isAuthor = node.Attributes.GetValueOrDefault("data-is-author") == "true" || text.Contains("作者", StringComparison.Ordinal);
            var timeMatch = Regex.Match(text, @"\d{4}-\d{1,2}-\d{1,2}(?:\s+\d{1,2}:\d{2})?|\d+\s*(?:分钟|小时|天)前", RegexOptions.None, TimeSpan.FromMilliseconds(50));
            result.Add(new NoteCommentItem(id, author, body, like, isAuthor, timeMatch.Success ? timeMatch.Value : null));
        }
        return result;
    }
}
