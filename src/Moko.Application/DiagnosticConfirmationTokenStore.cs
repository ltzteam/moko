using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Moko.Application;

/// <summary>
/// 单次有效确认令牌存储：仅由诊断 ViewModel 在用户确认动作后签发，服务端在 execute 前原子消费并校验 tab/脚本哈希与有效期。
/// 令牌无法由模型参数伪造，重放第二次必然失败。
/// </summary>
public sealed class DiagnosticConfirmationTokenStore(TimeProvider? timeProvider = null)
{
    private sealed record Entry(ulong TabId, string ScriptHash, DateTimeOffset ExpiresAt);

    private readonly ConcurrentDictionary<string, Entry> _tokens = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public string Issue(ulong tabId, string script)
    {
        var token = Guid.NewGuid().ToString("N");
        var now = _timeProvider.GetUtcNow();
        foreach (var (key, value) in _tokens)
        {
            if (value.ExpiresAt <= now) _tokens.TryRemove(key, out _);
        }
        _tokens[token] = new Entry(tabId, HashScript(script), now.AddSeconds(60));
        return token;
    }

    public bool Consume(string? token, ulong? tabId, string script)
    {
        if (string.IsNullOrWhiteSpace(token) || tabId is not { } tid || tid == 0) return false;
        // 原子移除保证单次使用，即使并发重放也只有一个请求能消费成功。
        if (!_tokens.TryRemove(token, out var entry)) return false;
        if (entry.ExpiresAt <= _timeProvider.GetUtcNow() || entry.TabId != tid) return false;
        return string.Equals(entry.ScriptHash, HashScript(script), StringComparison.Ordinal);
    }

    private static string HashScript(string script) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(script ?? "")));
}
