using System.Collections.Concurrent;

namespace Moko.Application;

/// <summary>
/// 记录本次运行中最近通过受控搜索返回过的 noteId → keyword 上下文，
/// 供按 noteId 打开详情时在当前列表找不到卡片的情况下重新搜索定位（不保存也不拼接 xsec_token）。
/// </summary>
public sealed class PublicNoteSearchMemory
{
    public static PublicNoteSearchMemory Shared { get; } = new();
    private const int MaxEntries = 1000;
    private sealed record Entry(string Keyword, ulong? TabId);
    private readonly ConcurrentDictionary<string, Entry> _keywordsByNoteId = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _insertionOrder = new();

    public void Remember(string keyword, IEnumerable<string> noteIds, ulong? tabId = null)
    {
        var trimmed = (keyword ?? "").Trim();
        if (trimmed.Length == 0) return;
        foreach (var rawId in noteIds)
        {
            var id = (rawId ?? "").Trim().ToLowerInvariant();
            if (id.Length == 0) continue;
            var entry = new Entry(trimmed, tabId);
            if (_keywordsByNoteId.TryAdd(id, entry))
            {
                _insertionOrder.Enqueue(id);
                while (_insertionOrder.Count > MaxEntries && _insertionOrder.TryDequeue(out var oldest))
                    _keywordsByNoteId.TryRemove(oldest, out _);
            }
            else
            {
                _keywordsByNoteId[id] = entry;
            }
        }
    }

    public bool TryGetKeyword(string noteId, out string keyword)
    {
        var ok = TryGetContext(noteId, out keyword, out _);
        return ok;
    }

    public bool TryGetContext(string noteId, out string keyword, out ulong? tabId)
    {
        var id = (noteId ?? "").Trim().ToLowerInvariant();
        if (_keywordsByNoteId.TryGetValue(id, out var entry))
        {
            keyword = entry.Keyword;
            tabId = entry.TabId;
            return true;
        }
        keyword = "";
        tabId = null;
        return false;
    }
}
