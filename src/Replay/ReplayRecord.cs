using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace LinkEts2Nav.Replay;

public enum RecordKind : byte { Keyframe = 1, Input = 2, FrameEnd = 3, PluginRestart = 4 }

// Each record is self-contained. Its length includes the header and the trailing length.
// A payload may contain any byte, including the magic or an entire nested record.
internal readonly ref struct ReplayRecord
{
    internal const string DriverEntry = "Driver";
    internal const int HeaderSize = 4 + 4 + 16 + 8 + 8 + 1 + 4;
    internal const int EnvelopeSize = HeaderSize + sizeof(int);
    internal static ReadOnlySpan<byte> Magic => "LNR1"u8;

    private readonly IReadOnlyList<(string Module, ReadOnlyMemory<byte> Data)>? states;
    private readonly string? module;
    private readonly ReadOnlySpan<byte> data;
    internal RecordKind Kind { get; }
    internal long Size { get; }

    internal ReplayRecord(IReadOnlyList<(string Module, ReadOnlyMemory<byte> Data)> states)
    {
        ArgumentNullException.ThrowIfNull(states);
        this.states = states;
        Kind = RecordKind.Keyframe;
        Size = EnvelopeSize;
        foreach (var state in states)
            Size += EntrySize(state.Module, state.Data.Length);
    }

    internal ReplayRecord(string module, ReadOnlySpan<byte> data)
        : this(module, data, module == DriverEntry ? RecordKind.FrameEnd : RecordKind.Input) { }

    private ReplayRecord(string module, ReadOnlySpan<byte> data, RecordKind kind)
    {
        this.module = module;
        this.data = data;
        Kind = kind;
        Size = EnvelopeSize + EntrySize(module, data.Length);
    }

    internal static ReplayRecord PluginRestart() => new(DriverEntry, [], RecordKind.PluginRestart);

    private static long EntrySize(string module, int dataLength)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(module);
        return 8L + Encoding.UTF8.GetByteCount(module) + dataLength;
    }

    // The caller checks the unit limit before renting a buffer.
    internal void Write(Stream destination, Guid session, long sequence, long frame)
    {
        var length = checked((int)Size);
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            using var encoded = new MemoryStream(buffer, 0, length, writable: true);
            using var writer = new BinaryWriter(encoded, Encoding.UTF8);
            writer.Write(Magic);
            writer.Write(length);
            Span<byte> id = stackalloc byte[16];
            session.TryWriteBytes(id);
            writer.Write(id);
            writer.Write(sequence);
            writer.Write(frame);
            writer.Write((byte)Kind);
            writer.Write(states?.Count ?? 1);
            if (states is null)
                WriteEntry(writer, module!, data);
            else
                foreach (var state in states)
                    WriteEntry(writer, state.Module, state.Data.Span);

            writer.Write(length);
            if (encoded.Position != length)
                throw new InvalidOperationException("Replay data changed while encoding the record.");
            destination.Write(buffer.AsSpan(0, length));
            destination.Flush();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static void WriteEntry(BinaryWriter writer, string module, ReadOnlySpan<byte> bytes)
    {
        var name = Encoding.UTF8.GetBytes(module);
        writer.Write(name.Length);
        writer.Write(bytes.Length);
        writer.Write(name);
        writer.Write(bytes);
    }

    // For a standalone segment left by an interrupted process. Ignore a torn record and any
    // uncommitted inputs before it. Read lengths in order, never search inside opaque data.
    internal static long RecoverLength(Stream source)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        Span<byte> footer = stackalloc byte[4];
        var committed = 0L;
        var end = source.Length;
        source.Position = 0;
        while (end - source.Position >= EnvelopeSize)
        {
            var start = source.Position;
            source.ReadExactly(header);
            var size = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
            if (!header.StartsWith(Magic) || size < EnvelopeSize || size > end - start) break;
            var kind = (RecordKind)header[40];
            if (kind is not (RecordKind.Input or RecordKind.FrameEnd or RecordKind.Keyframe or RecordKind.PluginRestart) ||
                (start == 0 && kind != RecordKind.Keyframe)) break;
            source.Position = start + size - footer.Length;
            source.ReadExactly(footer);
            if (BinaryPrimitives.ReadInt32LittleEndian(footer) != size) break;
            if (kind != RecordKind.Input) committed = source.Position;
        }
        return committed;
    }
}
