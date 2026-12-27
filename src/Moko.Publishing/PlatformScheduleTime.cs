using System.Globalization;

namespace Moko.Publishing;

/// <summary>平台定时发布时间的统一解析与展示约定：统一按 Asia/Shanghai（北京时间）填写、回读与展示。</summary>
public static class PlatformScheduleTime
{
    public const string DisplayFormat = "yyyy-MM-dd HH:mm";

    private static readonly Lazy<TimeZoneInfo> ShanghaiZone = new(() =>
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai"); }
        catch { return TimeZoneInfo.FindSystemTimeZoneById("China Standard Time"); }
    });

    public static string FormatShanghai(DateTimeOffset value) =>
        TimeZoneInfo.ConvertTime(value.ToUniversalTime(), ShanghaiZone.Value).ToString(DisplayFormat, CultureInfo.InvariantCulture);

    public static bool TryParseShanghai(string? text, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (DateTime.TryParseExact(trimmed, [DisplayFormat, "yyyy/M/d H:mm", "yyyy-MM-ddTHH:mm", "yyyy-MM-dd HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var naive))
        {
            var local = DateTime.SpecifyKind(naive, DateTimeKind.Unspecified);
            value = new DateTimeOffset(local, ShanghaiZone.Value.GetUtcOffset(local));
            return true;
        }
        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            value = parsed;
            return true;
        }
        return false;
    }

    public static string NormalizeDisplay(string? raw)
    {
        var text = (raw ?? "").Trim().Replace('T', ' ').Replace('/', '-');
        while (text.Contains("  ", StringComparison.Ordinal)) text = text.Replace("  ", " ", StringComparison.Ordinal);
        if (text.Length == 19 && text[10] == ' ' && text.EndsWith(":00", StringComparison.Ordinal)) text = text[..16];
        return text;
    }
}
