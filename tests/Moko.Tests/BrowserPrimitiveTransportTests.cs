using System.Net.Sockets;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class BrowserPrimitiveTransportTests
{
    [Fact]
    public void Primitive_command_and_result_serialize_with_snake_case_contract()
    {
        var command = new BrowserPrimitiveCommand
        {
            Primitive = BrowserPrimitiveNames.Click,
            Mode = BrowserPrimitiveModes.DiagnosticCdp,
            TabId = 42,
            TimeoutMs = 5000,
            Params = new JsonObject { ["target"] = "#body" },
        };

        using var doc = JsonDocument.Parse(MokoJson.Serialize(command));
        var root = doc.RootElement;
        Assert.Equal("click", root.GetProperty("primitive").GetString());
        Assert.Equal("diagnostic_cdp", root.GetProperty("mode").GetString());
        Assert.Equal(42UL, root.GetProperty("tab_id").GetUInt64());
        Assert.Equal(5000u, root.GetProperty("timeout_ms").GetUInt32());
        Assert.Equal("#body", root.GetProperty("params").GetProperty("target").GetString());

        var result = new BrowserPrimitiveResult
        {
            Ok = false,
            Primitive = BrowserPrimitiveNames.Click,
            TabId = 42,
            Error = new BrowserPrimitiveError { Code = "protected_commit_target", Message = "保护目标", Retryable = false },
        };
        using var rdoc = JsonDocument.Parse(MokoJson.Serialize(result));
        Assert.False(rdoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("protected_commit_target", rdoc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.False(rdoc.RootElement.GetProperty("error").GetProperty("retryable").GetBoolean());

        var decoded = JsonSerializer.Deserialize<BrowserPrimitiveResult>(MokoJson.Serialize(result), MokoJson.Options);
        Assert.NotNull(decoded);
        Assert.Equal("protected_commit_target", decoded.Error!.Code);
    }

    [Fact]
    public async Task Partial_response_timeout_closes_socket_generation_and_releases_gate()
    {
        using var stream = new ControllableDuplexStream();
        var closed = 0;
        var session = new NativeFrameSession(stream, () => closed++, TimeSpan.FromMilliseconds(80));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        stream.EnqueueIncoming(new byte[] { 0x10, 0x00 });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.SendAsync(new JsonObject { ["type"] = "observe" }, 5000, cts.Token));

        Assert.Equal(1, closed);
        Assert.False(session.IsHealthy);
    }

    [Fact]
    public async Task Subsequent_request_after_clean_drain_matches_only_its_own_response()
    {
        using var stream = new ControllableDuplexStream();
        var closed = 0;
        var session = new NativeFrameSession(stream, () => closed++, TimeSpan.FromSeconds(2));
        using var cts = new CancellationTokenSource();

        var sendTask = session.SendAsync(new JsonObject { ["type"] = "observe" }, 5000, cts.Token);
        await stream.WaitForWrittenBytesAsync(1);
        var firstId = ReadRequestIds(stream.WrittenBytesSnapshot()).Single();
        cts.Cancel();

        _ = Task.Run(async () =>
        {
            await Task.Delay(20);
            stream.EnqueueIncoming(Frame(new JsonObject { ["type"] = "observation", ["protocol_version"] = 1, ["request_id"] = firstId }));
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sendTask);
        Assert.Equal(0, closed);
        Assert.True(session.IsHealthy);

        // 陈旧响应（如果上一帧没被正确丢弃也会干扰判断）
        var nextTask = session.SendAsync(new JsonObject { ["type"] = "observe" }, 2000, CancellationToken.None);
        await stream.WaitForWrittenBytesAsync(100);
        var ids = ReadRequestIds(stream.WrittenBytesSnapshot());
        Assert.Equal(2, ids.Count);
        var secondId = ids[1];
        stream.EnqueueIncoming(Frame(new JsonObject { ["type"] = "observation", ["protocol_version"] = 1, ["request_id"] = secondId, ["marker"] = 2 }));
        var response = await nextTask;
        Assert.Equal(2, response["marker"]!.GetValue<int>());
    }

    [Fact]
    public async Task Oversized_declared_frame_length_is_rejected_immediately_and_closes_stream()
    {
        using var stream = new ControllableDuplexStream();
        var closed = 0;
        var session = new NativeFrameSession(stream, () => closed++, TimeSpan.FromSeconds(5));
        var sendTask = session.SendAsync(new JsonObject { ["type"] = "observe" }, 5000, CancellationToken.None);
        await stream.WaitForWrittenBytesAsync(1);
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, NativeFrames.MaxFrameBytes + 1u);
        stream.EnqueueIncoming(header);

        await Assert.ThrowsAsync<InvalidDataException>(() => sendTask);
        Assert.Equal(1, closed);
        Assert.False(session.IsHealthy);
    }

    [Fact]
    public async Task Frame_exceeding_1MiB_write_budget_throws_before_writing()
    {
        var stream = new MemoryStream();
        var big = new JsonObject { ["type"] = "x", ["data"] = new string('a', NativeFrames.MaxFrameBytes) };
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeFrames.WriteAsync(stream, big, CancellationToken.None));
        Assert.Equal(0, stream.Length);
    }

    [Fact]
    public async Task NativeBridge_maps_legacy_unsupported_request_to_extension_outdated()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var socketPath = Path.Combine(Path.GetTempPath(), $"moko-nb-{Guid.NewGuid():N}.sock");
        await using var bridge = NativeBridge.Listen(socketPath);
        using var client = new System.Net.Sockets.Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await client.ConnectAsync(new UnixDomainSocketEndPoint(socketPath));
        var serverStream = new NetworkStream(client, ownsSocket: false);
        await WaitUntilBridgeConnected(bridge);

        var hostLoop = Task.Run(async () =>
        {
            while (await NativeFrames.ReadAsync(serverStream, CancellationToken.None) is { } req)
            {
                var reply = new JsonObject
                {
                    ["type"] = "error",
                    ["protocol_version"] = 1,
                    ["request_id"] = req["request_id"]!.DeepClone(),
                    ["error"] = "Unsupported request",
                };
                await NativeFrames.WriteAsync(serverStream, reply, CancellationToken.None);
            }
        });

        var result = await bridge.InvokePrimitiveAsync(new BrowserPrimitiveCommand { Primitive = BrowserPrimitiveNames.ListTabs });
        Assert.False(result.Ok);
        Assert.Equal("extension_outdated", result.Error!.Code);

        client.Dispose();
        try { await hostLoop.WaitAsync(TimeSpan.FromSeconds(3)); } catch (Exception) { }
    }

    [Fact]
    public async Task NativeBridge_reads_extension_info_and_list_tabs_results()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var socketPath = Path.Combine(Path.GetTempPath(), $"moko-nb-{Guid.NewGuid():N}.sock");
        await using var bridge = NativeBridge.Listen(socketPath);
        using var client = new System.Net.Sockets.Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await client.ConnectAsync(new UnixDomainSocketEndPoint(socketPath));
        var serverStream = new NetworkStream(client, ownsSocket: false);
        await WaitUntilBridgeConnected(bridge);

        var hostLoop = Task.Run(async () =>
        {
            while (await NativeFrames.ReadAsync(serverStream, CancellationToken.None) is { } req)
            {
                var primitive = req["primitive"]?.GetValue<string>();
                var resultNode = primitive == BrowserPrimitiveNames.ExtensionInfo
                    ? new JsonObject { ["extension_version"] = "0.2.0", ["protocol_version"] = 1, ["supported_primitives"] = new JsonArray("list_tabs"), ["cdp_available"] = false }
                    : new JsonObject { ["tabs"] = new JsonArray(new JsonObject { ["tab_id"] = 7, ["window_id"] = 1, ["title"] = "t", ["origin"] = "https://x.com", ["url"] = "https://x.com/a?b=1", ["active"] = true, ["status"] = "complete", ["observable_by_content_script"] = true, ["restricted"] = false }) };
                var reply = new JsonObject
                {
                    ["type"] = "browser_primitive_result",
                    ["protocol_version"] = 1,
                    ["request_id"] = req["request_id"]!.DeepClone(),
                    ["ok"] = true,
                    ["primitive"] = primitive,
                    ["result"] = resultNode,
                };
                await NativeFrames.WriteAsync(serverStream, reply, CancellationToken.None);
            }
        });

        var info = await bridge.GetExtensionInfoAsync(CancellationToken.None);
        Assert.Equal("0.2.0", info!.ExtensionVersion);
        var tabs = await bridge.InvokePrimitiveAsync(new BrowserPrimitiveCommand { Primitive = BrowserPrimitiveNames.ListTabs });
        Assert.True(tabs.Ok);
        Assert.Single(BrowserTabInfo.ParseList(tabs.Result));

        client.Dispose();
        try { await hostLoop.WaitAsync(TimeSpan.FromSeconds(3)); } catch (Exception) { }
    }

    private static async Task WaitUntilBridgeConnected(NativeBridge bridge)
    {
        for (var i = 0; i < 100 && !bridge.IsConnected; i++) await Task.Delay(10);
        Assert.True(bridge.IsConnected);
    }

    private static List<string> ReadRequestIds(byte[] written)
    {
        var ids = new List<string>();
        var offset = 0;
        while (offset + 4 <= written.Length)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(written.AsSpan(offset, 4));
            if (offset + 4 + size > written.Length) break;
            using var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(written, offset + 4, (int)size));
            ids.Add(doc.RootElement.GetProperty("request_id").GetString()!);
            offset += 4 + (int)size;
        }
        return ids;
    }

    private static byte[] Frame(JsonObject obj)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(obj);
        var result = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(result, (uint)payload.Length);
        payload.CopyTo(result, 4);
        return result;
    }

    private sealed class ControllableDuplexStream : Stream
    {
        private readonly Queue<byte> _incoming = new();
        private readonly SemaphoreSlim _available = new(0);
        private readonly List<byte> _written = [];
        public byte[] WrittenBytesSnapshot() { lock (_written) return _written.ToArray(); }

        public void EnqueueIncoming(byte[] bytes)
        {
            lock (_incoming)
            {
                foreach (var b in bytes) _incoming.Enqueue(b);
                _available.Release();
            }
        }

        public async Task WaitForWrittenBytesAsync(int count)
        {
            for (var i = 0; i < 200; i++)
            {
                lock (_written)
                    if (_written.Count >= count) return;
                await Task.Delay(5);
            }
            throw new TimeoutException("未写入预期字节");
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                lock (_incoming)
                {
                    if (_incoming.Count > 0)
                    {
                        var n = Math.Min(buffer.Length, _incoming.Count);
                        for (var i = 0; i < n; i++) buffer.Span[i] = _incoming.Dequeue();
                        return n;
                    }
                }
                await _available.WaitAsync(cancellationToken);
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_written) _written.AddRange(buffer.Skip(offset).Take(count));
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (_written) _written.AddRange(buffer.ToArray());
            return ValueTask.CompletedTask;
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
