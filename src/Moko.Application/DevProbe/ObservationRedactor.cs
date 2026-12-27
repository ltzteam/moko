using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Moko.Publishing;

namespace Moko.Application.DevProbe;

/// <summary>
/// 采集 Observation 落盘前的纯函数脱敏：URL query 非白名单值与 fragment 抹除、storage 敏感字段剔除、
/// 密码框与长文本截断。返回新对象，不修改输入。
/// </summary>
public static class ObservationRedactor
{
    private const int MaxTextLength = 1000;
    private const int MaxValueLength = 2000;
    private const int MaxStorageLength = 2000;
    private const int MaxAttributeLength = 300;

    private static readonly Regex SensitiveKeyRegex = new(
        "token|secret|cookie|password|passwd|ticket|sessionid|authorization|phone|mobile",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(50));

    private static readonly HashSet<string> AllowedQueryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "target", "source", "type", "scenario", "mode", "from", "tab",
    };

    public static Observation Redact(Observation source)
    {
        var elements = new List<ElementSnapshot>(source.Elements.Count);
        foreach (var element in source.Elements)
        {
            var copy = element.DeepCopy();
            var isPassword = string.Equals(copy.Attributes.TryGetValue("type", out var typeValue) ? typeValue : null, "password", StringComparison.OrdinalIgnoreCase)
                || string.Equals(copy.Role, "password", StringComparison.OrdinalIgnoreCase);
            copy.Text = Truncate(copy.Text, MaxTextLength);
            copy.Value = isPassword && !string.IsNullOrEmpty(copy.Value) ? "<redacted>" : Truncate(copy.Value, MaxValueLength);
            foreach (var attrKey in copy.Attributes.Keys.ToArray())
            {
                if (SensitiveKeyRegex.IsMatch(attrKey) || string.Equals(attrKey, "value", StringComparison.OrdinalIgnoreCase) && isPassword)
                    copy.Attributes[attrKey] = "<redacted>";
                else
                    copy.Attributes[attrKey] = Truncate(SanitizeAttributeValue(attrKey, copy.Attributes[attrKey]), MaxAttributeLength) ?? "";
            }
            elements.Add(copy);
        }

        var storage = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, raw) in source.Storage)
        {
            if (string.IsNullOrEmpty(raw))
            {
                storage[key] = raw ?? "";
                continue;
            }
            if (SensitiveKeyRegex.IsMatch(key))
            {
                storage[key] = "<redacted>";
                continue;
            }
            storage[key] = RedactStorageValue(raw);
        }

        var pageState = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var (key, node) in source.PageState)
        {
            if (node is JsonValue value && value.TryGetValue<string>(out var text))
                pageState[key] = JsonValue.Create(Truncate(text, MaxValueLength) ?? "");
            else
                pageState[key] = node?.DeepClone();
        }

        return source.DeepCopy() with
        {
            Url = SanitizeUrl(source.Url),
            Title = Truncate(source.Title, 200) ?? "",
            Elements = elements,
            Storage = storage,
            PageState = pageState,
        };
    }

    public static string SanitizeUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return "";
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            return UriSafeFallback(rawUrl);

        var builder = new StringBuilder();
        builder.Append(uri.Scheme).Append("://").Append(uri.Host.ToLowerInvariant());
        if (!uri.IsDefaultPort) builder.Append(':').Append(uri.Port);
        builder.Append(uri.AbsolutePath);
        if (uri.Query.Length > 1) builder.Append('?').Append(SanitizeQueryString(uri.Query.TrimStart('?')));
        return builder.ToString();
    }

    private static string SanitizeQueryString(string query)
    {
        var parts = query.Split('&', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>();
        foreach (var part in parts)
        {
            var equalsIndex = part.IndexOf('=');
            var rawKey = equalsIndex >= 0 ? part[..equalsIndex] : part;
            string key;
            try { key = Uri.UnescapeDataString(rawKey.Replace('+', ' ')); }
            catch { key = rawKey; }
            var encodedKey = Uri.EscapeDataString(key);
            if (AllowedQueryKeys.Contains(key))
            {
                var rawValue = equalsIndex >= 0 ? part[(equalsIndex + 1)..] : "";
                kept.Add($"{encodedKey}={Truncate(rawValue, 80)}");
            }
            else
            {
                kept.Add($"{encodedKey}=%3Credacted%3E");
            }
        }
        return string.Join('&', kept);
    }

    private static string SanitizeAttributeValue(string attrKey, string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return raw ?? "";
        var value = raw;
        var isUrlAttr = attrKey is "href" or "src" or "data-href" or "action";
        if (isUrlAttr && value.Contains('?', StringComparison.Ordinal))
        {
            if (Uri.TryCreate(value, UriKind.Absolute, out var abs) && (abs.Scheme == "http" || abs.Scheme == "https"))
            {
                value = SanitizeUrl(value);
            }
            else
            {
                var hashIdx = value.IndexOf('#');
                var noFrag = hashIdx >= 0 ? value[..hashIdx] : value;
                var qIdx = noFrag.IndexOf('?');
                value = noFrag[..(qIdx + 1)] + SanitizeQueryString(noFrag[(qIdx + 1)..]);
            }
        }
        // 兜底：非 URL 属性或嵌入 JSON 中残留未编码 xsec_token 也一并抹除（幂等）
        return XsecTokenRegex.Replace(value, "xsec_token=%3Credacted%3E");
    }

    private static readonly Regex XsecTokenRegex = new("xsec_token=[^&\\s\"'<>#]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(50));

    private static string UriSafeFallback(string value) =>
        value.Length <= 200 ? value.Split('#')[0] : value[..200].Split('#')[0];

    private static string RedactStorageValue(string raw)
    {
        try
        {
            var node = JsonNode.Parse(raw);
            if (node is JsonObject obj)
            {
                var cleaned = CleanObject(obj);
                var compact = cleaned.ToJsonString();
                if (compact.Length > MaxStorageLength)
                {
                    // 绝不按字符硬截断 JSON（会产生非法 JSON，导致 userId/redId 回读失败）：优先剔除超长非关键字符串字段。
                    var keysByLength = cleaned
                        .Select(kv => (kv.Key, Length: kv.Value is JsonValue jv && jv.TryGetValue<string>(out var s) ? s.Length : 0))
                        .Where(x => x.Length > 0 && x.Key is not ("userId" or "redId"))
                        .OrderByDescending(x => x.Length)
                        .Select(x => x.Key)
                        .ToList();
                    foreach (var key in keysByLength)
                    {
                        if (compact.Length <= MaxStorageLength) break;
                        cleaned.Remove(key);
                        compact = cleaned.ToJsonString();
                    }
                }
                return compact.Length <= MaxStorageLength ? compact : "{}";
            }
        }
        catch (JsonException) { }

        return Truncate(raw, MaxStorageLength) ?? "";
    }

    private static JsonNode CleanNode(JsonNode node)
    {
        if (node is JsonObject obj) return CleanObject(obj);
        if (node is JsonArray arr) return new JsonArray(arr.Select(n => n is null ? null : CleanNode(n)).ToArray());
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return JsonValue.Create(Truncate(s, 120) ?? "");
        return node.DeepClone();
    }

    private static JsonObject CleanObject(JsonObject obj)
    {
        var result = new JsonObject();
        foreach (var (key, value) in obj)
        {
            if (value is null)
            {
                result[key] = null;
                continue;
            }
            result[key] = SensitiveKeyRegex.IsMatch(key) ? "<redacted>" : CleanNode(value);
        }
        return result;
    }

    private static string? Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return text;
        return text.Length <= max ? text : text[..max] + "…";
    }
}
