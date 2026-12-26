using System.Text.Json.Nodes;

namespace Moko.Publishing;

/// <summary>
/// 按 mode 与 primitive 编排执行通道：standard 交互委托现有 BrowserExecutor（macOS 可信输入），
/// 只读观察与原语消息经 IBrowserPrimitiveTransport 下发到扩展。正式状态机永不经过 CDP 通道。
/// </summary>
public sealed class BrowserPrimitiveCoordinator(
    IBrowserPrimitiveTransport transport,
    BrowserExecutor? executor = null,
    DiagnosticSessionState? cdpSession = null) : IBrowserPrimitiveTransport, IDiagnosticSessionTransport
{
    public bool IsConnected => transport.IsConnected;
    public ExtensionInfo? CachedExtensionInfo => transport.CachedExtensionInfo;

    public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) =>
        transport.ObserveAsync(query, cancellationToken);

    public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) =>
        transport.VerifyTargetAsync(query, target, x, y, cancellationToken);

    public Task<ExtensionInfo?> GetExtensionInfoAsync(CancellationToken cancellationToken) =>
        transport.GetExtensionInfoAsync(cancellationToken);

    public async Task<BrowserPrimitiveResult> InvokePrimitiveAsync(BrowserPrimitiveCommand command, CancellationToken cancellationToken = default)
    {
        if (command.Mode == BrowserPrimitiveModes.DiagnosticCdp && RequiresCdpSession(command) && cdpSession is { IsCdpEnabled: false })
        {
            return BrowserPrimitiveResult.Failure(command.Primitive, "diagnostic_cdp_disabled", "会话级 CDP 诊断模式未开启", command.TabId);
        }

        if (command.Mode == BrowserPrimitiveModes.Standard && IsInteractive(command.Primitive))
        {
            return await RunStandardInteractiveAsync(command, cancellationToken).ConfigureAwait(false);
        }

        var effective = WithOwnerToken(command);
        return await transport.InvokePrimitiveAsync(effective, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> CloseDiagnosticSessionAsync(CancellationToken cancellationToken)
    {
        return transport is IDiagnosticSessionTransport session
            ? await session.CloseDiagnosticSessionAsync(cancellationToken).ConfigureAwait(false)
            : false;
    }

    private BrowserPrimitiveCommand WithOwnerToken(BrowserPrimitiveCommand command)
    {
        if (cdpSession is null) return command;
        var clone = command.Params?.DeepClone() as JsonObject ?? new JsonObject();
        if (clone["owner_token"] is null) clone["owner_token"] = cdpSession.OwnerToken;
        return command with { Params = clone };
    }

    private static bool IsInteractive(string primitive) => primitive is
        BrowserPrimitiveNames.Click or BrowserPrimitiveNames.Fill or BrowserPrimitiveNames.Upload or
        BrowserPrimitiveNames.KeyPress or BrowserPrimitiveNames.Scroll or BrowserPrimitiveNames.Navigate;

    private static bool RequiresCdpSession(BrowserPrimitiveCommand command)
    {
        if (command.Primitive is BrowserPrimitiveNames.Navigate or BrowserPrimitiveNames.Click or BrowserPrimitiveNames.Fill or
            BrowserPrimitiveNames.Upload or BrowserPrimitiveNames.KeyPress or BrowserPrimitiveNames.Scroll or
            BrowserPrimitiveNames.Screenshot or BrowserPrimitiveNames.Network or BrowserPrimitiveNames.Evaluate)
            return true;
        if (command.Primitive == BrowserPrimitiveNames.Snapshot)
            return command.Params["snapshot_kind"]?.GetValue<string>() == "ax";
        return false;
    }

    private async Task<BrowserPrimitiveResult> RunStandardInteractiveAsync(BrowserPrimitiveCommand command, CancellationToken cancellationToken)
    {
        if (executor is null)
            return BrowserPrimitiveResult.Failure(command.Primitive, "standard_executor_unavailable", "standard 交互执行器未配置", command.TabId);

        var target = command.Params["target"]?.GetValue<string>() ?? command.Params["selector"]?.GetValue<string>();
        if (command.Primitive == BrowserPrimitiveNames.Navigate)
        {
            var url = command.Params["url"]?.GetValue<string>() ?? "";
            if (!Uri.TryCreate(url, UriKind.Absolute, out var navUri) || (navUri.Scheme != "http" && navUri.Scheme != "https"))
                return BrowserPrimitiveResult.Failure(command.Primitive, "invalid_url", "navigate 仅允许 http/https URL", command.TabId);
            try
            {
                await executor.ExecuteAsync(new BrowserAction { Kind = ActionType.Navigate, Url = url }, new Observation(), cancellationToken).ConfigureAwait(false);
                return new BrowserPrimitiveResult { Ok = true, Primitive = command.Primitive, TabId = command.TabId, Result = new JsonObject { ["mode"] = "standard", ["url"] = url } };
            }
            catch (ExecutorException error)
            {
                return BrowserPrimitiveResult.Failure(command.Primitive, "navigate_failed", error.Message, command.TabId, true);
            }
        }

        if (command.Primitive is BrowserPrimitiveNames.Click or BrowserPrimitiveNames.Fill or BrowserPrimitiveNames.Upload &&
            string.IsNullOrWhiteSpace(target))
        {
            return BrowserPrimitiveResult.Failure(command.Primitive, "target_required", "该交互原语必须提供 target selector", command.TabId);
        }
        if (target is not null && target.StartsWith("@e", StringComparison.Ordinal))
            return BrowserPrimitiveResult.Failure(command.Primitive, "ref_requires_cdp", "@e ref 仅在 CDP snapshot 后可用，standard 请使用 CSS selector", command.TabId);

        const string probeKey = "__moko_primitive_target";
        var query = new ObservationQuery
        {
            TabId = command.TabId,
            MaxAttempts = 2,
            Selectors = target is null
                ? [new SelectorQuery { Key = "__moko_page_probe", Selector = "body" }]
                : [new SelectorQuery { Key = probeKey, Selector = target, Attributes = ["type", "contenteditable"] }],
        };

        Observation before;
        try
        {
            before = await executor.ObserveAsync(query, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is ExecutorException or TimeoutException or OperationCanceledException)
        {
            return BrowserPrimitiveResult.Failure(command.Primitive, "observation_failed", error.Message, command.TabId, true);
        }

        BrowserAction action;
        switch (command.Primitive)
        {
            case BrowserPrimitiveNames.Click:
                action = new BrowserAction { Kind = ActionType.Click, Target = probeKey };
                break;
            case BrowserPrimitiveNames.Fill:
                action = new BrowserAction { Kind = ActionType.PasteText, Target = probeKey, Text = command.Params["text"]?.GetValue<string>() ?? "" };
                break;
            case BrowserPrimitiveNames.Upload:
                var files = command.Params["files"] is JsonArray arr
                    ? arr.Select(node => node?.GetValue<string>() ?? "").Where(p => p.Length > 0).ToArray()
                    : [];
                if (files.Length is < 1 or > 50)
                    return BrowserPrimitiveResult.Failure(command.Primitive, "invalid_files", "files 必须包含 1..50 个本地文件路径", command.TabId);
                action = new BrowserAction { Kind = ActionType.UploadFiles, Target = probeKey, Paths = files };
                break;
            case BrowserPrimitiveNames.KeyPress:
                action = new BrowserAction { Kind = ActionType.KeyPress, Key = command.Params["key"]?.GetValue<string>(), Repeat = command.Params["repeat"]?.GetValue<int>() ?? 1 };
                break;
            case BrowserPrimitiveNames.Scroll:
                action = new BrowserAction { Kind = ActionType.Scroll, Target = target is null ? null : probeKey, DeltaY = command.Params["delta_y"]?.GetValue<double>() ?? command.Params["dy"]?.GetValue<double>() ?? 0 };
                break;
            default:
                return BrowserPrimitiveResult.Failure(command.Primitive, "unsupported_primitive", "未知的 standard 交互原语", command.TabId);
        }

        var beforeValue = before.Elements.FirstOrDefault(e => e.Key == probeKey)?.Value;
        try
        {
            await executor.ExecuteAsync(action, before, cancellationToken).ConfigureAwait(false);
            await executor.AfterActionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ExecutorException error)
        {
            return BrowserPrimitiveResult.Failure(command.Primitive, "standard_action_rejected", error.Message, command.TabId, error.RequiresHuman);
        }

        string? afterValue = null;
        var readbackMatched = true;
        if (command.Primitive == BrowserPrimitiveNames.Fill)
        {
            try
            {
                var after = await executor.ObserveAsync(query, cancellationToken).ConfigureAwait(false);
                afterValue = after.Elements.FirstOrDefault(e => e.Key == probeKey)?.Value;
                readbackMatched = string.Equals(NormalizeNewlines(afterValue), NormalizeNewlines(action.Text ?? ""), StringComparison.Ordinal);
                if (!readbackMatched)
                {
                    return new BrowserPrimitiveResult
                    {
                        Ok = false,
                        Primitive = command.Primitive,
                        TabId = command.TabId,
                        Result = new JsonObject { ["before_value"] = Truncate(beforeValue, 200), ["after_value"] = Truncate(afterValue, 200), ["readback_matched"] = false, ["mode"] = "standard" },
                        Error = new BrowserPrimitiveError { Code = "fill_readback_mismatch", Message = "输入后回读内容与预期不一致", Retryable = true },
                    };
                }
            }
            catch (Exception error) when (error is ExecutorException or TimeoutException or OperationCanceledException)
            {
                return BrowserPrimitiveResult.Failure(command.Primitive, "fill_readback_failed", error.Message, command.TabId, true);
            }
        }

        return new BrowserPrimitiveResult
        {
            Ok = true,
            Primitive = command.Primitive,
            TabId = command.TabId,
            Result = new JsonObject
            {
                ["mode"] = "standard",
                ["executed"] = true,
                ["observation_source"] = "browser_executor",
                ["before_value"] = command.Primitive == BrowserPrimitiveNames.Fill ? Truncate(beforeValue, 200) : null,
                ["after_value"] = command.Primitive == BrowserPrimitiveNames.Fill ? Truncate(afterValue, 200) : null,
                ["readback_matched"] = command.Primitive == BrowserPrimitiveNames.Fill ? readbackMatched : null,
            },
        };
    }

    private static string? NormalizeNewlines(string? value) => value?.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');

    private static string? Truncate(string? value, int max) =>
        value is null ? null : value.Length <= max ? value : value[..max];
}
