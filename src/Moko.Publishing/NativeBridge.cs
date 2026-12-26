using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Moko.Publishing;

public static class NativePaths
{
    public static string DefaultSocketPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, "Library", "Application Support", "com.moko.app", "native.sock");
    }
}

/// <summary>桌面进程内的单连接 Native Messaging 桥；请求与响应按 request_id 关联。</summary>
public sealed class NativeBridge : IBrowserPrimitiveTransport, IDiagnosticSessionTransport, IAsyncDisposable
{
    private readonly Socket _listener;
    private readonly string _socketPath;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly object _connectionLock = new();
    private Socket? _connection;
    private NativeFrameSession? _session;
    private ExtensionInfo? _extensionInfo;
    private Task? _acceptLoop;

    private NativeBridge(Socket listener, string socketPath)
    {
        _listener = listener;
        _socketPath = socketPath;
    }

    internal string SocketPath => _socketPath;

    public ExtensionInfo? CachedExtensionInfo
    {
        get { lock (_connectionLock) return _extensionInfo; }
    }

    public bool IsConnected
    {
        get { lock (_connectionLock) return _session?.IsHealthy == true && _connection?.Connected == true; }
    }

    public static NativeBridge Listen(string? socketPath = null)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("NativeBridge 当前仅支持 macOS Unix socket");
        var path = socketPath ?? NativePaths.DefaultSocketPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidDataException("Socket 路径无效"));
        if (File.Exists(path))
        {
            File.Delete(path);
        }
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        listener.Listen(4);
        var bridge = new NativeBridge(listener, path);
        bridge._acceptLoop = bridge.AcceptLoopAsync();
        return bridge;
    }

    public async Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
    {
        var response = await RequestAsync(new JsonObject
        {
            ["type"] = "observe",
            ["query"] = JsonSerializer.SerializeToNode(query, MokoJson.Options),
        }, null, cancellationToken).ConfigureAwait(false);
        if (response["type"]?.GetValue<string>() == "error") throw new ExecutorException(response["error"]?.GetValue<string>() ?? "扩展观察失败");
        return response["observation"]?.Deserialize<Observation>(MokoJson.Options) ?? throw new InvalidDataException("扩展响应缺少 observation");
    }

    public async Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken)
    {
        var response = await RequestAsync(new JsonObject
        {
            ["type"] = "hit_test",
            ["query"] = JsonSerializer.SerializeToNode(query, MokoJson.Options),
            ["target"] = target,
            ["point"] = new JsonObject { ["x"] = x, ["y"] = y },
        }, null, cancellationToken).ConfigureAwait(false);
        if (response["type"]?.GetValue<string>() == "error") throw new ExecutorException("目标检查失败", true);
        return response["hit"]?.GetValue<bool>() == true;
    }

    public async Task<BrowserPrimitiveResult> InvokePrimitiveAsync(BrowserPrimitiveCommand command, CancellationToken cancellationToken = default)
    {
        var timeoutMs = command.TimeoutMs == 0 ? 10000u : Math.Clamp(command.TimeoutMs, 100u, 120000u);
        var envelope = new JsonObject
        {
            ["type"] = "browser_primitive",
            ["primitive"] = command.Primitive,
            ["mode"] = string.IsNullOrWhiteSpace(command.Mode) ? BrowserPrimitiveModes.Standard : command.Mode,
            ["params"] = command.Params?.DeepClone() ?? new JsonObject(),
            ["timeout_ms"] = timeoutMs,
        };
        if (command.TabId is { } tabId) envelope["tab_id"] = tabId;
        if (!string.IsNullOrEmpty(command.ConfirmationToken)) envelope["diagnostic_confirmation_token"] = command.ConfirmationToken;

        var response = await RequestAsync(envelope, timeoutMs, cancellationToken).ConfigureAwait(false);
        var type = response["type"]?.GetValue<string>();
        if (type == "error")
        {
            var rawError = response["error"]?.ToString() ?? "扩展返回错误";
            var code = rawError.Contains("Unsupported request", StringComparison.OrdinalIgnoreCase)
                ? "extension_outdated"
                : ExtractErrorCode(rawError);
            return BrowserPrimitiveResult.Failure(command.Primitive, code, rawError, command.TabId,
                retryable: code is "extension_disconnected" or "observation_timeout");
        }
        if (type != "browser_primitive_result") throw new InvalidDataException($"未预期的原语响应类型：{type}");
        var decoded = JsonSerializer.Deserialize<BrowserPrimitiveResult>(response.ToJsonString(), MokoJson.Options)
            ?? throw new InvalidDataException("原语响应反序列化失败");
        return decoded with { Primitive = string.IsNullOrEmpty(decoded.Primitive) ? command.Primitive : decoded.Primitive };
    }

    private static string ExtractErrorCode(string message)
    {
        var colon = message.IndexOf(':');
        var head = (colon > 0 ? message[..colon] : message).Trim();
        return head.Length > 0 && head.All(ch => char.IsLower(ch) || char.IsDigit(ch) || ch == '_') ? head : "primitive_error";
    }

    public async Task<ExtensionInfo?> GetExtensionInfoAsync(CancellationToken cancellationToken)
    {
        var cached = CachedExtensionInfo;
        if (cached is not null) return cached;
        var info = await BrowserPrimitiveTransportExtensions.QueryExtensionInfoAsync(this, cancellationToken).ConfigureAwait(false);
        lock (_connectionLock)
        {
            if (IsConnected) _extensionInfo = info;
        }
        return info;
    }

    public async Task<bool> CloseDiagnosticSessionAsync(CancellationToken cancellationToken)
    {
        var response = await RequestAsync(new JsonObject { ["type"] = "diagnostic_session", ["action"] = "close" }, 5000, cancellationToken).ConfigureAwait(false);
        return response["ok"]?.GetValue<bool>() ?? response["type"]?.GetValue<string>() != "error";
    }

    private async Task<JsonObject> RequestAsync(JsonObject request, uint? timeoutMs, CancellationToken cancellationToken)
    {
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            NativeFrameSession session;
            lock (_connectionLock)
            {
                session = _session is { IsHealthy: true } current && _connection?.Connected == true
                    ? current
                    : throw new ExecutorException("浏览器扩展未连接", true);
            }
            return await session.SendAsync(request, timeoutMs, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private void CloseSocketGeneration(Socket socket)
    {
        lock (_connectionLock)
        {
            if (!ReferenceEquals(_connection, socket)) return;
            try { socket.Dispose(); } catch { }
            _connection = null;
            _session = null;
            _extensionInfo = null;
        }
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var socket = await _listener.AcceptAsync(_stop.Token).ConfigureAwait(false);
                NativeFrameSession session;
                lock (_connectionLock)
                {
                    _connection?.Dispose();
                    _connection = socket;
                    _extensionInfo = null;
                    session = new NativeFrameSession(new NetworkStream(socket, ownsSocket: false), () => CloseSocketGeneration(socket));
                    _session = session;
                }
                _ = Task.Run(() => WarmExtensionInfoAsync(session));
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) when (_stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
    }

    private async Task WarmExtensionInfoAsync(NativeFrameSession generation)
    {
        try
        {
            await Task.Delay(200, _stop.Token).ConfigureAwait(false);
            var result = await InvokePrimitiveAsync(new BrowserPrimitiveCommand { Primitive = BrowserPrimitiveNames.ExtensionInfo, TimeoutMs = 3000 }, _stop.Token).ConfigureAwait(false);
            if (!result.Ok || result.Result is null) return;
            lock (_connectionLock)
            {
                if (ReferenceEquals(_session, generation) && IsConnected)
                    _extensionInfo = ExtensionInfo.FromResultNode(result.Result);
            }
        }
        catch
        {
            // 旧扩展或后台暂不可用时保留未缓存状态，后续显式查询会给出结构化错误。
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Dispose();
        lock (_connectionLock)
        {
            _connection?.Dispose();
            _connection = null;
            _session = null;
        }
        if (_acceptLoop is not null) await _acceptLoop.ConfigureAwait(false);
        if (File.Exists(_socketPath)) File.Delete(_socketPath);
        _stop.Dispose();
        _requestGate.Dispose();
    }
}
