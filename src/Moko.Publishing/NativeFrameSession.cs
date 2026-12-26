using System.Text.Json;
using System.Text.Json.Nodes;

namespace Moko.Publishing;

/// <summary>
/// 单个 socket 连接代际上的 Native Messaging 帧收发会话。
/// 超时/取消或帧校验失败时先在非取消窗口内丢弃迟到响应，失败则关闭该连接代际，绝不把半帧留给下一请求。
/// </summary>
public sealed class NativeFrameSession(Stream stream, Action closeGeneration, TimeSpan? drainTimeout = null)
{
    private readonly TimeSpan _drainTimeout = drainTimeout ?? TimeSpan.FromSeconds(2);
    private int _closed;

    public bool IsHealthy => Volatile.Read(ref _closed) == 0;

    public async Task<JsonObject> SendAsync(JsonObject request, uint? timeoutMs, CancellationToken cancellationToken)
    {
        if (!IsHealthy) throw new ExecutorException("Native 连接代际已关闭");

        var payload = request.DeepClone().AsObject();
        var requestId = Guid.NewGuid().ToString();
        payload["protocol_version"] = NativeFrames.ProtocolVersion;
        payload["request_id"] = requestId;

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await NativeFrames.WriteAsync(stream, payload, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            CloseGeneration();
            throw;
        }

        using var timeoutCts = timeoutMs is { } ms ? new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Max(1, ms))) : null;
        using var linkedCts = timeoutCts is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            return await ReadMatchingAsync(requestId, linkedCts.Token).ConfigureAwait(false);
        }
        catch (InvalidDataException error) when (NativeFrames.IsFrameTooLarge(error))
        {
            // 声明长度已越界，流对齐不可恢复，立即关闭。
            CloseGeneration();
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await TryDrainAsync(requestId).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException timeoutError) when (timeoutCts?.IsCancellationRequested == true)
        {
            await TryDrainAsync(requestId).ConfigureAwait(false);
            throw new TimeoutException($"Native 请求超时（{timeoutMs} ms）", timeoutError);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException)
        {
            await TryDrainAsync(requestId).ConfigureAwait(false);
            throw;
        }
        catch (Exception error) when (error is EndOfStreamException or IOException or ObjectDisposedException or System.Net.Sockets.SocketException)
        {
            CloseGeneration();
            throw new ExecutorException("Native host 已断开", true);
        }
    }

    private async Task<JsonObject> ReadMatchingAsync(string requestId, CancellationToken cancellationToken)
    {
        var message = await NativeFrames.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
        if (message is null) throw new EndOfStreamException("Native host EOF");
        NativeFrames.Validate(message);
        var responseId = message["request_id"]?.GetValue<string>();
        if (!string.Equals(responseId, requestId, StringComparison.Ordinal))
            throw new InvalidDataException($"Native response request ID 不匹配（期望 {requestId}，收到 {responseId ?? "null"}）");
        return message;
    }

    private async Task<bool> TryDrainAsync(string requestId)
    {
        try
        {
            using var drainCts = new CancellationTokenSource(_drainTimeout);
            var drained = await ReadMatchingAsync(requestId, drainCts.Token).ConfigureAwait(false);
            return drained is not null && IsHealthy;
        }
        catch
        {
            CloseGeneration();
            return false;
        }
    }

    private void CloseGeneration()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try { closeGeneration(); } catch { }
    }
}
