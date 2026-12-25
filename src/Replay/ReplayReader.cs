using System.Buffers.Binary;
using System.Text;

namespace LinkEts2Nav.Replay;

public static class ReplayReader
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static IEnumerable<(long Frame, RecordKind Kind, IReadOnlyDictionary<string, ReadOnlyMemory<byte>> Entries)>
        Read(string path)
    {
        using var stream = File.OpenRead(path);
        var header = new byte[ReplayRecord.HeaderSize];
        Guid? session = null;
        long sequence = 0;
        while (stream.Position < stream.Length)
        {
            var start = stream.Position;
            var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            if (!header.AsSpan(0, read).StartsWith(ReplayRecord.Magic))
                throw new InvalidDataException("回放记录的文件标记无效。");
            // The header buffer is reused. Never report bytes left over from the previous record.
            var frame = read >= 40 ? BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(32)) : -1;
            if (read < header.Length)
                throw RecordError(frame, new EndOfStreamException("回放记录头不完整。"));
            var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            if (length < ReplayRecord.EnvelopeSize || length > ReplayUnits.MaximumUnitBytes || length > stream.Length - start)
                throw RecordError(frame, new InvalidDataException("回放记录的长度无效。"));

            var id = new Guid(header.AsSpan(8, 16));
            var next = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(24));
            var kind = (RecordKind)header[40];
            var count = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(41));
            if (next <= 0 || frame < 0 || (session.HasValue && (id != session || next - 1 != sequence)) ||
                kind is not (RecordKind.Keyframe or RecordKind.Input or RecordKind.FrameEnd or RecordKind.PluginRestart) ||
                (kind == RecordKind.Keyframe ? count < 1 : count != 1))
                throw RecordError(frame, new InvalidDataException("回放记录的会话、序号或条目数无效。"));
            session = id;
            sequence = next;

            var body = new byte[length - header.Length];
            IReadOnlyDictionary<string, ReadOnlyMemory<byte>> entries;
            try
            {
                stream.ReadExactly(body);
                entries = ReadEntries(body, length, count);
                if (kind == RecordKind.PluginRestart && (!entries.TryGetValue(ReplayRecord.DriverEntry, out var marker) || !marker.IsEmpty))
                    throw new InvalidDataException($"插件重启记录必须包含一个空的 {ReplayRecord.DriverEntry} 条目。");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or DecoderFallbackException)
            {
                throw RecordError(frame, error);
            }
            yield return (frame, kind, entries);
        }
    }

    private static InvalidDataException RecordError(long frame, Exception error)
    {
        var location = frame >= 0 ? $"回放第 {frame} 帧" : "回放记录";
        return new InvalidDataException($"{location}解析失败。{error.Message}", error);
    }

    private static IReadOnlyDictionary<string, ReadOnlyMemory<byte>> ReadEntries(byte[] body, int length, int count)
    {
        var remaining = body.AsMemory(0, body.Length - sizeof(int));
        if (BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(remaining.Length)) != length ||
            count > remaining.Length / 9)
            throw new InvalidDataException("回放记录的结尾或条目数无效。");

        var entries = new Dictionary<string, ReadOnlyMemory<byte>>(count, StringComparer.Ordinal);
        for (var index = 0; index < count; index++)
        {
            if (remaining.Length < 8)
                throw new InvalidDataException("回放条目头不完整。");
            var nameLength = BinaryPrimitives.ReadInt32LittleEndian(remaining.Span);
            var dataLength = BinaryPrimitives.ReadInt32LittleEndian(remaining.Span[4..]);
            remaining = remaining[8..];
            if (nameLength <= 0 || nameLength > remaining.Length)
                throw new InvalidDataException("回放条目的模块名长度无效。");
            if (dataLength < 0 || dataLength > remaining.Length - nameLength)
                throw new InvalidDataException("回放条目的数据长度无效。");
            var name = Utf8.GetString(remaining.Span[..nameLength]);
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidDataException("回放条目缺少有效的模块名。");
            if (name == "Main")
                name = ReplayRecord.DriverEntry;
            if (!entries.TryAdd(name, remaining.Slice(nameLength, dataLength)))
                throw new InvalidDataException($"回放条目的模块名 {name} 重复。");
            remaining = remaining[(nameLength + dataLength)..];
        }
        if (!remaining.IsEmpty)
            throw new InvalidDataException("回放记录含有多余字节。");
        return entries;
    }
}
