using System.Buffers.Text;
using System.Buffers;
using System.Text;
using System.Text.Json;

namespace LinkEts2Nav.Replay;

// A record starts with ASCII RS and an eight-digit hexadecimal byte length,
// followed by a JSON object and LF. RS cannot occur literally in valid JSON.
// The fixed-width sequence field allows size checks before allocating a sequence.
internal sealed class RecordFrame
{
    internal const byte Marker = 0x1e;
    internal const int HeaderSize = 9;
    internal const int SequenceOffset = HeaderSize + 13;
    internal const int SequenceSize = 16;

    private readonly byte[] prefix;
    private readonly byte[] content;
    private static readonly byte[] Ending = "}\n"u8.ToArray();

    internal RecordFrame(Guid sessionId, long frame, DateTimeOffset receivedAt, string module, JsonElement value)
    {
        prefix = Encoding.UTF8.GetBytes(
            $"\u001e00000000{{\"sequence\":\"0000000000000000\",\"type\":\"state\",\"sessionId\":\"{sessionId:D}\",\"frame\":{frame}," +
            $"\"receivedAt\":\"{receivedAt:O}\",\"module\":{JsonSerializer.Serialize(module)},\"content\":");
        content = Encoding.UTF8.GetBytes(value.GetRawText());
        Length = (long)prefix.Length + content.Length + Ending.Length;
        if (!Utf8Formatter.TryFormat((uint)Length, prefix.AsSpan(1, 8), out _, new StandardFormat('X', 8)))
            throw new InvalidOperationException("Could not encode the record length.");
    }

    internal long Length { get; }

    internal void SetSequence(long sequence)
    {
        if (!Utf8Formatter.TryFormat(sequence, prefix.AsSpan(SequenceOffset, SequenceSize), out _,
                new StandardFormat('X', SequenceSize)))
            throw new InvalidOperationException("Could not encode the record sequence.");
    }

    internal void WriteTo(ReplayRing destination)
    {
        destination.WritePart(prefix);
        destination.WritePart(content);
        destination.WritePart(Ending);
    }
}
