using System.Text.RegularExpressions;
using Moko.Publishing;

namespace Moko.Application;

/// <summary>
/// 小红书公域（www.xiaohongshu.com）当前登录账号身份解析。
/// www 域与创作者中心 localStorage 按 origin 隔离，USER_INFO_FOR_BIZ 在 www 域为空；
/// 已实机验证左侧导航「我」链接 href 为 /user/profile/{24位hex userId}。
/// </summary>
public static partial class PublicAccountIdentity
{
    public static string? ExtractUserId(Observation observation)
    {
        foreach (var node in observation.Elements.Where(e => e.Key == "xhs.pub_profile_self_link" && e.Safe))
        {
            if (!node.Attributes.TryGetValue("href", out var href) || string.IsNullOrWhiteSpace(href)) continue;
            var id = ExtractUserIdFromHref(href);
            if (id is not null) return id;
        }
        return null;
    }

    public static string? ExtractUserIdFromHref(string? href)
    {
        if (string.IsNullOrWhiteSpace(href)) return null;
        var match = SelfProfileRegex().Match(href.Trim());
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    [GeneratedRegex(@"/user/profile/([0-9a-fA-F]{24})(?:[/?#]|$)", RegexOptions.CultureInvariant, 100)]
    private static partial Regex SelfProfileRegex();
}
