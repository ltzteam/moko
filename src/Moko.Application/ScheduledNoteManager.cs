using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Publishing;

using Moko.Domain;

namespace Moko.Application;

public sealed record CancelScheduleSnapshot(string NoteId, string Title, string AccountId, string ScheduleTime);

public sealed record CancelScheduleTicket(string Token, DateTimeOffset ExpiresAt, CancelScheduleSnapshot Snapshot);

public sealed record CancelScheduleResult(bool Ok, string Code, string Message);

/// <summary>取消平台定时任务的非模型执行门：单次确认 token 绑定笔记/账号/时间快照，二次弹窗核对目标后才点击确认。</summary>
public sealed class ScheduledNoteManager
{
    private const string ManageUrl = "https://creator.xiaohongshu.com/creator/notemanage";
    private readonly IReadOnlyList<SelectorQuery> _selectors;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _tokens = new(StringComparer.Ordinal);
    private readonly IMokoStore? _store;

    private sealed class Entry(CancelScheduleTicket Ticket)
    {
        public CancelScheduleTicket Ticket { get; } = Ticket;
        public bool Consumed { get; set; }
    }

    private const string TicketKind = "cancel_schedule";

    public ScheduledNoteManager(IReadOnlyList<SelectorQuery> selectors, Func<DateTimeOffset>? clock = null, IMokoStore? store = null)
    {
        _selectors = selectors;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _store = store;
    }

    public ScheduledNoteManager(IReadOnlyList<SelectorQuery> selectors, IMokoStore store) : this(selectors, null, store) { }

    public CancelScheduleTicket CreateCancelTicket(CancelScheduleSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.NoteId) || string.IsNullOrWhiteSpace(snapshot.Title) || string.IsNullOrWhiteSpace(snapshot.AccountId))
            throw new ArgumentException("取消定时快照必须包含笔记 ID、标题与目标账号", nameof(snapshot));
        var ticket = new CancelScheduleTicket(Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"), _clock().AddMinutes(5), snapshot);
        if (_store is not null)
            _store.SaveActionTicket(ticket.Token, TicketKind, JsonSerializer.Serialize(ticket.Snapshot), ticket.ExpiresAt);
        else
            lock (_sync) _tokens[ticket.Token] = new Entry(ticket);
        return ticket;
    }

    public async Task<CancelScheduleResult> CancelScheduledNoteAsync(string token, IEffectExecutor executor, CancellationToken cancellationToken)
    {
        CancelScheduleSnapshot? snapshot;
        if (_store is not null)
        {
            var payload = _store.TryConsumeActionTicket(token ?? "", TicketKind, _clock());
            if (payload is null) return new CancelScheduleResult(false, "token_invalid", "取消定时确认凭证不存在、已使用或已过期");
            snapshot = JsonSerializer.Deserialize<CancelScheduleSnapshot>(payload);
        }
        else
        {
            Entry? entry;
            lock (_sync)
            {
                if (!_tokens.TryGetValue(token ?? "", out entry) || entry.Consumed)
                    return new CancelScheduleResult(false, "token_invalid", "取消定时确认凭证不存在或已使用");
                if (_clock() > entry.Ticket.ExpiresAt)
                {
                    entry.Consumed = true;
                    return new CancelScheduleResult(false, "token_expired", "取消定时确认凭证已过期，请重新确认目标笔记");
                }
                entry.Consumed = true;
            }
            snapshot = entry.Ticket.Snapshot;
        }
        if (snapshot is null) return new CancelScheduleResult(false, "token_invalid", "取消定时确认快照损坏");
        var query = new ObservationQuery
        {
            Selectors = _selectors.Where(s => s.Key is "xhs.note_row" or "xhs.cancel_schedule_button" or "xhs.confirm_dialog" or "xhs.confirm_dialog_button" or "xhs.guard").ToArray(),
            StorageKeys = ["USER_INFO_FOR_BIZ"],
        };

        try
        {
            await executor.ExecuteAsync(new BrowserAction { Kind = ActionType.Navigate, Url = ManageUrl }, new Observation(), cancellationToken).ConfigureAwait(false);
            ulong? pinnedTabId = null;
            var phase = 0; // 0 找行并点取消入口，1 等二次弹窗并核对，2 回读状态变更
            var phaseWaits = 0;

            for (var step = 0; step < 40; step++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var effectiveQuery = query with { TabId = pinnedTabId };
                var obs = await executor.ObserveAsync(effectiveQuery, cancellationToken).ConfigureAwait(false);
                if (obs.TabId is { } tid) pinnedTabId = tid;

                if (obs.Url.Contains("login", StringComparison.OrdinalIgnoreCase) || HasVisible(obs, "xhs.guard"))
                    return new CancelScheduleResult(false, "needs_human", "页面需要登录或验证，已停止取消定时");

                if (!AccountMatches(obs, snapshot.AccountId))
                    return new CancelScheduleResult(false, "target_mismatch", "当前页面登录账号与确认快照账号不一致，已停止取消");

                if (phase == 0)
                {
                    var rows = MatchRows(obs, snapshot.NoteId);
                    if (rows.Count != 1)
                        return new CancelScheduleResult(false, "target_mismatch", "未找到唯一目标笔记行（可能已不存在），未执行取消");
                    var row = rows[0];
                    if (snapshot.ScheduleTime.Length > 0 && Compact(row.Text) != null && !Compact(row.Text).Contains(Compact(snapshot.ScheduleTime), StringComparison.Ordinal))
                        return new CancelScheduleResult(false, "target_mismatch", "目标行定时时间与确认快照不符，未执行取消");
                    var cancelButtons = obs.Elements.Where(e => e.Key == "xhs.cancel_schedule_button" && e.Safe && e.Enabled && e.Visible && BelongsToRow(e, row, snapshot.NoteId)).ToList();
                    if (cancelButtons.Count != 1)
                        return new CancelScheduleResult(false, "needs_human", "目标行的取消定时按钮不唯一或不可见，已停止");
                    await ClickElement(executor, obs, "xhs.cancel_schedule_button", cancelButtons[0], cancellationToken).ConfigureAwait(false);
                    phase = 1;
                    phaseWaits = 0;
                    continue;
                }

                if (phase == 1)
                {
                    var dialog = obs.Elements.FirstOrDefault(e => e.Key == "xhs.confirm_dialog" && e.Safe && e.Visible);
                    if (dialog is null)
                    {
                        if (phaseWaits++ >= 8) return new CancelScheduleResult(false, "needs_human", "取消定时二次确认弹窗未出现");
                        await WaitBriefly(executor, pinnedTabId, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    var dialogText = dialog.Text ?? "";
                    if (!dialogText.Contains(snapshot.Title, StringComparison.Ordinal) && !dialogText.Contains(snapshot.NoteId, StringComparison.Ordinal))
                        return new CancelScheduleResult(false, "target_mismatch", "二次确认弹窗内容与目标笔记不符，未点击确认");
                    var confirmButtons = obs.Elements.Where(e => e.Key == "xhs.confirm_dialog_button" && e.Safe && e.Enabled && e.Visible).ToList();
                    if (confirmButtons.Count != 1)
                        return new CancelScheduleResult(false, "needs_human", "二次确认弹窗的确认按钮不唯一，未点击");
                    await ClickElement(executor, obs, "xhs.confirm_dialog_button", confirmButtons[0], cancellationToken).ConfigureAwait(false);
                    phase = 2;
                    phaseWaits = 0;
                    continue;
                }

                // phase == 2：回读确认该行已不再是定时中状态（或已从列表移除）
                var afterRows = MatchRows(obs, snapshot.NoteId);
                var stillScheduled = afterRows.Any(r => (r.Text ?? "").Contains("定时中", StringComparison.Ordinal) || (r.Text ?? "").Contains("定时发布", StringComparison.Ordinal));
                if (afterRows.Count > 0 && !stillScheduled) return new CancelScheduleResult(true, "succeeded", "已取消目标笔记的平台定时发布");

                if (phaseWaits++ >= 10) return new CancelScheduleResult(false, "needs_human", "点击确认后定时状态未变更，请人工核对");
                await WaitBriefly(executor, pinnedTabId, cancellationToken).ConfigureAwait(false);
            }
            return new CancelScheduleResult(false, "needs_human", "取消定时步骤预算耗尽，请人工核对页面状态");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new CancelScheduleResult(false, "needs_human", "取消定时已被取消，请人工核对当前页面状态");
        }
        catch (Exception error)
        {
            return new CancelScheduleResult(false, "needs_human", "执行取消定时时发生异常：" + Truncate(error.Message, 120));
        }
    }

    private static bool AccountMatches(Observation obs, string expectedAccountId)
    {
        if (!obs.Storage.TryGetValue("USER_INFO_FOR_BIZ", out var raw) || string.IsNullOrWhiteSpace(raw)) return false;
        try
        {
            var userId = JsonNode.Parse(raw)?["userId"]?.GetValue<string>();
            return userId == expectedAccountId;
        }
        catch { return false; }
    }

    private static bool HasVisible(Observation obs, string key) => obs.Elements.Any(e => e.Key == key && e.Safe && e.Visible);

    private static List<ElementSnapshot> MatchRows(Observation obs, string noteId) =>
        obs.Elements.Where(e => e.Key == "xhs.note_row" && e.Safe &&
            (e.Attributes.GetValueOrDefault("data-note-id") == noteId || NoteManagementParser.ExtractNoteId(e.Attributes.GetValueOrDefault("href")) == noteId)).ToList();

    private static bool BelongsToRow(ElementSnapshot button, ElementSnapshot row, string noteId)
    {
        if (button.Attributes.GetValueOrDefault("data-note-id") is { Length: > 0 } attrId) return attrId == noteId;
        return button.Bounds.Y >= row.Bounds.Y - 2 && button.Bounds.Y + button.Bounds.Height <= row.Bounds.Y + row.Bounds.Height + 2;
    }

    private static Task ClickElement(IEffectExecutor executor, Observation obs, string key, ElementSnapshot element, CancellationToken ct)
    {
        var idx = -1;
        for (var i = 0; i < obs.Elements.Count; i++)
            if (ReferenceEquals(obs.Elements[i], element)) { idx = i; break; }
        var target = idx >= 0 ? $"{key}#{idx}" : key;
        return executor.ExecuteAsync(new BrowserAction { Kind = ActionType.Click, Target = target, Committing = false }, obs, ct);
    }

    private static Task WaitBriefly(IEffectExecutor executor, ulong? tabId, CancellationToken ct) =>
        executor.ExecuteAsync(new BrowserAction { Kind = ActionType.Wait, DurationMs = 300 }, new Observation { TabId = tabId }, ct);

    private static string Compact(string? text) => string.Concat((text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
