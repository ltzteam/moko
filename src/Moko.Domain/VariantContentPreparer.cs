namespace Moko.Domain;

public sealed record VariantPreparation(DraftContent Content, IReadOnlyList<Guid> DroppedAssetIds);

/// <summary>跨平台版本派生的确定性基础整理：不截断正文，仅清理话题并按目标平台选图。</summary>
public static class VariantContentPreparer
{
    public static VariantPreparation Prepare(DraftContent source, string targetPlatformId)
    {
        var maxImages = PlatformIds.MaxImages(targetPlatformId);
        var topics = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in source.Topics)
        {
            var tag = raw.Trim().TrimStart('#').Trim();
            tag = targetPlatformId == PlatformIds.Twitter
                ? string.Concat(tag.Where(ch => !char.IsWhiteSpace(ch)))
                : tag.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
            if (tag.Length > 0 && seen.Add(tag)) topics.Add(tag);
        }

        var title = targetPlatformId == PlatformIds.Twitter ? source.Title : ProvisionalTitle(source);
        var kept = source.AssetIds.Take(maxImages).ToArray();
        var dropped = source.AssetIds.Skip(maxImages).ToArray();
        return new VariantPreparation(new DraftContent(title, source.Body, topics, kept), dropped);
    }

    private static string ProvisionalTitle(DraftContent source)
    {
        if (source.Title.Length > 0) return source.Title;
        var firstLine = source.Body.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? source.Body.Trim();
        if (firstLine.Length <= 20) return firstLine;
        var prefix = firstLine[..20];
        return char.IsHighSurrogate(prefix[^1]) ? prefix[..^1] : prefix;
    }
}
