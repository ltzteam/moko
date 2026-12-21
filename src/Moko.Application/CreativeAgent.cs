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
        if (string.IsNullOrWhiteSpace(request.Text) && request.References.Count == 0) throw new InvalidOperationException("请输入消息");
        var isNew = request.SessionId is null;
        var session = request.SessionId is { } id
            ? store.GetSession(id) ?? throw new InvalidOperationException("对话不存在")
            : store.CreateSession(DraftText.SessionTitle(request.Text));
        if (isNew) await onEvent(new AgentEvent(AgentEventType.SessionCreated, session.Id)).ConfigureAwait(false);

        var userText = BuildUserText(request);
        store.AppendMessage(session.Id, ChatRole.User, request.Text, JsonSerializer.Serialize(new { references = request.References.Select(item => item.FileName).ToArray(), model_text = userText }), MessageStatus.Complete);
        var assistant = store.AppendMessage(session.Id, ChatRole.Assistant, "", "{}", MessageStatus.Streaming);
        var messages = store.ListMessages(session.Id)
            .Where(message => message.Id != assistant.Id && message.Role != ChatRole.Tool && message.Status == MessageStatus.Complete)
            .Select(message => new ModelMessage(message.Role == ChatRole.User ? "user" : "assistant", ModelText(message)))
            .ToList();
        var tools = new CreativeTools(store, creations, session.Id, request.AllowedAssetIds.Concat(store.GetDraftBySession(session.Id)?.Content.AssetIds ?? []).ToHashSet());
        var response = new StringBuilder();

        try
        {
            for (var round = 0; round < MaxToolRounds; round++)
            {
                var roundText = new StringBuilder();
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
                foreach (var call in calls)
                {
                    var result = await tools.ExecuteAsync(call, cancellationToken).ConfigureAwait(false);
                    messages.Add(new ModelMessage("user", "", ToolCallId: call.Id, ToolName: call.Name));
                    messages[^1] = messages[^1] with { Text = result };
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
            assistant = store.UpdateMessage(assistant.Id, response.ToString(), "{}", MessageStatus.Stopped);
            await onEvent(new AgentEvent(AgentEventType.Completed, session.Id, assistant.Content)).ConfigureAwait(false);
            return new AgentTurnResult(session.Id, assistant);
        }
        catch
        {
            store.UpdateMessage(assistant.Id, response.ToString(), "{}", MessageStatus.Failed);
            throw;
        }
    }

    private string BuildSystemPrompt(Guid sessionId)
    {
        var draft = store.GetDraftBySession(sessionId);
        var draftContext = draft is null
            ? "当前会话没有创作。普通讨论不要调用创建工具。"
            : $"当前创作 revision={draft.Revision}，状态={draft.Status}，标题={draft.Content.Title}。修改前需要时调用 get_current_draft。";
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

    private static string BuildUserText(AgentRequest request)
    {
        if (request.References.Count == 0) return request.Text;
        var text = new StringBuilder(request.Text);
        foreach (var reference in request.References)
        {
            text.Append("\n\n<reference_document name=\"");
            text.Append(reference.FileName.Replace("\"", "", StringComparison.Ordinal));
            text.Append("\">\n");
            text.Append(reference.Text);
            text.Append("\n</reference_document>");
        }
        return text.ToString();
    }
}
