using System.Net.Sockets;
using System.Text.Json.Nodes;
using Moko.Publishing;

namespace Moko.Application.DevProbe;

public static class DevProbeClient
{
    public static async Task<JsonObject> SendAsync(
        string socketPath,
        string command,
        JsonObject? parameters = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var request = DevProbeProtocol.CreateRequest(command, parameters);
        if (!OperatingSystem.IsWindows() && !File.Exists(socketPath))
        {
            throw new DevProbeException(
                "dev_probe_not_running",
                $"开发探针桥未运行：找不到 socket 文件 {socketPath}。",
                "请先以 Debug 模式运行 Moko 桌面端（如 make dev），并确认开发探针未被 MOKO_DEV_PROBE=0 关闭；若刚启动应用，请稍等 1 秒再试。");
        }
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(40);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(effectiveTimeout);

        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), timeoutCts.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException)
        {
            throw new DevProbeException(
                "dev_probe_unreachable",
                $"无法连接 Moko 开发探针桥（{socketPath}）：{error.Message}",
                "请先以 Debug 模式运行 Moko 桌面端（如 make dev），并确认开发探针未被 MOKO_DEV_PROBE=0 关闭；若刚启动应用，请稍等 1 秒再试。");
        }

        try
        {
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            await NativeFrames.WriteAsync(stream, request, timeoutCts.Token).ConfigureAwait(false);
            var response = await NativeFrames.ReadAsync(stream, timeoutCts.Token).ConfigureAwait(false);
            if (response is null) throw new DevProbeException("dev_probe_eof", "开发探针桥在返回响应前关闭了连接。");
            if (response["type"]?.GetValue<string>() != DevProbeProtocol.ResponseType)
                throw new DevProbeException("dev_probe_protocol_error", "开发探针桥返回了未知类型的响应。");
            var requestId = request["request_id"]?.GetValue<string>();
            if (!string.Equals(response["request_id"]?.GetValue<string>(), requestId, StringComparison.Ordinal))
                throw new DevProbeException("dev_probe_protocol_error", "开发探针桥响应 request_id 不匹配。");
            return response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException error)
        {
            throw new DevProbeException("dev_probe_timeout", $"等待开发探针桥响应超时（{effectiveTimeout.TotalSeconds:0.#} 秒）：{error.Message}", "若浏览器正忙或页面加载缓慢，请稍后重试或增大 --timeout。");
        }
    }
}
