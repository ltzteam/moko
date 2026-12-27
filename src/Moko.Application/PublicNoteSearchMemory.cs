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
    private readonly ConcurrentDictionary<string, string> _keywordsByNoteId = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _insertionOrder = new();

    public void Remember(string keyword, IEnumerable<string> noteIds)
    {
        var trimmed = (keyword ?? "").Trim();
        if (trimmed.Length == 0) return;
        foreach (var rawId in noteIds)
        {
            var id = (rawId ?? "").Trim().ToLowerInvariant();
            if (id.Length == 0) continue;
            if (_keywordsByNoteId.TryAdd(id, trimmed))
            {
                _insertionOrder.Enqueue(id);
                while (_insertionOrder.Count > MaxEntries && _insertionOrder.TryDequeue(out var oldest))
                    _keywordsByNoteId.TryRemove(oldest, out _);
            }
            else
            {
                _keywordsByNoteId[id] = trimmed;
            }
        }
    }

    public bool TryGetKeyword(string noteId, out string keyword)
    {
        var id = (noteId ?? "").Trim().ToLowerInvariant();
        return _keywordsByNoteId.TryGetValue(id, out keyword!);
    }
}
