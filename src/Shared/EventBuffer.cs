namespace LinkEts2Nav.Shared;

// Link this source into each publisher. Only the publisher owns the buffer.
internal sealed class EventBuffer<TEvent>
{
    private readonly object gate = new();
    private readonly List<TEvent> events = [];
    private readonly List<TEvent> pending = [];
    private readonly int bufferSize;
    private long firstIndex;

    internal EventBuffer(int bufferSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bufferSize);
        this.bufferSize = bufferSize;
    }

    internal IReceipt Subscribe()
    {
        lock (gate)
            return new Receipt(gate, firstIndex + events.Count);
    }

    internal void Append(TEvent item)
    {
        lock (gate)
            AppendAndTrim(pending, item);
    }

    internal void Publish()
    {
        lock (gate)
        {
            foreach (var item in pending)
            {
                if (AppendAndTrim(events, item))
                    firstIndex += bufferSize;
            }

            pending.Clear();
        }
    }

    private bool AppendAndTrim(List<TEvent> list, TEvent item)
    {
        list.Add(item);
        if (list.Count != 2L * bufferSize)
            return false;

        list.RemoveRange(0, bufferSize);
        return true;
    }

    internal IReadOnlyList<TEvent> ReadNew(IReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt is not Receipt cursor || cursor.Gate != gate)
            throw new ArgumentException("The receipt belongs to a different event buffer.", nameof(receipt));

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(cursor.IsDisposed, cursor);

            // Absolute positions survive trimming without visiting every subscription.
            var start = (int)Math.Max(0, cursor.NextIndex - firstIndex);
            if (start == events.Count)
                return [];

            var result = new TEvent[events.Count - start];
            events.CopyTo(start, result, 0, result.Length);
            cursor.NextIndex = firstIndex + events.Count;
            return result;
        }
    }

    internal interface IReceipt : IDisposable { }

    // The lock also identifies the owner without keeping its event list alive.
    private sealed class Receipt(object gate, long nextIndex) : IReceipt
    {
        internal object Gate { get; } = gate;
        internal long NextIndex { get; set; } = nextIndex;
        internal bool IsDisposed { get; private set; }

        public void Dispose()
        {
            lock (Gate)
                IsDisposed = true;
        }
    }
}
