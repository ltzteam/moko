using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Domain;

namespace Moko.Application;

public sealed class CreativeTools(IMokoStore store, CreationService creations, Guid sessionId, IReadOnlySet<Guid> allowedAssetIds)
{
    public static IReadOnlyList<ModelToolDefinition> Definitions { get; } =
    [
        new("create_draft", "当用户明确要求形成一篇可编辑的小红书或 Twitter 创作时创建作品。普通讨论、选题或建议不要调用。用户提到 Twitter、X、推文、发推时使用 platform=twitter。", ObjectSchema(new JsonObject
        {
            ["platform"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("xiaohongshu", "twitter"), ["description"] = "目标平台，默认 xiaohongshu" },
            ["title"] = StringSchema("笔记标题；Twitter 帖子可留空"),
            ["body"] = StringSchema("笔记正文或推文正文（推文无需手写 # 话题，放在 topics）"),
            ["topics"] = ArraySchema("结构化话题/标签，不带 #"),
            ["asset_ids"] = ArraySchema("用户已提供且允许用于作品的图片 ID"),
        }, ["title", "body"])),
        new("get_current_draft", "读取当前会话最新创作、revision 和图片顺序。", ObjectSchema([], [])),
        new("update_draft", "按用户明确修改要求直接更新当前创作。必须携带最新 revision；建议类回复不要调用。", ObjectSchema(new JsonObject
        {
            ["expected_revision"] = new JsonObject { ["type"] = "integer" },
            ["title"] = StringSchema("修改后的完整标题"),
            ["body"] = StringSchema("修改后的完整正文"),
            ["topics"] = ArraySchema("修改后的完整话题列表"),
            ["asset_ids"] = ArraySchema("修改后的完整图片 ID 顺序"),
            ["change_summary"] = StringSchema("本次修改摘要"),
        }, ["expected_revision", "title", "body", "topics", "asset_ids"])),
        new("set_draft_assets", "调整当前创作的已授权图片及顺序，首图为封面。", ObjectSchema(new JsonObject
        {
            ["expected_revision"] = new JsonObject { ["type"] = "integer" },
            ["asset_ids"] = ArraySchema("完整图片 ID 顺序"),
        }, ["expected_revision", "asset_ids"])),
        new("prepare_publish", "用户明确要求发布时创建发布核对卡。此工具只准备确认，不会也不能提交发布。", ObjectSchema(new JsonObject
        {
            ["expected_revision"] = new JsonObject { ["type"] = "integer" },
        }, ["expected_revision"])),
    ];

    public Task<string> ExecuteAsync(ModelToolCall call, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var result = call.Name switch
            {
                "create_draft" => Create(call.Arguments),
                "get_current_draft" => Current(),
                "update_draft" => Update(call.Arguments),
                "set_draft_assets" => SetAssets(call.Arguments),
                "prepare_publish" => Prepare(call.Arguments),
                _ => Error("unknown_tool", "工具不存在"),
            };
            return Task.FromResult(result);
        }
        catch (RevisionConflictException error)
        {
            return Task.FromResult(Error("revision_conflict", $"草稿已更新到 revision {error.ActualRevision}，请调用 get_current_draft 后重试"));
        }
        catch (Exception error) when (error is InvalidOperationException or JsonException or FormatException)
        {
            return Task.FromResult(Error("tool_rejected", error.Message));
        }
    }

    private string Create(JsonObject input)
    {
        var platform = input["platform"]?.GetValue<string>() is { Length: > 0 } value ? value : PlatformIds.Xiaohongshu;
        var content = new DraftContent(
            RequiredString(input, "title"), RequiredString(input, "body"),
            Strings(input, "topics"), Assets(input, allowedAssetIds));
        var draft = creations.Create(sessionId, content, platform);
        return JsonSerializer.Serialize(new { ok = true, draft_id = draft.Id, platform_id = draft.PlatformId, revision = draft.Revision, content = draft.Content });
    }

    private string Current()
    {
        var draft = store.GetDraftBySession(sessionId);
        return draft is null
            ? JsonSerializer.Serialize(new { ok = true, draft = (object?)null })
            : JsonSerializer.Serialize(new { ok = true, draft_id = draft.Id, platform_id = draft.PlatformId, revision = draft.Revision, status = draft.Status, content = draft.Content });
    }

    private string Update(JsonObject input)
    {
        var current = store.GetDraftBySession(sessionId) ?? throw new InvalidOperationException("当前会话还没有创作");
        var content = new DraftContent(
            RequiredString(input, "title"), RequiredString(input, "body"),
            Strings(input, "topics"), Assets(input, allowedAssetIds.Concat(current.Content.AssetIds).ToHashSet()));
        var summary = input["change_summary"]?.GetValue<string>() ?? "AI 修改创作";
        var draft = creations.UpdateByAi(current.Id, Revision(input), content, summary);
        return JsonSerializer.Serialize(new { ok = true, draft_id = draft.Id, platform_id = draft.PlatformId, revision = draft.Revision, content = draft.Content });
    }

    private string SetAssets(JsonObject input)
    {
        var current = store.GetDraftBySession(sessionId) ?? throw new InvalidOperationException("当前会话还没有创作");
        var content = current.Content with { AssetIds = Assets(input, allowedAssetIds.Concat(current.Content.AssetIds).ToHashSet()) };
        var draft = creations.UpdateByAi(current.Id, Revision(input), content, "AI 调整图片顺序");
        return JsonSerializer.Serialize(new { ok = true, draft_id = draft.Id, revision = draft.Revision, asset_ids = draft.Content.AssetIds });
    }

    private string Prepare(JsonObject input)
    {
        var draft = store.GetDraftBySession(sessionId) ?? throw new InvalidOperationException("当前会话还没有创作");
        var confirmation = store.PreparePublish(draft.Id, Revision(input));
        return JsonSerializer.Serialize(new
        {
            ok = true,
            confirmation_id = confirmation.Id,
            revision = confirmation.DraftRevision,
            title = confirmation.Snapshot.Title,
            image_count = confirmation.Snapshot.AssetIds.Count,
            requires_user_confirmation = true,
        });
    }

    private static long Revision(JsonObject input) => long.TryParse(input["expected_revision"]?.ToJsonString(), out var revision) ? revision : throw new InvalidOperationException("缺少 expected_revision");

    private static IReadOnlyList<Guid> Assets(JsonObject input, IReadOnlySet<Guid> allowed)
    {
        var array = input["asset_ids"] as JsonArray ?? [];
        var ids = array.Select(node => Guid.TryParse(node?.ToString(), out var id) ? id : throw new InvalidOperationException("图片 ID 无效")).Distinct().ToArray();
        if (ids.Any(id => !allowed.Contains(id))) throw new InvalidOperationException("工具引用了未经用户授权的素材");
        return ids;
    }

    private static IReadOnlyList<string> Strings(JsonObject input, string key) =>
        (input[key]?.AsArray() ?? []).Select(node => node?.GetValue<string>() ?? "").Where(value => value.Length > 0).ToArray();

    private static string RequiredString(JsonObject input, string key) => input[key]?.GetValue<string>() ?? throw new InvalidOperationException($"缺少 {key}");
    private static string Error(string code, string message) => JsonSerializer.Serialize(new { ok = false, error = code, message });
    private static JsonObject StringSchema(string description) => new() { ["type"] = "string", ["description"] = description };
    private static JsonObject ArraySchema(string description) => new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = description };
    private static JsonObject ObjectSchema(JsonObject properties, IReadOnlyList<string> required) => new()
    {
        ["type"] = "object",
        ["properties"] = properties,
        ["required"] = new JsonArray(required.Select(item => (JsonNode)item).ToArray()),
        ["additionalProperties"] = false,
    };
}
