using System.Text.Json;
using System.Text.Json.Nodes;

namespace Moko.Publishing;

public sealed record SerialRunnerProgress(
    string Step,
    AdapterState State,
    bool CommitAttempted,
    IReadOnlyList<AuditEvent> NewEvents,
    string? Message);

/// <summary>全局串行执行 OS 输入任务；适配器本身不执行任何 I/O。</summary>
public sealed class SerialRunner
{
    private readonly SemaphoreSlim _gate;
    private readonly RunLimits _limits;

    public SerialRunner(RunLimits? limits = null, SemaphoreSlim? gate = null)
    {
        _limits = limits ?? RunLimits.Default;
        _gate = gate ?? new SemaphoreSlim(1, 1);
    }

    public async Task<PublishTaskResult> RunAsync(
        IPlatformAdapter adapter,
        IEffectExecutor executor,
        PublishDraft draft,
        CancellationToken cancellationToken = default,
        IProgress<SerialRunnerProgress>? progress = null)
    {
        var taskId = Guid.NewGuid();
        var initialState = adapter.InitialState(draft);
        var issues = adapter.Validate(draft);
        var events = new List<AuditEvent>();
        if (issues.Count > 0)
        {
            return Result(taskId, draft.PlatformId, PublishTaskStatus.Failed, initialState, "平台草稿校验未通过", issues, events);
        }

        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            AddEvent(events, "cancelled", new JsonObject { ["stage"] = "queued" });
            return Result(taskId, draft.PlatformId, PublishTaskStatus.Cancelled, initialState, "任务在等待执行时已取消", [], events);
        }

        var state = initialState;
        var commitAttempted = false;
        var reportedEventCount = 0;
        void Emit(string stepName, AdapterState currentState, string? message = null)
        {
            if (progress is null) return;
            var newEvents = events.Skip(reportedEventCount).ToArray();
            reportedEventCount = events.Count;
            progress.Report(new SerialRunnerProgress(stepName, currentState, commitAttempted, newEvents, message));
        }
        var mutatingActionExecuted = false;
        var tabReboundAttempted = false;
        var steps = 0;
        try
        {
            Emit("running", state, "任务已开始执行，准备打开平台页面…");
            try
            {
                await executor.BeforeTaskAsync(adapter.EntryUrl(state), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                return Failure(taskId, draft.PlatformId, state, commitAttempted, events, $"无法打开发布页面：{error.Message}", error is ExecutorException { RequiresHuman: true });
            }

            while (true)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return Interrupted(taskId, draft.PlatformId, state, commitAttempted, events, "任务已取消");
                }

                Observation observation;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(_limits.ObservationTimeout);
                    observation = await executor.ObserveAsync(adapter.ObservationQuery(state), timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    AddEvent(events, "cancelled", new JsonObject { ["stage"] = state.Step });
                    return Interrupted(taskId, draft.PlatformId, state, commitAttempted, events, "任务已取消");
                }
                catch (Exception error)
                {
                    // 尚未执行任何输入/点击动作前，绑定的 Chrome 标签已被用户关闭时，自动回退到当前活动标签重观察一次。
                    if (!mutatingActionExecuted && !tabReboundAttempted &&
                        state.Data["tab_id"] is not null &&
                        error.Message.Contains("No tab with id", StringComparison.OrdinalIgnoreCase))
                    {
                        tabReboundAttempted = true;
                        state.Data.Remove("tab_id");
                        AddEvent(events, "tab_rebound", new JsonObject { ["reason"] = error.Message });
                        continue;
                    }
                    var message = error is OperationCanceledException && !cancellationToken.IsCancellationRequested
                        ? "页面观察超时"
                        : $"页面观察失败：{error.Message}";
                    return Failure(taskId, draft.PlatformId, state, commitAttempted, events, message, error is ExecutorException { RequiresHuman: true });
                }

                AddEvent(events, "observation", JsonSerializer.SerializeToNode(observation, MokoJson.Options));
                Emit("observation", state, $"正在检查页面（步骤 {state.Step}）…");
                AdapterDecision decision;
                try
                {
                    decision = adapter.Next(state, observation);
                }
                catch (Exception error)
                {
                    return Failure(taskId, draft.PlatformId, state, commitAttempted, events, $"适配器无法处理当前页面：{error.Message}", false);
                }

                switch (decision.Type)
                {
                    case DecisionType.Succeeded:
                        return Result(taskId, draft.PlatformId, PublishTaskStatus.Succeeded, decision.State, decision.Message, [], events);
                    case DecisionType.NeedsHuman:
                        return Result(taskId, draft.PlatformId, PublishTaskStatus.NeedsHuman, decision.State, decision.Message, [], events);
                    case DecisionType.Failed:
                        return Result(taskId, draft.PlatformId, PublishTaskStatus.Failed, decision.State, decision.Message, [], events);
                }

                if (decision.Action is null)
                {
                    return Failure(taskId, draft.PlatformId, state, commitAttempted, events, "适配器返回了空动作", false);
                }
                if (steps >= _limits.MaxSteps)
                {
                    return Failure(taskId, draft.PlatformId, state, commitAttempted, events, $"任务超过 {_limits.MaxSteps} 步限制", false);
                }

                steps++;
                var action = decision.Action;
                if (action.Kind != ActionType.Wait) mutatingActionExecuted = true;
                commitAttempted |= action.Committing;
                AddEvent(events, "action_started", JsonSerializer.SerializeToNode(action, MokoJson.Options));
                Emit(action.Committing ? "committing" : "action", state, action.Committing ? "正在点击最终发布提交…" : $"正在执行步骤 {state.Step}…");
                var timedOut = false;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(action.TimeoutMs is { } timeoutMs ? TimeSpan.FromMilliseconds(timeoutMs) : _limits.DefaultActionTimeout);
                    try
                    {
                        await executor.ExecuteAsync(action, observation, timeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        timedOut = true;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    AddEvent(events, "cancelled", new JsonObject { ["committing"] = action.Committing });
                    await CleanupSafely(executor).ConfigureAwait(false);
                    return Interrupted(taskId, draft.PlatformId, decision.State, commitAttempted, events, "任务已取消");
                }
                catch (Exception error)
                {
                    AddEvent(events, "action_failed", new JsonObject { ["message"] = error.Message });
                    await CleanupSafely(executor).ConfigureAwait(false);
                    return Failure(taskId, draft.PlatformId, decision.State, commitAttempted, events, $"动作执行失败：{error.Message}", error is ExecutorException { RequiresHuman: true });
                }

                if (timedOut)
                {
                    AddEvent(events, "action_failed", new JsonObject { ["message"] = "动作超时" });
                    await CleanupSafely(executor).ConfigureAwait(false);
                    return Failure(taskId, draft.PlatformId, decision.State, commitAttempted, events, "动作执行超时", false);
                }

                try
                {
                    await executor.AfterActionAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    return Failure(taskId, draft.PlatformId, decision.State, commitAttempted, events, $"动作清理失败：{error.Message}", error is ExecutorException { RequiresHuman: true });
                }

                AddEvent(events, "action_succeeded", JsonSerializer.SerializeToNode(action, MokoJson.Options));
                state = decision.State;
                Emit("step_done", state, $"已完成步骤，进入 {state.Step}…");
                if (cancellationToken.IsCancellationRequested)
                {
                    AddEvent(events, "cancelled", new JsonObject { ["committing"] = action.Committing });
                    return Interrupted(taskId, draft.PlatformId, state, commitAttempted, events, "任务已取消");
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task CleanupSafely(IEffectExecutor executor)
    {
        try { await executor.AfterActionAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
    }

    private PublishTaskResult Interrupted(Guid taskId, string platformId, AdapterState state, bool committed, List<AuditEvent> events, string message) =>
        Result(taskId, platformId, committed ? PublishTaskStatus.NeedsHuman : PublishTaskStatus.Cancelled, state,
            committed ? $"{message}；最终提交可能已发生，请人工核对" : message, [], events);

    private PublishTaskResult Failure(Guid taskId, string platformId, AdapterState state, bool committed, List<AuditEvent> events, string message, bool requiresHuman) =>
        Result(taskId, platformId, committed || requiresHuman ? PublishTaskStatus.NeedsHuman : PublishTaskStatus.Failed, state,
            committed ? $"{message}；最终提交可能已发生，请人工核对" : message, [], events);

    private static PublishTaskResult Result(Guid taskId, string platformId, PublishTaskStatus status, AdapterState state, string? message, IReadOnlyList<ValidationIssue> issues, IReadOnlyList<AuditEvent> events) =>
        new(taskId, platformId, status, state, message, issues, events, ReadDataString(state, "published_url"), ReadDataString(state, "published_id"));

    private static string? ReadDataString(AdapterState state, string key)
    {
        if (!state.Data.TryGetPropertyValue(key, out var node) || node is not JsonValue value) return null;
        try { return value.GetValue<string>(); } catch { return null; }
    }

    private static void AddEvent(List<AuditEvent> events, string kind, JsonNode? detail) =>
        events.Add(new AuditEvent(events.Count, DateTimeOffset.UtcNow, kind, detail ?? new JsonObject()));
}
