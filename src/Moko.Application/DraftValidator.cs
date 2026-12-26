using System.Text.Json;
using Moko.Domain;
using Moko.Publishing;

namespace Moko.Application;

/// <summary>共享平台内容校验入口：直接复用平台 Adapter 的 Validate，保证编辑期与发布前规则一致。</summary>
public sealed class DraftValidator(IReadOnlyDictionary<string, IPlatformAdapter> adapters)
{
    public IReadOnlyList<ValidationIssue> Validate(string platformId, DraftContent content, IReadOnlyList<string> assetPaths, long sourceRevision = 0, long revision = 0)
    {
        if (!adapters.TryGetValue(platformId, out var adapter))
        {
            throw new InvalidOperationException($"不支持的平台：{platformId}");
        }
        var config = PublishDraft.DefaultConfig();
        if (content.Options is { } options) config["platform_options"] = JsonSerializer.SerializeToNode(options, MokoJson.Options);
        var publishDraft = new PublishDraft(
            "validation", platformId, sourceRevision, revision,
            content.Title, content.Body, assetPaths, content.Topics, config);
        return adapter.Validate(publishDraft);
    }
}
