using Moko.Domain;

namespace Moko.Application;

/// <summary>绑定/切换目标账号时套用账号档案默认偏好：仅应用档案显式配置的默认项，保留草稿定时、封面、地点等手改字段。</summary>
public static class AccountBindingRules
{
    public static PlatformDraftOptions ApplyDefaults(PlatformDraftOptions current, PlatformDraftOptions? defaults, string? targetAccountId)
    {
        var result = current with { TargetAccountId = targetAccountId };
        if (defaults is null) return result;
        return result with
        {
            Visibility = result.Visibility ?? defaults.Visibility,
            OriginalDeclaration = result.OriginalDeclaration || defaults.OriginalDeclaration,
            AiContentDeclaration = result.AiContentDeclaration || defaults.AiContentDeclaration,
            CollectionName = result.CollectionName ?? defaults.CollectionName,
            CreateNewCollection = current.CollectionName is null && defaults.CollectionName is not null ? defaults.CreateNewCollection : result.CreateNewCollection,
        };
    }
}
