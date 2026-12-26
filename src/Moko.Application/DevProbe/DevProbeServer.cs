using System.Net.Sockets;
using System.Text.Json.Nodes;
using Moko.Publishing;

namespace Moko.Application.DevProbe;

public enum DevProbeStartStatus
{
    Started,
    AlreadyRunning,
    Failed,
}

public sealed record DevProbeStartResult(DevProbeStartStatus Status, string SocketPath, string? Detail = null);

/// <summary>
/// 本机开发探针 Unix socket 服务端。一问一答后即关闭连接，避免残留半帧串包。
/// 若已有存活监听进程占用同路径 socket，不删文件、不抢占，返回 AlreadyRunning。
/// </summary>
public sealed class DevProbeServer(
    string socketPath,
    Func<JsonObject, CancellationToken, Task<JsonObject>> handler,
    TimeSpan? requestTimeout = null,
    int maxConcurrency = 8) : IAsyncDisposable
{
    private readonly string _socketPath = socketPath;
    private readonly Func<JsonObject, CancellationToken, Task<JsonObject>> _handler = handler;
    private readonly TimeSpan _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _concurrency = new(Math.Max(1, maxConcurrency), Math.Max(1, maxConcurrency));
    private readonly CancellationTokenSource _stop = new();
    private Socket? _listener;
    private Task? _acceptLoop;
    private bool _ownsSocketFile;
    private bool _disposed;

    public string SocketPath => _socketPath;

    public async Task<DevProbeStartResult> StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            var directory = Path.GetDirectoryName(_socketPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            if (File.Exists(_socketPath))
            {
                if (await IsLiveSocketAsync(_socketPath, TimeSpan.FromMilliseconds(400), cancellationToken).ConfigureAwait(false))
                    return new DevProbeStartResult(DevProbeStartStatus.AlreadyRunning, _socketPath, "已有存活的开发探针服务监听该 socket，本实例不抢占。");
                File.Delete(_socketPath);
            }

            var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                listener.Listen(16);
            }
            catch
            {
                listener.Dispose();
                throw;
            }

            _listener = listener;
            _ownsSocketFile = true;
            _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _stop.Token));
            return new DevProbeStartResult(DevProbeStartStatus.Started, _socketPath);
        }
        catch (Exception error)
        {
            return new DevProbeStartResult(DevProbeStartStatus.Failed, _socketPath, error.Message);
        }
    }

    private async Task AcceptLoopAsync(Socket listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket? client = null;
            try
            {
                client = await listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested) return;
                continue;
            }

            await _concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
            var connectionClient = client;
            _ = Task.Run(() => HandleConnectionAsync(connectionClient, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleConnectionAsync(Socket client, CancellationToken serverToken)
    {
        try
        {
            using var stream = new NetworkStream(client, ownsSocket: true);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
            timeoutCts.CancelAfter(_requestTimeout);
            var token = timeoutCts.Token;

            JsonObject? request;
            try
            {
                request = await NativeFrames.ReadAsync(stream, token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 帧不完整或超限时直接关闭该连接，绝不把字节流留给下一位。
                return;
            }
            if (request is null) return;

            JsonObject response;
            if (request["type"]?.GetValue<string>() == DevProbeProtocol.PingType)
            {
                response = DevProbeProtocol.BuildResponse(request["request_id"]?.GetValue<string>(), ok: true, new JsonObject { ["pong"] = true });
            }
            else
            {
                try
                {
                    if (request["type"]?.GetValue<string>() != DevProbeProtocol.RequestType ||
                        request["command"]?.GetValue<string>() is not { Length: > 0 })
                    {
                        response = DevProbeProtocol.BuildResponse(request["request_id"]?.GetValue<string>(), false,
                            error: DevProbeProtocol.Error("invalid_request", "请求 type 或 command 不合法"));
                    }
                    else
                    {
                        response = await _handler(request, token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    response = DevProbeProtocol.BuildResponse(request["request_id"]?.GetValue<string>(), false,
                        error: DevProbeProtocol.Error("request_timeout", "开发探针请求超时已取消", retryable: true));
                }
                catch (Exception error)
                {
                    response = DevProbeProtocol.BuildResponse(request["request_id"]?.GetValue<string>(), false,
                        error: DevProbeProtocol.Error("handler_error", Truncate(error.Message, 400)));
                }
            }

            try
            {
                await NativeFrames.WriteAsync(stream, response, token).ConfigureAwait(false);
            }
            catch
            {
                // 客户端提前断开或超时，忽略写失败即可。
            }
        }
        finally
        {
            _concurrency.Release();
        }
    }

    internal static async Task<bool> IsLiveSocketAsync(string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            await probe.ConnectAsync(new UnixDomainSocketEndPoint(path), cts.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _stop.Cancel();
        try { _listener?.Dispose(); } catch { }
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
        }
        _concurrency.Dispose();
        _stop.Dispose();
        if (_ownsSocketFile)
        {
            try { if (File.Exists(_socketPath)) File.Delete(_socketPath); } catch { }
        }
    }
}
