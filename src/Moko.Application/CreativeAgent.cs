using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Domain;

namespace Moko.Application;

public sealed class CreativeAgent(IMokoStore store, CreationService creations, IChatModel model, string creativeSkill)
{
    private const int MaxToolRounds = 8;

    public async Task<AgentTurnResult> SendAsync(AgentRequest request, Func<AgentEvent, Task> onEvent, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Text) && request.References.Count == 0 && request.AllowedAssetIds.Count == 0) throw new InvalidOperationException("请输入消息或添加附件");
        var isNew = request.SessionId is null;
        var session = request.SessionId is { } id
            ? store.GetSession(id) ?? throw new InvalidOperationException("对话不存在")
            : store.CreateSession(DraftText.SessionTitle(string.IsNullOrWhiteSpace(request.Text) ? "图片创作" : request.Text));
        if (isNew) await onEvent(new AgentEvent(AgentEventType.SessionCreated, session.Id)).ConfigureAwait(false);

        var userText = BuildUserText(request, store.GetAssets(request.AllowedAssetIds));
        store.AppendMessage(session.Id, ChatRole.User, request.Text, JsonSerializer.Serialize(new
        {
            references = request.References.Select(item => item.FileName).ToArray(),
            model_text = userText,
            asset_ids = request.AllowedAssetIds,
        }), MessageStatus.Complete);
        var assistant = store.AppendMessage(session.Id, ChatRole.Assistant, "", "{}", MessageStatus.Streaming);
        var history = BuildModelMessages(session.Id, assistant.Id);
        var toolAssets = request.AllowedAssetIds.Concat(store.GetDraftBySession(session.Id)?.Content.AssetIds ?? []).ToHashSet();
        return await RunLoopAsync(session, assistant, history, toolAssets, onEvent, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AgentTurnResult> RetryAsync(Guid sessionId, Func<AgentEvent, Task> onEvent, CancellationToken cancellationToken)
    {
        var session = store.GetSession(sessionId) ?? throw new InvalidOperationException("对话不存在");
        var all = store.ListMessages(sessionId);
        var failed = all.LastOrDefault(m => m.Role == ChatRole.Assistant && m.Status is MessageStatus.Failed or MessageStatus.Stopped)
            ?? throw new InvalidOperationException("没有可重试的失败回复");
        if (!ReferenceEquals(all[^1], failed) && all[^1].Id != failed.Id)
            throw new InvalidOperationException("只能重试最近一条未成功的回复");

        var failedIndex = all.ToList().FindIndex(m => m.Id == failed.Id);
        var priorUser = all.Take(failedIndex).LastOrDefault(m => m.Role == ChatRole.User)
            ?? throw new InvalidOperationException("找不到这条回复对应的用户消息");

        var toolAssets = ReadAssetIds(priorUser.ContentJson);
        foreach (var id in store.GetDraftBySession(sessionId)?.Content.AssetIds ?? []) toolAssets.Add(id);

        var assistant = store.UpdateMessage(failed.Id, "", "{}", MessageStatus.Streaming);
        await onEvent(new AgentEvent(AgentEventType.AssistantUpdated, session.Id, "")).ConfigureAwait(false);
        var history = BuildModelMessages(sessionId, assistant.Id);
        return await RunLoopAsync(session, assistant, history, toolAssets, onEvent, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AgentTurnResult> RunLoopAsync(
        CreativeSession session,
        ChatMessage assistant,
        List<ModelMessage> messages,
        HashSet<Guid> toolAssetIds,
        Func<AgentEvent, Task> onEvent,
        CancellationToken cancellationToken)
    {
        var tools = new CreativeTools(store, creations, session.Id, toolAssetIds);
        var response = new StringBuilder();
        var pendingRound = new StringBuilder();

        try
        {
            for (var round = 0; round < MaxToolRounds; round++)
            {
                var roundText = pendingRound;
                roundText.Clear();
                var calls = new List<ModelToolCall>();
                var modelRequest = new ChatModelRequest("claude-opus-5-5", BuildSystemPrompt(session.Id), messages, CreativeTools.Definitions);
                await foreach (var item in model.StreamAsync(modelRequest, cancellationToken).ConfigureAwait(false))
                {
                    switch (item)
                    {
                        case TextDelta text:
                            roundText.Append(text.Text);
                            await onEvent(new AgentEvent(AgentEventType.AssistantUpdated, session.Id, response.ToString() + roundText)).ConfigureAwait(false);
                            break;
                        case ToolCallDelta call:
                            calls.Add(call.Call);
                            break;
                    }
                }
                if (roundText.Length > 0)
                {
                    if (response.Length > 0) response.AppendLine().AppendLine();
                    response.Append(roundText);
                }

                if (calls.Count == 0)
                {
                    assistant = store.UpdateMessage(assistant.Id, response.ToString(), "{}", MessageStatus.Complete);
                    await onEvent(new AgentEvent(AgentEventType.Completed, session.Id, assistant.Content)).ConfigureAwait(false);
                    return new AgentTurnResult(session.Id, assistant);
                }

                messages.Add(new ModelMessage("assistant", roundText.ToString(), calls));
                roundText.Clear();
                foreach (var call in calls)
                {
                    var result = await tools.ExecuteAsync(call, cancellationToken).ConfigureAwait(false);
                    messages.Add(new ModelMessage("user", result, ToolCallId: call.Id, ToolName: call.Name));
                    if (call.Name is "create_draft" or "update_draft" or "set_draft_assets")
                    {
                        var draft = store.GetDraftBySession(session.Id);
                        if (draft is not null) await onEvent(new AgentEvent(AgentEventType.DraftChanged, session.Id, Draft: draft)).ConfigureAwait(false);
                    }
                    else if (call.Name == "prepare_publish")
                    {
                        using var document = JsonDocument.Parse(result);
                        if (document.RootElement.TryGetProperty("confirmation_id", out var confirmationId) && store.GetPublishConfirmation(confirmationId.GetGuid()) is { } confirmation)
                        {
                            await onEvent(new AgentEvent(AgentEventType.PublishPrepared, session.Id, Confirmation: confirmation)).ConfigureAwait(false);
                        }
                    }
                }
            }
            throw new InvalidOperationException("本轮工具调用次数过多，请缩小修改范围后重试");
        }
        catch (OperationCanceledException)
        {
            assistant = store.UpdateMessage(assistant.Id, JoinPartial(response, pendingRound), "{}", MessageStatus.Stopped);
            await onEvent(new AgentEvent(AgentEventType.Completed, session.Id, assistant.Content)).ConfigureAwait(false);
            return new AgentTurnResult(session.Id, assistant);
        }
        catch (Exception error)
        {
            var partial = JoinPartial(response, pendingRound);
            var failureText = string.IsNullOrWhiteSpace(partial)
                ? $"生成失败：{error.Message}"
                : $"{partial}\n\n生成失败：{error.Message}";
            assistant = store.UpdateMessage(assistant.Id, failureText, "{}", MessageStatus.Failed);
            await onEvent(new AgentEvent(AgentEventType.Completed, session.Id, assistant.Content)).ConfigureAwait(false);
            throw;
        }
    }

    private static string JoinPartial(StringBuilder completed, StringBuilder pending) =>
        pending.Length == 0 ? completed.ToString() : completed.Length == 0 ? pending.ToString() : completed + "\n\n" + pending;

    private List<ModelMessage> BuildModelMessages(Guid sessionId, Guid excludeMessageId) => store.ListMessages(sessionId)
        .Where(message => message.Id != excludeMessageId && message.Role != ChatRole.Tool && message.Status == MessageStatus.Complete)
        .Select(message => new ModelMessage(message.Role == ChatRole.User ? "user" : "assistant", ModelText(message)))
        .ToList();

    private static HashSet<Guid> ReadAssetIds(string contentJson)
    {
        try
        {
            using var document = JsonDocument.Parse(contentJson);
            if (document.RootElement.TryGetProperty("asset_ids", out var array) && array.ValueKind == JsonValueKind.Array)
                return array.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => Guid.Parse(item.GetString()!)).ToHashSet();
        }
        catch (Exception) { }
        return [];
    }

    private string BuildSystemPrompt(Guid sessionId)
    {
        var draft = store.GetDraftBySession(sessionId);
        var draftContext = draft is null
            ? "当前会话没有创作。普通讨论不要调用创建工具。用户要求写 Twitter 推文时用 create_draft 的 platform=twitter。"
            : $"当前创作平台={draft.PlatformId}（{PlatformIds.ShortName(draft.PlatformId)}），revision={draft.Revision}，状态={draft.Status}，标题={draft.Content.Title}。修改前需要时调用 get_current_draft。";
        return creativeSkill + "\n\n" + draftContext;
    }

    private static string ModelText(ChatMessage message)
    {
        if (message.Role != ChatRole.User) return message.Content;
        try
        {
            using var document = JsonDocument.Parse(message.ContentJson);
            return document.RootElement.TryGetProperty("model_text", out var text) ? text.GetString() ?? message.Content : message.Content;
        }
        catch (JsonException) { return message.Content; }
    }

    private static string BuildUserText(AgentRequest request, IReadOnlyList<LocalAsset> attachedImages)
    {
        if (request.References.Count == 0 && attachedImages.Count == 0) return request.Text;
        var text = new StringBuilder(request.Text);
        foreach (var reference in request.References)
        {
            text.Append("\n\n<reference_document name=\"");
            text.Append(reference.FileName.Replace("\"", "", StringComparison.Ordinal));
            text.Append("\">\n");
            text.Append(reference.Text);
            text.Append("\n</reference_document>");
        }
        if (attachedImages.Count > 0)
        {
            text.Append("\n\n<attached_images>\n以下图片已由用户作为本条消息附件提供，可在创作工具的 asset_ids 中引用这些 ID：\n");
            foreach (var asset in attachedImages) text.Append("- ").Append(asset.Id).Append("：").Append(asset.OriginalName).Append('\n');
            text.Append("</attached_images>");
        }
        return text.ToString();
    }
}
