using System.IO.Pipes;
using LinkEts2Nav;

namespace Main.Tests;

public sealed class PipeCancellationTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ReaderHandlesStopBeforeTheModuleJoinsIt(bool useWait, bool failCleanup)
    {
        using var exit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        exit.CancelAfter(TimeSpan.FromSeconds(10));
        var name = $"navigation-{Guid.NewGuid():N}";
        using var reader = new NamedPipeServerStream(name, PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var writer = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous);
        var connected = reader.WaitForConnectionAsync(exit.Token);
        await writer.ConnectAsync(exit.Token);
        await connected;
        using var unblockOnTimeout = exit.Token.Register(writer.Dispose);

        var sessions = 0;
        var canceled = false;
        var failure = new IOException();
        void FailCleanup() => throw failure;

        // The reader owns the cancellation contract. Both ways of joining see a successful task.
        async Task ReceiveAsync(CancellationToken stopping, Action<Exception> report)
        {
            try { await reader.ReadAsync(new byte[1], stopping).ConfigureAwait(false); }
            catch (OperationCanceledException error) when (
                stopping.IsCancellationRequested && error.CancellationToken == stopping)
            {
                canceled = true;
            }
            catch (Exception error) { report(error); }
        }

        var error = Record.Exception(() => NavigationSession.Run(exit.Token, session =>
        {
            if (++sessions == 2)
            {
                exit.Cancel();
                return;
            }

            // Cleanup runs in reverse order. A failure after the join must still reach Main.
            if (failCleanup) session.OnStop(FailCleanup);
            var read = ReceiveAsync(session.Stopping, session.ReportException);
            session.OnStop(useWait ? read.Wait : read.GetAwaiter().GetResult);
            Assert.False(read.IsCompleted);
            session.RequestRestart();
        }));

        Assert.True(canceled);
        if (failCleanup)
        {
            Assert.Same(failure, error);
            Assert.Contains(nameof(FailCleanup), failure.StackTrace);
            Assert.Equal(1, sessions);
        }
        else
        {
            Assert.Null(error);
            Assert.Equal(2, sessions);
        }
    }
}
