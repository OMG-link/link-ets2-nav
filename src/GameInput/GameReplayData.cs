using System.Buffers.Binary;
using System.Text;

namespace LinkEts2Nav.Input;

internal enum GamePipeInputKind : byte { Connected = 1, Message, Disconnected }
internal enum GameLogInputKind : byte { Reset = 1, History, NewLine }

internal readonly record struct GamePipeInput(GamePipeInputKind Kind, ReadOnlyMemory<byte> Message = default);
internal readonly record struct GameLogInput(GameLogInputKind Kind, string? Line = null);
internal sealed record GameReplayFrame(IReadOnlyList<GamePipeInput> Pipe, IReadOnlyList<GameLogInput> Log);

internal static class GameReplayData
{
    private const byte Version = 1;
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    internal static byte[] Encode(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        write(writer);
        return stream.ToArray();
    }

    internal static byte[] EncodeFrame(IReadOnlyList<GamePipeInput> pipe, IReadOnlyList<GameLogInput> log) => Encode(writer =>
    {
        writer.Write(Version);
        writer.Write(pipe.Count);
        foreach (var input in pipe)
        {
            writer.Write((byte)input.Kind);
            if (input.Kind == GamePipeInputKind.Message)
                WriteBytes(writer, input.Message.Span);
        }

        writer.Write(log.Count);
        foreach (var input in log)
        {
            writer.Write((byte)input.Kind);
            if (input.Kind != GameLogInputKind.Reset)
                WriteString(writer, input.Line!);
        }
    });

    internal static GameReplayFrame DecodeFrame(ReadOnlyMemory<byte> data)
    {
        var reader = new GameReplayReader(data);
        if (reader.Byte() != Version)
            throw new InvalidDataException("Unsupported GameInput frame version.");

        var pipe = reader.Items(() => (GamePipeInputKind)reader.Byte() switch
        {
            GamePipeInputKind.Connected => new GamePipeInput(GamePipeInputKind.Connected),
            GamePipeInputKind.Message => new GamePipeInput(GamePipeInputKind.Message, reader.Bytes()),
            GamePipeInputKind.Disconnected => new GamePipeInput(GamePipeInputKind.Disconnected),
            _ => throw new InvalidDataException("Unknown GameInput pipe input.")
        });
        var log = reader.Items(() => (GameLogInputKind)reader.Byte() switch
        {
            GameLogInputKind.Reset => new GameLogInput(GameLogInputKind.Reset),
            GameLogInputKind.History => new GameLogInput(GameLogInputKind.History, reader.String()),
            GameLogInputKind.NewLine => new GameLogInput(GameLogInputKind.NewLine, reader.String()),
            _ => throw new InvalidDataException("Unknown GameInput log input.")
        });
        reader.ExpectEnd();
        return new(pipe, log);
    }

    internal static void WriteBytes(BinaryWriter writer, ReadOnlySpan<byte> bytes)
    {
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    internal static void WriteString(BinaryWriter writer, string value) => WriteBytes(writer, Utf8.GetBytes(value));

    internal static void WriteItems<T>(BinaryWriter writer, IReadOnlyCollection<T> items, Action<T> write)
    {
        writer.Write(items.Count);
        foreach (var item in items)
            write(item);
    }
}

internal sealed class GameReplayReader(ReadOnlyMemory<byte> data)
{
    private ReadOnlyMemory<byte> remaining = data;

    internal byte Byte() => Take(1).Span[0];

    internal bool Boolean() => Byte() switch
    {
        0 => false,
        1 => true,
        _ => throw new InvalidDataException("Invalid GameInput Boolean value.")
    };

    internal int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Take(sizeof(int)).Span);
    internal ReadOnlyMemory<byte> Bytes() => Take(Int32());
    internal string String() => GameReplayData.Utf8.GetString(Bytes().Span);

    internal T[] Items<T>(Func<T> read)
    {
        var count = Int32();
        // Every item in these sequences consumes at least one byte.
        if (count < 0 || count > remaining.Length)
            throw new InvalidDataException("Invalid GameInput item count.");
        var items = new T[count];
        for (var i = 0; i < count; i++)
            items[i] = read();
        return items;
    }

    internal void ExpectEnd()
    {
        if (!remaining.IsEmpty)
            throw new InvalidDataException("Unexpected bytes after GameInput data.");
    }

    private ReadOnlyMemory<byte> Take(int length)
    {
        if (length < 0 || length > remaining.Length)
            throw new InvalidDataException("Invalid GameInput field length.");
        var value = remaining[..length];
        remaining = remaining[length..];
        return value;
    }
}
