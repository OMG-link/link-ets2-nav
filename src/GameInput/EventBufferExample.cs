using LinkEts2Nav.Shared;

namespace LinkEts2Nav.Input;

// Example only. GameInputSession will choose the actual event types and buffer sizes.
internal sealed class EventBufferExample(int bufferSize)
{
    private readonly EventBuffer<string> events = new(bufferSize);

    internal void OnInput(string value) => events.Append(value);

    // Call once per frame after processing new log lines and synchronizing the frame snapshot.
    internal void OnFrameCompleted() => events.Publish();

    // Subscribers receive a module-owned handle. The buffer stays private.
    internal Subscription Subscribe() => new(events.Subscribe());

    internal IReadOnlyList<string> ReadNew(Subscription subscription) => events.ReadNew(subscription.Receipt);

    internal sealed class Subscription : IDisposable
    {
        internal Subscription(EventBuffer<string>.IReceipt receipt) => Receipt = receipt;

        internal EventBuffer<string>.IReceipt Receipt { get; }

        public void Dispose() => Receipt.Dispose();
    }
}
