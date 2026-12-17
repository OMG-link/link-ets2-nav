using System.Buffers.Text;

namespace LinkEts2Nav.Diagnostics;

// The caller serializes access using the session's file lock.
internal sealed class ReplayRing(Stream file, int capacity)
{
    private readonly Queue<Extent> records = new();
    private int nextOffset;
    private int writeOffset;
    private int used;
    private Extent? pendingClear;

    private readonly record struct Extent(int Offset, int Length);
    internal sealed class ClearFailure(Exception cause) : IOException("Could not clear an old replay record.", cause);

    private static readonly byte[] Zeros = new byte[64 * 1024];

    internal bool HasRecords => records.Count != 0;

    internal void Append(RecordFrame frame)
    {
        var length = checked((int)frame.Length);
        if (length > capacity)
            throw new ArgumentOutOfRangeException(nameof(frame));

        ClearPending();
        while (length > capacity - used)
        {
            var oldest = records.Dequeue();
            used -= oldest.Length;
            pendingClear = oldest;
            ClearPending();
        }

        // Retry cleanup of a partial write before the next append touches the file.
        var extent = new Extent(nextOffset, length);
        pendingClear = extent;
        writeOffset = nextOffset;
        frame.WriteTo(this);
        file.Flush();
        records.Enqueue(extent);
        used += length;
        nextOffset = writeOffset;
        pendingClear = null;
    }

    internal void WritePart(ReadOnlySpan<byte> bytes)
    {
        var firstLength = Math.Min(bytes.Length, capacity - writeOffset);
        file.Position = writeOffset;
        file.Write(bytes[..firstLength]);
        writeOffset = (writeOffset + firstLength) % capacity;

        if (firstLength < bytes.Length)
        {
            file.Position = 0;
            file.Write(bytes[firstLength..]);
            writeOffset = bytes.Length - firstLength;
        }
    }

    private void ClearPending()
    {
        if (pendingClear is not { } extent)
            return;

        // Clearing begins at the record marker, including for a wrapped record.
        writeOffset = extent.Offset;
        var remaining = extent.Length;
        try
        {
            while (remaining > 0)
            {
                var count = Math.Min(remaining, Zeros.Length);
                WritePart(Zeros.AsSpan(0, count));
                remaining -= count;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new ClearFailure(error);
        }
        pendingClear = null;
    }

    internal void CopyTo(Stream destination)
    {
        var buffer = new byte[64 * 1024];
        foreach (var record in records)
        {
            var firstLength = Math.Min(record.Length, capacity - record.Offset);
            CopyPart(record.Offset, firstLength);
            CopyPart(0, record.Length - firstLength);
        }

        void CopyPart(int offset, int length)
        {
            if (length == 0)
                return;

            file.Position = offset;
            while (length > 0)
            {
                var count = Math.Min(length, buffer.Length);
                file.ReadExactly(buffer.AsSpan(0, count));
                destination.Write(buffer.AsSpan(0, count));
                length -= count;
            }
        }
    }

    // Recover a standalone ring after the writer process exits. The bytes remain
    // in place so even a frame crossing the physical end can be copied in order.
    internal static void Recover(Stream source, Stream destination)
    {
        if (source.Length > DiagnosticRecorder.ReplayCapacity)
            throw new InvalidDataException("The replay ring exceeds its maximum size.");

        var bytes = new byte[(int)source.Length];
        source.Position = 0;
        source.ReadExactly(bytes);
        var frames = new SortedDictionary<long, Extent>();
        Span<byte> header = stackalloc byte[RecordFrame.SequenceOffset + RecordFrame.SequenceSize];
        var next = 0;
        while (next < bytes.Length)
        {
            var relative = bytes.AsSpan(next).IndexOf(RecordFrame.Marker);
            if (relative < 0)
                break;

            var offset = next + relative;
            next = offset + 1;
            if (bytes.Length < header.Length)
                break;

            var leading = Math.Min(header.Length, bytes.Length - offset);
            bytes.AsSpan(offset, leading).CopyTo(header);
            bytes.AsSpan(0, header.Length - leading).CopyTo(header[leading..]);
            if (!Utf8Parser.TryParse(header[1..RecordFrame.HeaderSize], out int length, out var lengthDigits, 'X')
                || lengthDigits != RecordFrame.HeaderSize - 1 || length <= header.Length || length > bytes.Length
                || !Utf8Parser.TryParse(header[RecordFrame.SequenceOffset..], out long sequence, out var sequenceDigits, 'X')
                || sequenceDigits != RecordFrame.SequenceSize || sequence <= 0)
                continue;

            var firstLength = Math.Min(length, bytes.Length - offset);
            var first = bytes.AsSpan(offset + 1, firstLength - 1);
            var second = bytes.AsSpan(0, length - firstLength);
            var last = second.IsEmpty ? bytes[offset + firstLength - 1] : second[^1];
            if (last != (byte)'\n' || first.IndexOfAny((byte)0, RecordFrame.Marker) >= 0
                || second.IndexOfAny((byte)0, RecordFrame.Marker) >= 0)
                continue;

            frames.Add(sequence, new Extent(offset, length));
            next = offset + firstLength;
        }

        foreach (var frame in frames.Values)
        {
            var firstLength = Math.Min(frame.Length, bytes.Length - frame.Offset);
            destination.Write(bytes.AsSpan(frame.Offset, firstLength));
            destination.Write(bytes.AsSpan(0, frame.Length - firstLength));
        }
    }
}
