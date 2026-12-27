using Moko.Domain;

namespace Moko.Application;

public static class PublicInteractionLimits
{
    public static readonly TimeSpan MinIntervalBetweenWrites = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan ToggleCooldownWindow = TimeSpan.FromMinutes(10);
    public const int MaxLikesPerHour = 30;
    public const int MaxCollectsPerHour = 20;
    public const int MaxCommentsPerHour = 10;

    public static int HourlyQuotaFor(string kind) => kind switch
    {
        "like" => MaxLikesPerHour,
        "collect" => MaxCollectsPerHour,
        _ => MaxCommentsPerHour,
    };
}

public sealed record PublicRateDecision(bool Allowed, string Code, string Message, int? RetryAfterSeconds = null)
{
    public static PublicRateDecision Ok() => new(true, "", "");
}

/// <summary>
/// 公域写互动频率护栏：最小间隔 3 秒 + 每小时配额（查 SQLite 审计持久化恢复）+ 赞藏同目标 10 分钟内禁止反复横跳。
/// 所有阈值均为工程常量，绝不通过模型工具参数暴露。
/// </summary>
public sealed class PublicInteractionRateLimiter(IMokoStore store)
{
    private readonly object _sync = new();
    private DateTimeOffset? _lastWriteAt;
    private readonly Dictionary<string, List<(DateTimeOffset At, bool Target)>> _directionHistory = new(StringComparer.Ordinal);

    public PublicRateDecision Check(string kind, string noteId, bool? targetEnabled, DateTimeOffset at)
    {
        lock (_sync)
        {
            if (_lastWriteAt is { } last && at - last < PublicInteractionLimits.MinIntervalBetweenWrites)
            {
                var retrySec = Math.Max(1, (int)Math.Ceiling((PublicInteractionLimits.MinIntervalBetweenWrites - (at - last)).TotalSeconds));
                return new PublicRateDecision(false, "rate_limited", $"距上一次公域互动不足 {PublicInteractionLimits.MinIntervalBetweenWrites.TotalSeconds:0} 秒，请稍后再试。", retrySec);
            }

            var hourlyQuota = PublicInteractionLimits.HourlyQuotaFor(kind);
            var count = store.CountPublicInteractionsSince(kind, "changed", at.AddHours(-1));
            if (count >= hourlyQuota)
                return new PublicRateDecision(false, "rate_limited", $"过去一小时内该类公域互动已达安全上限（{hourlyQuota} 次/小时），请稍后再试。", 600);

            if (targetEnabled is { } desired && kind is "like" or "collect")
            {
                var key = $"{kind}:{noteId}";
                var cutoff = at - PublicInteractionLimits.ToggleCooldownWindow;
                var history = _directionHistory.TryGetValue(key, out var existing) ? existing : new List<(DateTimeOffset At, bool Target)>();
                history.RemoveAll(h => h.At < cutoff);
                _directionHistory[key] = history;
                if (history.Count >= 2 && history[^1].Target != desired)
                    return new PublicRateDecision(false, "toggle_cooldown", "同一笔记在短时间内已发生反复切换，已进入防抖动冷却，请稍后再试。");
            }

            return PublicRateDecision.Ok();
        }
    }

    /// <summary>物理点击已发生时调用（即使回读 unverified 也启动最小间隔冷却，防连续试探点击）。</summary>
    public void RecordAttempt(DateTimeOffset at)
    {
        lock (_sync)
        {
            if (_lastWriteAt is null || at > _lastWriteAt.Value) _lastWriteAt = at;
        }
    }

    public void RecordSuccess(string kind, string noteId, bool? targetEnabled, DateTimeOffset at)
    {
        lock (_sync)
        {
            _lastWriteAt = at;
            if (targetEnabled is { } desired && kind is "like" or "collect")
            {
                var key = $"{kind}:{noteId}";
                var cutoff = at - PublicInteractionLimits.ToggleCooldownWindow;
                var history = _directionHistory.TryGetValue(key, out var existing) ? existing : new List<(DateTimeOffset At, bool Target)>();
                history.RemoveAll(h => h.At < cutoff);
                history.Add((at, desired));
                _directionHistory[key] = history;
            }
        }
    }
}
