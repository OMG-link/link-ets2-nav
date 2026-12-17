using LinkEts2Nav.Shared;
using Xunit;

namespace Shared.Tests;

public sealed class EventBufferTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RequiresPositiveRetention(int size) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new EventBuffer<int>(size));

    [Fact]
    public void EachSubscriptionStartsAtTheTailAndReadsIndependently()
    {
        var buffer = new EventBuffer<string>(3);
        using var first = buffer.Subscribe();
        using var second = buffer.Subscribe();

        buffer.Append("A");
        buffer.Publish();
        Assert.Equal(["A"], buffer.ReadNew(first));
        using var late = buffer.Subscribe();
        Assert.Empty(buffer.ReadNew(late));
        buffer.Append("B");
        buffer.Publish();
        Assert.Equal(["B"], buffer.ReadNew(first));
        Assert.Equal(["A", "B"], buffer.ReadNew(second));
        Assert.Equal(["B"], buffer.ReadNew(late));
        Assert.Empty(buffer.ReadNew(first));
        Assert.Empty(buffer.ReadNew(second));
    }

    [Fact]
    public void ReachingTwiceTheSizeDropsOneBatchAndKeepsUnreadPositions()
    {
        var buffer = new EventBuffer<int>(3);
        using var first = buffer.Subscribe();
        using var second = buffer.Subscribe();
        using var slow = buffer.Subscribe();

        for (var i = 1; i <= 4; i++)
            buffer.Append(i);
        buffer.Publish();
        Assert.Equal([1, 2, 3, 4], buffer.ReadNew(first));
        buffer.Append(5);
        buffer.Publish();
        var beforeTrim = buffer.ReadNew(second);
        buffer.Append(6);
        buffer.Publish();

        Assert.Equal([1, 2, 3, 4, 5], beforeTrim);
        Assert.Equal([5, 6], buffer.ReadNew(first));
        Assert.Equal([6], buffer.ReadNew(second));
        Assert.Equal([4, 5, 6], buffer.ReadNew(slow));
    }

    [Fact]
    public void SameEventTypeCanHaveIndependentBuffersAndReceipts()
    {
        var small = new EventBuffer<int>(3);
        var large = new EventBuffer<int>(5);
        using var a = small.Subscribe();
        using var b = large.Subscribe();

        for (var i = 1; i <= 6; i++)
        {
            small.Append(i);
            large.Append(i);
            small.Publish();
            large.Publish();
        }

        Assert.Throws<ArgumentException>(() => small.ReadNew(b));
        Assert.Equal([4, 5, 6], small.ReadNew(a));
        Assert.Equal([1, 2, 3, 4, 5, 6], large.ReadNew(b));
    }

    [Fact]
    public void DisposingOneSubscriptionLeavesTheOthersActiveAcrossRepeatedTrims()
    {
        var buffer = new EventBuffer<int>(1);
        using var active = buffer.Subscribe();
        var removed = buffer.Subscribe();
        buffer.Append(1);
        buffer.Publish();
        removed.Dispose();
        removed.Dispose();
        Assert.Throws<ObjectDisposedException>(() => buffer.ReadNew(removed));
        Assert.Equal([1], buffer.ReadNew(active));

        buffer.Append(2);
        buffer.Publish();
        buffer.Append(3);
        buffer.Publish();
        buffer.Append(4);
        buffer.Publish();
        Assert.Equal([4], buffer.ReadNew(active));
        Assert.Empty(buffer.ReadNew(active));
    }

    [Fact]
    public void ConcurrentReadsOfOneReceiptConsumeEachEventOnce()
    {
        const int count = 1024;
        var buffer = new EventBuffer<int>(count);
        using var shared = buffer.Subscribe();
        using var independent = buffer.Subscribe();
        var batches = new IReadOnlyList<int>[count];
        var options = new ParallelOptions { CancellationToken = TestContext.Current.CancellationToken };

        Parallel.For(0, count, options, i =>
        {
            buffer.Append(i);
            buffer.Publish();
            batches[i] = buffer.ReadNew(shared);
        });

        Assert.Empty(buffer.ReadNew(shared));
        Assert.Equal(Enumerable.Range(0, count), batches.SelectMany(batch => batch).Order());
        Assert.Equal(Enumerable.Range(0, count), buffer.ReadNew(independent).Order());
    }

    [Fact]
    public void SubscribeStartsAtThePublishedTailEvenWhenEventsArePending()
    {
        var buffer = new EventBuffer<string>(3);

        buffer.Append("A");
        using var first = buffer.Subscribe();
        buffer.Append("B");
        Assert.Empty(buffer.ReadNew(first));

        buffer.Publish();
        using var second = buffer.Subscribe();
        Assert.Equal(["A", "B"], buffer.ReadNew(first));
        Assert.Empty(buffer.ReadNew(second));

        buffer.Publish();
        Assert.Empty(buffer.ReadNew(first));
        Assert.Empty(buffer.ReadNew(second));
    }

    [Fact]
    public void SubscribersSeeTheSamePublishedTailUntilTheNextPublish()
    {
        var buffer = new EventBuffer<string>(3);
        using var first = buffer.Subscribe();
        using var second = buffer.Subscribe();

        buffer.Append("A");
        buffer.Publish();
        Assert.Equal(["A"], buffer.ReadNew(first));
        buffer.Append("B");

        Assert.Empty(buffer.ReadNew(first));
        Assert.Equal(["A"], buffer.ReadNew(second));

        buffer.Publish();
        Assert.Equal(["B"], buffer.ReadNew(first));
        Assert.Equal(["B"], buffer.ReadNew(second));
        Assert.Empty(buffer.ReadNew(first));
        Assert.Empty(buffer.ReadNew(second));
    }

    [Fact]
    public void TrimmingPendingEventsLeavesPublishedEventsAndReceiptsIntact()
    {
        var buffer = new EventBuffer<int>(3);
        using var first = buffer.Subscribe();
        using var second = buffer.Subscribe();

        buffer.Append(1);
        buffer.Append(2);
        buffer.Publish();
        for (var i = 3; i <= 8; i++)
            buffer.Append(i);

        Assert.Equal([1, 2], buffer.ReadNew(first));

        buffer.Publish();
        Assert.Equal([6, 7, 8], buffer.ReadNew(first));
        Assert.Equal([1, 2, 6, 7, 8], buffer.ReadNew(second));
    }

    [Fact]
    public void AWholeBatchCanTriggerMultiplePublishedTrims()
    {
        var buffer = new EventBuffer<int>(3);
        using var receipt = buffer.Subscribe();

        for (var i = 1; i <= 5; i++)
            buffer.Append(i);
        buffer.Publish();

        for (var i = 6; i <= 10; i++)
            buffer.Append(i);
        buffer.Publish();

        Assert.Equal([7, 8, 9, 10], buffer.ReadNew(receipt));
    }

    [Fact]
    public async Task ConcurrentReadSeesTheEntireBatchInExactlyOneRead()
    {
        var buffer = new EventBuffer<string>(3);
        using var receipt = buffer.Subscribe();
        buffer.Append("A");
        buffer.Append("B");

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = Task.Run(async () =>
        {
            await start.Task;
            return buffer.ReadNew(receipt);
        }, TestContext.Current.CancellationToken);
        var publish = Task.Run(async () =>
        {
            await start.Task;
            buffer.Publish();
        }, TestContext.Current.CancellationToken);
        start.SetResult();
        var first = await read;
        await publish;
        var second = buffer.ReadNew(receipt);

        Assert.Equal(1, new[] { first, second }.Count(batch => batch.Count == 0));
        Assert.Equal(["A", "B"], first.Concat(second));
    }
}
