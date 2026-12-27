using System.Globalization;
using System.Text.RegularExpressions;

namespace Moko.Publishing;

public sealed record ParsedNoteMetrics(
    string NoteId,
    double? Impressions,
    double? Views,
    double? Likes,
    double? Collects,
    double? Comments,
    double? Shares,
    double? Follows,
    double? CompletionRate,
    string? Title = null);

/// <summary>数据中心笔记指标行解析：支持千分位、万/亿、百分号与「-」缺失值（缺失存 null 而非 0），兼容线上固定列序表格与合成属性行。</summary>
public static partial class NoteMetricsParser
{
    public static double? ParseNumber(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim();
        if (text == "-") return null;
        var match = Regex.Match(text, @"^([0-9][0-9,]*(?:\.[0-9]+)?)\s*(亿|万)?", RegexOptions.None, TimeSpan.FromMilliseconds(50));
        if (!match.Success) return null;
        if (!double.TryParse(match.Groups[1].Value.Replace(",", "", StringComparison.Ordinal), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            return null;
        value *= match.Groups[2].Value switch { "亿" => 100_000_000d, "万" => 10_000d, _ => 1d };
        return Math.Round(value, 2);
    }

    public static double? ParsePercent(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim().TrimEnd('%').Trim();
        return ParseNumber(text);
    }

    public static IReadOnlyList<ParsedNoteMetrics> ParseElements(Observation observation)
    {
        var result = new List<ParsedNoteMetrics>();
        foreach (var node in observation.Elements.Where(e => e.Key == "xhs.analytics_row" && e.Safe))
        {
            var noteId = node.Attributes.GetValueOrDefault("data-note-id");
            if (string.IsNullOrWhiteSpace(noteId)) noteId = NoteManagementParser.ExtractNoteId(node.Attributes.GetValueOrDefault("href"));

            var fullText = string.IsNullOrEmpty(node.Value) ? (node.Text ?? "") : node.Value;
            var cells = fullText.Split('\t').Select(c => c.Trim()).ToArray();
            if (string.IsNullOrWhiteSpace(noteId) && cells.Length >= 9 && cells[0].Contains("发布于", StringComparison.Ordinal))
            {
                // 线上内容分析表格列序：笔记基础信息 | 曝光 | 观看 | 封面点击率 | 点赞 | 评论 | 收藏 | 涨粉 | 分享 | 人均观看时长 | 弹幕 | 操作
                // 行内 DOM 无 noteId/href 时保留行标题用于人工/AI 对照，不编造 noteId。
                var titleRaw = cells[0].Split("发布于")[0].Trim();
                var titleLines = titleRaw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var title = titleLines.LastOrDefault() ?? titleRaw;
                result.Add(new ParsedNoteMetrics(
                    "",
                    ParseNumber(cells[1]),
                    ParseNumber(cells[2]),
                    ParseNumber(cells[4]),
                    ParseNumber(cells[6]),
                    ParseNumber(cells[5]),
                    ParseNumber(cells[8]),
                    ParseNumber(cells[7]),
                    null,
                    title.Length > 120 ? title[..120] : title));
                continue;
            }

            if (string.IsNullOrWhiteSpace(noteId)) continue;
            result.Add(new ParsedNoteMetrics(
                noteId,
                Metric(node, "data-impressions", false, "曝光", "展现"),
                Metric(node, "data-views", false, "观看", "播放", "阅读"),
                Metric(node, "data-likes", false, "点赞"),
                Metric(node, "data-collects", false, "收藏"),
                Metric(node, "data-comments", false, "评论"),
                Metric(node, "data-shares", false, "分享"),
                Metric(node, "data-follows", false, "涨粉", "新增关注"),
                Metric(node, "data-completion", true, "完播率")));
        }
        return result;
    }

    private static double? Metric(ElementSnapshot node, string attrKey, bool percent, params string[] labels)
    {
        if (node.Attributes.GetValueOrDefault(attrKey) is { Length: > 0 } attrValue)
            return percent ? ParsePercent(attrValue) : ParseNumber(attrValue);
        var text = node.Text ?? "";
        foreach (var label in labels)
        {
            var match = Regex.Match(text, $"(?:{Regex.Escape(label)})\\s*[:：]?\\s*(-|[0-9][0-9,\\.]*\\s*(?:亿|万)?%?)", RegexOptions.None, TimeSpan.FromMilliseconds(50));
            if (match.Success)
            {
                var raw = match.Groups[1].Value;
                return percent ? ParsePercent(raw) : ParseNumber(raw);
            }
        }
        return null;
    }
}
