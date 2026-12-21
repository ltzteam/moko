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
public sealed class NativeBridge : IObservationTransport, IAsyncDisposable
{
    private readonly Socket _listener;
    private readonly string _socketPath;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly object _connectionLock = new();
    private Socket? _connection;
    private Task? _acceptLoop;

    private NativeBridge(Socket listener, string socketPath)
    {
        _listener = listener;
        _socketPath = socketPath;
    }

    public bool IsConnected
    {
        get { lock (_connectionLock) return _connection?.Connected == true; }
    }

    public static NativeBridge Listen(string? socketPath = null)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("NativeBridge 当前仅支持 macOS Unix socket");
        var path = socketPath ?? NativePaths.DefaultSocketPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidDataException("Socket 路径无效"));
        if (File.Exists(path))
        {
            var mode = File.GetUnixFileMode(path);
            _ = mode;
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
        }, cancellationToken).ConfigureAwait(false);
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
        }, cancellationToken).ConfigureAwait(false);
        if (response["type"]?.GetValue<string>() == "error") throw new ExecutorException("目标检查失败", true);
        return response["hit"]?.GetValue<bool>() == true;
    }

    private async Task<JsonObject> RequestAsync(JsonObject request, CancellationToken cancellationToken)
    {
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var requestId = Guid.NewGuid().ToString();
            request["protocol_version"] = NativeFrames.ProtocolVersion;
            request["request_id"] = requestId;
            Socket socket;
            lock (_connectionLock) socket = _connection ?? throw new ExecutorException("浏览器扩展未连接");
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            await NativeFrames.WriteAsync(stream, request, cancellationToken).ConfigureAwait(false);
            var response = await NativeFrames.ReadAsync(stream, cancellationToken).ConfigureAwait(false) ?? throw new ExecutorException("Native host 已断开");
            NativeFrames.Validate(response);
            if (response["request_id"]?.GetValue<string>() != requestId) throw new InvalidDataException("Native response request ID 不匹配");
            return response;
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var socket = await _listener.AcceptAsync(_stop.Token).ConfigureAwait(false);
                lock (_connectionLock)
                {
                    _connection?.Dispose();
                    _connection = socket;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) when (_stop.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Dispose();
        lock (_connectionLock) _connection?.Dispose();
        if (_acceptLoop is not null) await _acceptLoop.ConfigureAwait(false);
        if (File.Exists(_socketPath)) File.Delete(_socketPath);
        _stop.Dispose();
        _requestGate.Dispose();
    }
}
