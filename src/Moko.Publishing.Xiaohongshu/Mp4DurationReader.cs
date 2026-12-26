using System.Buffers.Binary;

namespace Moko.Publishing.Xiaohongshu;

/// <summary>从 MP4/MOV 容器 moov/mvhd box 读取时长（秒）。跳过 mdat 不读正文，解析失败安全返回 null。</summary>
public static class Mp4DurationReader
{
    public static double? TryReadSeconds(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return FindInBoxes(stream, stream.Length, 0);
        }
        catch
        {
            return null;
        }
    }

    private static double? FindInBoxes(Stream stream, long end, int depth)
    {
        if (depth > 4) return null;
        var count = 0;
        Span<byte> header = stackalloc byte[16];
        while (stream.Position + 8 <= end && count++ < 64)
        {
            if (stream.Read(header[..8]) != 8) return null;
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
            var type = System.Text.Encoding.ASCII.GetString(header.Slice(4, 4));
            var headerSize = 8L;
            if (size == 1)
            {
                if (stream.Read(header[8..16]) != 8) return null;
                size = BinaryPrimitives.ReadUInt64BigEndian(header[8..16]);
                headerSize = 16L;
            }
            if (size < (ulong)headerSize) return null;
            var boxEnd = Math.Min(end, stream.Position - headerSize + (long)size);

            if (type == "mvhd" && ReadMvhd(stream, boxEnd) is { } seconds) return seconds;
            if (type == "moov")
            {
                if (FindInBoxes(stream, boxEnd, depth + 1) is { } nested) return nested;
            }
            stream.Seek(boxEnd, SeekOrigin.Begin);
        }
        return null;
    }

    private static double? ReadMvhd(Stream stream, long boxEnd)
    {
        Span<byte> body = stackalloc byte[32];
        var read = stream.Read(body);
        if (read < 20) return null;
        var version = body[0];
        ulong timescale;
        ulong duration;
        if (version == 1)
        {
            if (read < 32) return null;
            timescale = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(20, 4));
            duration = BinaryPrimitives.ReadUInt64BigEndian(body.Slice(24, 8));
        }
        else
        {
            timescale = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(12, 4));
            duration = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(16, 4));
        }
        if (timescale == 0 || duration == 0 || duration == ulong.MaxValue || duration == uint.MaxValue) return null;
        _ = boxEnd;
        return (double)duration / timescale;
    }
}
