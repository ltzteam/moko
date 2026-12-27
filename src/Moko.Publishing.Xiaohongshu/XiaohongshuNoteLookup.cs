using System.Text.RegularExpressions;
using Moko.Publishing;

namespace Moko.Publishing.Xiaohongshu;

public sealed record XiaohongshuNoteMatch(string NoteId, string Url, string AuditStatus, string AuditStatusLabel, string? RejectReason = null);

/// <summary>小红书笔记管理列表的只读解析与回填匹配：只接受账号一致且唯一确定（按 note_id 去重）的候选。</summary>
public static partial class XiaohongshuNoteLookup
{
    public const string NoteManagementUrl = "https://creator.xiaohongshu.com/new/note-manager";
    public const string NoteManagementPageStateId = "note_management";

    private static readonly string[] AccountKeys = ["USER_INFO_FOR_BIZ", "USER_INFO", "snsWebPublishCurrentUser"];
    private static readonly Regex NoteIdRegex = new(@"(?:note_id=|/explore/|/discovery/item/)([A-Za-z0-9]{16,32})", RegexOptions.None, TimeSpan.FromMilliseconds(50));

    public static ObservationQuery BuildQuery(ulong? tabId, IReadOnlyList<SelectorQuery> allSelectors) => new()
    {
        TabId = tabId,
        Selectors = allSelectors.Where(s => s.Key is "xhs.note_row" or "xhs.guard").ToArray(),
        StorageKeys = AccountKeys,
    };

    public static bool IsBlockedPage(Observation observation) =>
        observation.Url.Contains("login", StringComparison.OrdinalIgnoreCase) ||
        observation.PageState.TryGetValue("challenge", out var challenge) && challenge?.GetValue<bool>() == true ||
        observation.Elements.Any(e => e.Key == "xhs.guard" && e.Safe && e.Visible);

    public static XiaohongshuNoteMatch? FindUniqueNoteMatch(Observation observation, string? expectedAccountId, string title, string body)
    {
        if (IsBlockedPage(observation)) return null;
        var account = XiaohongshuAdapter.ReadAccount(observation);
        if (account is null) return null;
        if (!string.IsNullOrWhiteSpace(expectedAccountId) && account.AccountId != expectedAccountId) return null;

        var titleKey = Compact(title);
        var bodyKey = Compact(body);
        var probe = titleKey.Length > 0 ? titleKey : bodyKey.Length >= 8 ? bodyKey[..Math.Min(16, bodyKey.Length)] : "";
        if (probe.Length == 0) return null;

        var matches = new Dictionary<string, List<XiaohongshuNoteMatch>>(StringComparer.Ordinal);
        foreach (var node in observation.Elements.Where(e => e.Key == "xhs.note_row" && e.Safe))
        {
            var text = node.Text ?? "";
            var compactRow = Compact(text);
            if (!compactRow.Contains(probe, StringComparison.Ordinal)) continue;

            var noteId = NoteManagementParser.ExtractNoteIdFromElement(node);
            if (noteId is null) continue;
            var audit = ReadAuditStatus(text);
            if (audit.Status == "unknown" && NoteManagementParser.IsLiveNoteCard(node))
                audit = ("published", "已发布");
            var url = $"https://www.xiaohongshu.com/explore/{noteId}";
            if (!matches.TryGetValue(noteId, out var list)) matches[noteId] = list = [];
            list.Add(new XiaohongshuNoteMatch(noteId, url, audit.Status, audit.Label, audit.Status == "rejected" ? NoteManagementParser.ExtractRejectReason(text) : null));
        }

        if (matches.Count != 1) return null;
        var candidates = matches.Values.Single();
        // 同一篇笔记多处 DOM 副本时取最明确（非 unknown 优先）的状态。
        var best = candidates.OrderByDescending(c => c.AuditStatus != "unknown").ThenByDescending(c => AuditPriority(c.AuditStatus)).First();
        var reason = candidates.Select(c => c.RejectReason).FirstOrDefault(r => !string.IsNullOrWhiteSpace(r));
        return best with { AuditStatusLabel = AuditLabel(best.AuditStatus), RejectReason = reason };
    }

    public static string AuditLabel(string status) => status switch
    {
        "published" => "已发布",
        "reviewing" => "审核中",
        "rejected" => "审核未通过",
        "scheduled" => "定时中",
        _ => "未知",
    };

    private static string? ExtractNoteId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var fromUrl = NoteIdRegex.Match(raw);
        if (fromUrl.Success) return fromUrl.Groups[1].Value;
        return Regex.IsMatch(raw, @"^[A-Za-z0-9]{16,32}$", RegexOptions.None, TimeSpan.FromMilliseconds(50)) ? raw : null;
    }

    private static (string Status, string Label) ReadAuditStatus(string text)
    {
        if (text.Contains("未通过", StringComparison.Ordinal) || text.Contains("不通过", StringComparison.Ordinal) || text.Contains("驳回", StringComparison.Ordinal)) return ("rejected", "审核未通过");
        if (text.Contains("审核中", StringComparison.Ordinal)) return ("reviewing", "审核中");
        if (text.Contains("定时", StringComparison.Ordinal)) return ("scheduled", "定时中");
        if (text.Contains("已发布", StringComparison.Ordinal)) return ("published", "已发布");
        return ("unknown", "未知");
    }

    private static int AuditPriority(string status) => status switch
    {
        "rejected" => 4,
        "reviewing" => 3,
        "scheduled" => 2,
        "published" => 1,
        _ => 0,
    };

    private static string Compact(string? text) =>
        string.Concat((text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

public sealed partial class XiaohongshuAdapter : IPlatformPostPublishReader
{
    string IPlatformPostPublishReader.LookupEntryUrl => XiaohongshuNoteLookup.NoteManagementUrl;

    ObservationQuery IPlatformPostPublishReader.BuildLookupQuery(ulong? tabId) =>
        XiaohongshuNoteLookup.BuildQuery(tabId, Selectors);

    bool IPlatformPostPublishReader.IsLookupBlocked(Observation observation) => XiaohongshuNoteLookup.IsBlockedPage(observation);

    PostPublishNoteMatch? IPlatformPostPublishReader.FindUniqueNoteMatch(Observation observation, string? expectedAccountId, string title, string body) =>
        XiaohongshuNoteLookup.FindUniqueNoteMatch(observation, expectedAccountId, title, body) is { } match
            ? new PostPublishNoteMatch(match.NoteId, match.Url, match.AuditStatus, match.AuditStatusLabel, match.RejectReason)
            : null;
}
