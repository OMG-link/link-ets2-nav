using LinkEts2Nav;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Replay;

namespace Main.Tests;

public sealed class NavigationSessionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void StartupFailureStopsInitializedModulesInReverseOrderAndSurvivesCleanupFailure()
    {
        using var exit = new CancellationTokenSource(Timeout);
        var expected = new InvalidOperationException();
        var stopped = new List<int>();
        var error = Assert.Throws<InvalidOperationException>(() => NavigationSession.Run(exit.Token, session =>
        {
            var diagnostics = DiagnosticLog.Start(null, session.Id, session.CurrentFrame, DiagnosticLevel.Error);
            session.OnStop(diagnostics.Stop);
            var context = session.Modules.CreateContext(diagnostics);
            Assert.Same(diagnostics, context.GetDiagnostics());
            Assert.Equal(session.Stopping, context.GetStoppingToken());
            session.OnStop(() => stopped.Add(1));
            context.OnStop(() =>
            {
                Assert.True(context.GetStoppingToken().IsCancellationRequested);
                stopped.Add(2);
                throw new IOException();
            });
            throw expected;
        }));

        Assert.Same(expected, error);
        Assert.Equal([2, 1], stopped);
    }

    [Fact]
    public void EarlyReportPreventsTheFirstFrameAndKeepsTheFirstFailure()
    {
        using var exit = new CancellationTokenSource(Timeout);
        var first = new InvalidOperationException();
        var frames = 0;
        var error = Assert.Throws<InvalidOperationException>(() => NavigationSession.Run(exit.Token, session =>
        {
            var diagnostics = DiagnosticLog.Start(null, session.Id, session.CurrentFrame, DiagnosticLevel.Error);
            session.OnStop(diagnostics.Stop);
            Action<Exception> report = session.Modules.CreateContext(diagnostics).ReportException;
            report(first);
            Parallel.For(0, 16, _ => report(new IOException()));
            session.StartMainLoop(() => frames++);
        }));

        Assert.Same(first, error);
        Assert.False(exit.IsCancellationRequested);
        Assert.Equal(0, frames);
    }

    [Fact]
    public void FrameFailureWakesMainAndPreservesTheOriginalStack()
    {
        using var exit = new CancellationTokenSource(Timeout);
        var main = Environment.CurrentManagedThreadId;
        var worker = 0;
        var frames = 0;
        var cleanup = 0;
        var expected = new InvalidOperationException();

        void FailedFrame()
        {
            worker = Environment.CurrentManagedThreadId;
            frames++;
            throw expected;
        }

        var error = Assert.Throws<InvalidOperationException>(() => NavigationSession.Run(exit.Token, session =>
        {
            session.OnStop(() => cleanup = Environment.CurrentManagedThreadId);
            session.OnStop(() => throw new IOException("Later cleanup failure."));
            session.StartMainLoop(FailedFrame);
        }));

        Assert.Same(expected, error);
        Assert.Contains(nameof(FailedFrame), error.StackTrace);
        Assert.Equal(1L, error.Data[NavigationSession.ErrorFrameKey]);
        Assert.NotEqual(main, worker);
        Assert.Equal(main, cleanup);
        Assert.Equal(1, frames);
        Assert.False(exit.IsCancellationRequested);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(50L)]
    public void FailedKeyframeCapturePreservesTheExceptionAndFrame(long failedFrame)
    {
        using var exit = new CancellationTokenSource(Timeout);
        var expected = new InvalidOperationException();
        var frames = 0;
        ReadOnlyMemory<byte> ReadBrokenState()
        {
            if (failedFrame == 0 || frames == 1) throw expected;
            return ReadOnlyMemory<byte>.Empty;
        }

        var error = Assert.Throws<InvalidOperationException>(() => NavigationSession.Run(exit.Token, session =>
        {
            if (failedFrame == 50) session.SetReplayFrame(49);
            var recorder = ReplayRecorder.StartBlackHole();
            session.OnStop(recorder.Stop);
            session.ConfigureRecording(recorder, ("GameInput", ReadBrokenState));
            session.StartMainLoop(() => frames++);
        }));

        Assert.Same(expected, error);
        Assert.Contains(nameof(ReadBrokenState), error.StackTrace);
        Assert.Equal(failedFrame, error.Data[NavigationSession.ErrorFrameKey]);
        Assert.Equal(failedFrame == 0 ? 0 : 1, frames);
        Assert.False(exit.IsCancellationRequested);
    }

    [Fact]
    public void FailureDuringRestartWinsEvenIfExitWasAlsoRequested()
    {
        using var exit = new CancellationTokenSource(Timeout);
        var first = new IOException();
        var attempts = 0;
        var stopped = false;
        var error = Assert.Throws<IOException>(() => NavigationSession.Run(exit.Token, session =>
        {
            attempts++;
            Action<Exception> report = session.ReportException;
            session.OnStop(() => stopped = true);
            session.StartMainLoop(() =>
            {
                session.RequestRestart();
                // The frame is still in flight when Main starts draining the old session.
                if (!session.Stopping.WaitHandle.WaitOne(Timeout)) throw new TimeoutException();
                exit.Cancel();
                report(first);
            });
        }));

        Assert.Same(first, error);
        Assert.True(stopped);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void ModuleFailureAfterTheLastFrameStillCancelsRestart()
    {
        using var exit = new CancellationTokenSource(Timeout);
        using var releaseCallback = new ManualResetEventSlim();
        var expected = new IOException();
        var sessions = 0;
        var frames = 0;
        var error = Assert.Throws<IOException>(() => NavigationSession.Run(exit.Token, session =>
        {
            Assert.Equal(1, ++sessions);
            Action<Exception> report = session.ReportException;
            var worker = new Thread(() =>
            {
                if (releaseCallback.Wait(Timeout)) report(expected);
                else report(new TimeoutException());
            });
            worker.Start();
            session.OnStop(() =>
            {
                // The main loop has already joined. There will be no next frame to poll for errors.
                releaseCallback.Set();
                worker.Join();
            });
            session.StartMainLoop(() =>
            {
                frames++;
                session.RequestRestart();
            });
        }));

        Assert.Same(expected, error);
        Assert.Equal(1, frames);
        Assert.False(exit.IsCancellationRequested);
    }

    [Fact]
    public void CleanupFailureAloneVetoesRestart()
    {
        using var exit = new CancellationTokenSource(Timeout);
        var attempts = 0;
        Assert.Throws<IOException>(() => NavigationSession.Run(exit.Token, session =>
        {
            Assert.Equal(1, ++attempts);
            session.OnStop(() => throw new IOException());
            session.RequestRestart();
        }));
    }

    [Fact]
    public void RestartUsesFreshStateAndExitDuringShutdownWinsOverAnotherRestart()
    {
        using var exit = new CancellationTokenSource(Timeout);
        var stopped = new List<int>();
        var attempts = 0;
        NavigationSession.Run(exit.Token, session =>
        {
            var current = ++attempts;
            Assert.Equal(current - 1, stopped.Count);
            Assert.False(session.Stopping.IsCancellationRequested);
            session.OnStop(() =>
            {
                Assert.True(session.Stopping.IsCancellationRequested);
                stopped.Add(current);
                if (current == 2) exit.Cancel();
            });
            session.StartMainLoop(() =>
            {
                session.RequestRestart();
                if (!session.Stopping.WaitHandle.WaitOne(Timeout)) throw new TimeoutException();
                session.Stopping.ThrowIfCancellationRequested();
            });
        });

        Assert.Equal([1, 2], stopped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitlyReportedFailureIsNeverReclassifiedAsNormalCancellation(bool wrapped)
    {
        using var exit = new CancellationTokenSource(Timeout);
        Exception? reported = null;
        var actual = Record.Exception(() => NavigationSession.Run(exit.Token, session =>
        {
            session.OnStop(() =>
            {
                var canceled = new OperationCanceledException(session.Stopping);
                reported = wrapped ? new AggregateException(canceled, new IOException()) : canceled;
                session.ReportException(reported);
            });
            exit.Cancel();
        }));

        Assert.NotNull(reported);
        Assert.Same(reported, actual);
    }

    [Fact]
    public void FrameCancellationFromAnotherSourceIsStillAnErrorDuringStop()
    {
        using var exit = new CancellationTokenSource(Timeout);
        var unrelated = new CancellationToken(canceled: true);
        var error = Assert.Throws<OperationCanceledException>(() => NavigationSession.Run(exit.Token, session =>
        {
            session.StartMainLoop(() =>
            {
                exit.Cancel();
                if (!session.Stopping.WaitHandle.WaitOne(Timeout)) throw new TimeoutException();
                unrelated.ThrowIfCancellationRequested();
            });
        }));
        Assert.Equal(unrelated, error.CancellationToken);
    }

    [Fact]
    public async Task ExitDuringTheFrameIntervalDoesNotBeginTheNextFrame()
    {
        using var exit = new CancellationTokenSource(Timeout);
        using var preparingSecond = new ManualResetEventSlim();
        var executed = new List<long>();
        var finalFrame = -1L;
        var finished = false;
        Thread? loop = null;
        var sessionTask = Task.Run(() => NavigationSession.Run(exit.Token, session =>
        {
            session.OnStop(() => finalFrame = session.CurrentFrame());
            session.StartMainLoop(() =>
            {
                executed.Add(session.CurrentFrame());
                return false;
            }, (() =>
            {
                if (session.CurrentFrame() == 1)
                {
                    loop = Thread.CurrentThread;
                    preparingSecond.Set();
                }
                return true;
            }, _ => finished = true));
        }), TestContext.Current.CancellationToken);

        try
        {
            Assert.True(preparingSecond.Wait(Timeout, TestContext.Current.CancellationToken));
            var frameThread = Assert.IsAssignableFrom<Thread>(loop);
            Assert.True(SpinWait.SpinUntil(
                () => (frameThread.ThreadState & ThreadState.WaitSleepJoin) != 0 || sessionTask.IsCompleted,
                TimeSpan.FromSeconds(2)));
            Assert.False(sessionTask.IsCompleted);
        }
        finally { exit.Cancel(); }
        await sessionTask.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.False(finished);
        Assert.Equal([1L], executed);
        Assert.Equal(1, finalFrame);
    }

    [Fact]
    public void UnrelatedCancellationDuringShutdownIsStillAnError()
    {
        using var exit = new CancellationTokenSource(Timeout);
        var unrelated = new CancellationToken(canceled: true);
        var error = Assert.Throws<OperationCanceledException>(() => NavigationSession.Run(exit.Token, session =>
        {
            session.OnStop(unrelated.ThrowIfCancellationRequested);
            exit.Cancel();
        }));
        Assert.Equal(unrelated, error.CancellationToken);
    }
}
