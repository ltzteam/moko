using System.Text.RegularExpressions;

namespace Moko.Publishing;

public sealed record ManagedNoteSummary(
    string? NoteId,
    string? Url,
    string Title,
    string Text,
    string StatusCode,
    string StatusLabel,
    string? RejectReason,
    string? ScheduleTime);

/// <summary>笔记管理列表行的纯解析（无平台项目依赖，供回查与模型只读工具共用）。</summary>
public static partial class NoteManagementParser
{
    private static readonly Regex NoteIdRegex = new(@"(?:note_id=|/explore/|/discovery/item/)([A-Za-z0-9]{16,32})", RegexOptions.None, TimeSpan.FromMilliseconds(50));
    private static readonly Regex ImpressionNoteIdRegex = new("\"noteId\"\\s*:\\s*\"([A-Za-z0-9]{16,32})\"", RegexOptions.None, TimeSpan.FromMilliseconds(50));
    private static readonly Regex ScheduleTimeRegex = new(@"\d{4}-\d{1,2}-\d{1,2}\s+\d{1,2}:\d{2}", RegexOptions.None, TimeSpan.FromMilliseconds(50));
    private static readonly Regex ReasonRegex = new(@"原因\s*[:：]\s*([^\n]+)", RegexOptions.None, TimeSpan.FromMilliseconds(50));

    public static IReadOnlyList<ManagedNoteSummary> ParseRows(Observation observation) =>
        observation.Elements.Where(e => e.Key == "xhs.note_row" && e.Safe).Select(ParseRow).ToArray();

    public static ManagedNoteSummary ParseRow(ElementSnapshot node)
    {
        var text = node.Text ?? "";
        var noteId = ExtractNoteIdFromElement(node);
        var (statusCode, statusLabel) = ReadStatus(text);
        // 线上已发布卡片不渲染状态文字标签（仅审核中/未通过/定时发布有标签），无标签且是真实卡片时归为已发布。
        if (statusCode == "unknown" && IsLiveNoteCard(node))
            (statusCode, statusLabel) = ("published", "已发布");

        var titleLines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var title = (titleLines.Length > 1 && titleLines[0] == "置顶" ? titleLines[1] : titleLines.FirstOrDefault() ?? "").Trim();
        return new ManagedNoteSummary(
            noteId,
            noteId is null ? null : $"https://www.xiaohongshu.com/explore/{noteId}",
            title,
            text,
            statusCode,
            statusLabel,
            statusCode == "rejected" ? ExtractRejectReason(text) : null,
            ScheduleTimeRegex.Match(text) is { Success: true } m ? m.Value : null);
    }

    public static bool IsLiveNoteCard(ElementSnapshot node) =>
        node.Attributes.GetValueOrDefault("data-impression") is { Length: > 0 } ||
        (node.Attributes.GetValueOrDefault("class") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains("note-card");

    public static string? ExtractNoteIdFromElement(ElementSnapshot node)
    {
        var direct = node.Attributes.GetValueOrDefault("data-note-id");
        if (!string.IsNullOrWhiteSpace(direct) && ExtractNoteId(direct) is { } fromAttr) return fromAttr;
        var fromHref = ExtractNoteId(node.Attributes.GetValueOrDefault("href"));
        if (fromHref is not null) return fromHref;
        // 线上 .note-card 无 href/data-note-id，noteId 位于埋点属性 data-impression 的 JSON 中。
        var impression = node.Attributes.GetValueOrDefault("data-impression")?.Replace("\\\"", "\"", StringComparison.Ordinal);
        if (impression is not null && ImpressionNoteIdRegex.Match(impression) is { Success: true } m)
            return m.Groups[1].Value;
        return null;
    }

    public static string? ExtractRejectReason(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (ReasonRegex.Match(text) is { Success: true } m)
        {
            var value = m.Groups[1].Value.Trim();
            return value.Length > 200 ? value[..200] : value;
        }
        var line = text.Split('\n').FirstOrDefault(l => l.Contains("原因", StringComparison.Ordinal) || l.Contains("未通过", StringComparison.Ordinal));
        var fallback = line?.Trim();
        if (string.IsNullOrWhiteSpace(fallback)) return null;
        return fallback.Length > 200 ? fallback[..200] : fallback;
    }

    public static string? ExtractNoteId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (NoteIdRegex.Match(raw) is { Success: true } m) return m.Groups[1].Value;
        return Regex.IsMatch(raw, @"^[A-Za-z0-9]{16,32}$", RegexOptions.None, TimeSpan.FromMilliseconds(50)) ? raw : null;
    }

    public static (string Status, string Label) ReadStatus(string text)
    {
        if (text.Contains("未通过", StringComparison.Ordinal) || text.Contains("不通过", StringComparison.Ordinal) || text.Contains("驳回", StringComparison.Ordinal)) return ("rejected", "审核未通过");
        if (text.Contains("审核中", StringComparison.Ordinal)) return ("reviewing", "审核中");
        if (text.Contains("定时中", StringComparison.Ordinal) || text.Contains("定时发布", StringComparison.Ordinal)) return ("scheduled", "定时中");
        if (text.Contains("已发布", StringComparison.Ordinal)) return ("published", "已发布");
        return ("unknown", "未知");
    }
}
