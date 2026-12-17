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
        Assert.Equal(["A"], buffer.ReadNew(first));
        using var late = buffer.Subscribe();
        Assert.Empty(buffer.ReadNew(late));
        buffer.Append("B");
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
        Assert.Equal([1, 2, 3, 4], buffer.ReadNew(first));
        buffer.Append(5);
        var beforeTrim = buffer.ReadNew(second);
        buffer.Append(6);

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
        removed.Dispose();
        removed.Dispose();
        Assert.Throws<ObjectDisposedException>(() => buffer.ReadNew(removed));
        Assert.Equal([1], buffer.ReadNew(active));

        buffer.Append(2);
        buffer.Append(3);
        buffer.Append(4);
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
            batches[i] = buffer.ReadNew(shared);
        });

        Assert.Empty(buffer.ReadNew(shared));
        Assert.Equal(Enumerable.Range(0, count), batches.SelectMany(batch => batch).Order());
        Assert.Equal(Enumerable.Range(0, count), buffer.ReadNew(independent).Order());
    }
}
