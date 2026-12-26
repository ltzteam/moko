using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Moko.Publishing;

public static class NativeFrames
{
    public const uint ProtocolVersion = 1;
    public const int MaxFrameBytes = 1024 * 1024;

    private static InvalidDataException FrameTooLarge(string message)
    {
        var error = new InvalidDataException(message);
        error.Data["moko_frame_too_large"] = true;
        return error;
    }

    internal static bool IsFrameTooLarge(Exception error) => error.Data["moko_frame_too_large"] is true;

    public static async Task WriteAsync(Stream stream, JsonNode message, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message);
        if (payload.Length > MaxFrameBytes) throw FrameTooLarge("Native message 超过 1 MiB 限制");
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(length, (uint)payload.Length);
        await stream.WriteAsync(length, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<JsonObject?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var length = new byte[4];
        var first = await stream.ReadAsync(length.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
        if (first == 0) return null;
        await stream.ReadExactlyAsync(length.AsMemory(1, 3), cancellationToken).ConfigureAwait(false);
        var size = BinaryPrimitives.ReadUInt32LittleEndian(length);
        if (size > MaxFrameBytes) throw FrameTooLarge("Native message 超过 1 MiB 限制");
        var payload = new byte[size];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return JsonNode.Parse(payload)?.AsObject() ?? throw new InvalidDataException("Native message 不是 JSON object");
    }

    public static void Validate(JsonObject message)
    {
        if (!uint.TryParse(message["protocol_version"]?.ToJsonString(), out var version) || version != ProtocolVersion) throw new InvalidDataException("Native protocol version 不受支持");
        if (message["type"]?.GetValue<string>() is not { Length: > 0 }) throw new InvalidDataException("Native message 缺少 type");
    }

    public static async Task ForwardAsync(Stream input, Stream output, CancellationToken cancellationToken)
    {
        while (await ReadAsync(input, cancellationToken).ConfigureAwait(false) is { } message)
        {
            Validate(message);
            await WriteAsync(output, message, cancellationToken).ConfigureAwait(false);
        }
    }
}
