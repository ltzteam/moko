namespace Moko.Publishing;

public sealed record PostPublishNoteMatch(string NoteId, string Url, string StatusCode, string StatusLabel, string? RejectReason = null);

/// <summary>支持发布后只读回查笔记链接/审核状态的平台适配器。只允许只读观察与打开只读入口页，绝不点击或重发。</summary>
public interface IPlatformPostPublishReader
{
    string LookupEntryUrl { get; }
    ObservationQuery BuildLookupQuery(ulong? tabId);
    bool IsLookupBlocked(Observation observation);
    PostPublishNoteMatch? FindUniqueNoteMatch(Observation observation, string? expectedAccountId, string title, string body);
}
