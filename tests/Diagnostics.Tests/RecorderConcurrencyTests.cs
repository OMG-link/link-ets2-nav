using LinkEts2Nav.Diagnostics;
using Xunit;
using static Diagnostics.Tests.RecorderTestTools;

namespace Diagnostics.Tests;

public sealed class RecorderConcurrencyTests
{
    [Fact]
    public async Task DiagnosticHoldsFileLockAcrossBothWritesAndOnlyDiagnosticLockDuringCallbacks()
    {
        var log = new ControlledStream();
        var replay = new ControlledStream();
        var recorder = new DiagnosticRecorder(log, replay, 4096);
        var callbacks = new List<string>();
        using var write = new Pause();
        using var callback = new Pause();
        replay.BeforeWrite = _ =>
        {
            replay.BeforeWrite = null;
            write.Wait();
        };
        recorder.Subscribe((module, _) =>
        {
            callbacks.Add(module);
            if (module == "A")
                callback.Wait();
        });

        var first = Run(() => recorder.RecordDiagnostic("A", Value));
        await write.Entered;
        Assert.Equal(["A"], Modules(ReadFrames(log.ToArray())));
        var state = Run(() => recorder.RecordState("S", Value));
        await Pending(first);
        await Pending(state);
        write.Unblock();

        await callback.Entered;
        Assert.True(await state.WaitAsync(TestTimeout, TestContext.Current.CancellationToken));
        var second = Run(() => recorder.RecordDiagnostic("B", Value));
        await Pending(first);
        await Pending(second);
        callback.Unblock();

        Assert.True(await first.WaitAsync(TestTimeout, TestContext.Current.CancellationToken));
        Assert.True(await second.WaitAsync(TestTimeout, TestContext.Current.CancellationToken));
        Assert.Equal(["A", "B"], callbacks);
        Assert.Equal(["A", "B"], Modules(ReadFrames(log.ToArray())));
        Assert.Equal(["A", "S", "B"], Modules(ReadFrames(replay.ToArray())));
        Assert.Null(recorder.Stop());
    }

    [Fact]
    public async Task SaveReservesItsSlotBeforeWaitingAndCopiesWithTheFileLockHeld()
    {
        using var temp = new TestDirectory();
        var replay = new ControlledStream();
        var recorder = new DiagnosticRecorder(new MemoryStream(), replay, 4096);
        using var write = new Pause();
        using var read = new Pause();
        replay.BeforeWrite = _ =>
        {
            replay.BeforeWrite = null;
            write.Wait();
        };
        replay.BeforeRead = () =>
        {
            replay.BeforeRead = null;
            read.Wait();
        };

        var initial = Run(() => recorder.RecordState("initial", Value));
        await write.Entered;
        const string comment = "中文备注\r\n 第二行 ";
        var first = Run(() => recorder.SaveReplay(temp.At("first"), comment));
        await Pending(first);
        await RejectSecondSave();
        write.Unblock();

        await read.Entered;
        await RejectSecondSave();
        var diagnostic = Run(() => recorder.RecordDiagnostic("diagnostic", Value));
        var state = Run(() => recorder.RecordState("state", Value));
        await Pending(diagnostic);
        await Pending(state);
        Assert.False(Directory.Exists(temp.At("first")));
        read.Unblock();

        await first.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        Assert.True(await initial.WaitAsync(TestTimeout, TestContext.Current.CancellationToken));
        Assert.True(await diagnostic.WaitAsync(TestTimeout, TestContext.Current.CancellationToken));
        Assert.True(await state.WaitAsync(TestTimeout, TestContext.Current.CancellationToken));
        Assert.Equal(["initial"], Modules(ReadSaved(temp.At("first"))));
        Assert.Equal(comment, File.ReadAllText(Path.Combine(temp.At("first"), DiagnosticRecorder.CommentFileName)));
        Assert.Throws<ReplaySaveException>(() => recorder.SaveReplay(temp.At("first"), "replace"));
        Assert.Equal(["initial"], Modules(ReadSaved(temp.At("first"))));
        Assert.True(recorder.RecordState("retry", Value));
        recorder.SaveReplay(temp.At("retried"), new string('备', 4000));
        Assert.Equal(4, ReadSaved(temp.At("retried")).Length);
        Assert.Throws<ReplaySaveException>(() => recorder.SaveReplay(temp.At("long"), new string('备', 4001)));
        Assert.False(Directory.Exists(temp.At("long")));
        Assert.Null(recorder.Stop());

        async Task RejectSecondSave()
        {
            var second = Run(() => Assert.Throws<ReplaySaveException>(
                () => recorder.SaveReplay(temp.At("second"), null)));
            var failure = await second.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
            Assert.Contains("正在保存", failure.Message);
            Assert.False(Directory.Exists(temp.At("second")));
        }
    }

    [Theory]
    [InlineData("write")]
    [InlineData("callback")]
    [InlineData("save")]
    [InlineData("exception")]
    public async Task StopRejectsNewWorkAndWaitsForTheEntireAcceptedCall(string stage)
    {
        using var temp = new TestDirectory();
        var replay = new ControlledStream();
        var recorder = new DiagnosticRecorder(new MemoryStream(), replay, 4096);
        using var paused = new Pause();
        if (stage == "write")
            replay.BeforeWrite = _ => paused.Wait();
        else if (stage == "save")
        {
            Assert.True(recorder.RecordState("initial", Value));
            replay.BeforeRead = paused.Wait;
        }
        else
            recorder.Subscribe((_, _) => paused.Wait());

        var active = Run(() =>
        {
            if (stage == "save")
                recorder.SaveReplay(temp.At("saved"), null);
            else if (stage == "exception")
                Assert.False(recorder.RecordState("too large", Payload(4097, "too large")));
            else
                Assert.True(recorder.RecordDiagnostic("initial", Value));
        });
        await paused.Entered;

        // Publish the Stop thread so the test can distinguish a blocked Stop from one
        // that has not reached the admission gate yet.
        var started = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = Run(() =>
        {
            started.SetResult(Thread.CurrentThread);
            return recorder.Stop();
        });
        var stoppingThread = await started.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        Assert.True(SpinWait.SpinUntil(() => stoppingThread.ThreadState.HasFlag(ThreadState.WaitSleepJoin), TestTimeout));

        Assert.Throws<InvalidOperationException>(() => recorder.RecordState("new", Value));
        Assert.Throws<InvalidOperationException>(() => recorder.RecordDiagnostic("new", Value));
        Assert.Throws<InvalidOperationException>(() => recorder.SaveReplay(temp.At("new"), null));
        Assert.Throws<InvalidOperationException>(() => recorder.Subscribe((_, _) => { }));
        await Pending(stop);
        paused.Unblock();
        await active.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        var summary = await stop.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        if (stage == "exception")
            Assert.Contains("1 次", summary);
        else
            Assert.Null(summary);
        Assert.Equal(summary, recorder.Stop());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedStateReleasesFileLockBeforeItWaitsForDiagnosticLock(bool oversized)
    {
        using var temp = new TestDirectory();
        var replay = new ControlledStream();
        var recorder = new DiagnosticRecorder(new MemoryStream(), replay, 4096);
        using var callback = new Pause();
        recorder.Subscribe((module, _) =>
        {
            if (module == "hold")
                callback.Wait();
        });

        var first = Run(() => recorder.RecordDiagnostic("hold", Value));
        await callback.Entered;
        if (!oversized)
            replay.BeforeWrite = _ =>
            {
                replay.BeforeWrite = null;
                throw new IOException("Injected state error");
            };

        var failing = Run(() => recorder.RecordState("failing", oversized ? Payload(4097, "failing") : Value));
        await Pending(failing);
        Assert.True(await Run(() => recorder.RecordState("independent", Value)).WaitAsync(TestTimeout, TestContext.Current.CancellationToken));
        await Run(() => recorder.SaveReplay(temp.At("before"), null)).WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(["hold", "independent"], Modules(ReadSaved(temp.At("before"))));
        callback.Unblock();

        Assert.True(await first.WaitAsync(TestTimeout, TestContext.Current.CancellationToken));
        Assert.False(await failing.WaitAsync(TestTimeout, TestContext.Current.CancellationToken));
        recorder.SaveReplay(temp.At("after"), null);
        Assert.Equal(["hold", "independent", "Diagnostics"], Modules(ReadSaved(temp.At("after"))));
        Assert.Contains("1 次", recorder.Stop());
    }

    [Fact]
    public async Task FailedExportReleasesTheFileLockBeforeRecordingItsDiagnostic()
    {
        using var temp = new TestDirectory();
        var replay = new ControlledStream();
        var recorder = new DiagnosticRecorder(new MemoryStream(), replay, 4096);
        using var callback = new Pause();
        recorder.Subscribe((module, _) =>
        {
            if (module == "hold")
                callback.Wait();
        });

        var first = Run(() => recorder.RecordDiagnostic("hold", Value));
        await callback.Entered;
        var failedRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        replay.BeforeRead = () =>
        {
            replay.BeforeRead = null;
            failedRead.SetResult();
            throw new IOException("Injected copy failure");
        };

        var saving = Run(() => Assert.Throws<ReplaySaveException>(() => recorder.SaveReplay(temp.At("failed"), null)));
        await failedRead.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        await Pending(saving);
        Assert.True(await Run(() => recorder.RecordState("independent", Value))
            .WaitAsync(TestTimeout, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(temp.At("failed")));
        callback.Unblock();

        Assert.True(await first.WaitAsync(TestTimeout, TestContext.Current.CancellationToken));
        await saving.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        recorder.SaveReplay(temp.At("recovered"), null);
        Assert.Equal(["hold", "independent", "Diagnostics"], Modules(ReadSaved(temp.At("recovered"))));
        Assert.Contains("1 次", recorder.Stop());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsEveryRecursiveEntryOnceInBothKindsOfCallbacks(bool exceptional)
    {
        using var temp = new TestDirectory();
        var log = new MemoryStream();
        var replay = new MemoryStream();
        var recorder = new DiagnosticRecorder(log, replay, 4096);
        var blocked = new List<Exception?>();
        var later = new List<string>();
        recorder.Subscribe((_, _) =>
        {
            Action[] calls =
            [
                () => recorder.RecordDiagnostic("recursive", Value),
                () => recorder.RecordState("recursive", Value),
                () => recorder.SaveReplay(temp.At("recursive"), null)
            ];
            foreach (var call in calls)
            {
                blocked.Add(Record.Exception(call));
                blocked.Add(Record.Exception(() => Indirect(call)));
            }
            recorder.SaveReplay(temp.At("also-recursive"), null);
        });
        recorder.Subscribe((module, _) => later.Add(module));

        var result = exceptional
            ? recorder.RecordState("oversized", Payload(4097, "oversized"))
            : recorder.RecordDiagnostic("A", Value);
        Assert.Equal(!exceptional, result);
        Assert.Equal(6, blocked.Count);
        Assert.All(blocked, error => Assert.IsType<InvalidOperationException>(error));
        var expected = exceptional ? "Diagnostics" : "A";
        Assert.Equal([expected], later);
        Assert.Equal([expected], Modules(ReadFrames(log.ToArray())));
        Assert.Equal([expected], Modules(ReadFrames(replay.ToArray())));
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Path));
        Assert.Contains("诊断回调错误（7 次）", recorder.Stop());

        static void Indirect(Action callback) => callback();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ExecutionContextBlocksDispatchedTasksAndIsRestoredOnTheCallingThread(bool duringCallback, bool throws)
    {
        var recorder = new DiagnosticRecorder(new MemoryStream(), new MemoryStream(), 4096);
        using var callback = new Pause();
        var launch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatched = new TaskCompletionSource<Task<Exception?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.Subscribe((module, _) =>
        {
            if (module != "first")
                return;
            dispatched.SetResult(Task.Run(async () =>
            {
                await launch.Task;
                return Record.Exception(() => recorder.RecordDiagnostic("task", Value));
            }, TestContext.Current.CancellationToken));
            if (duringCallback)
                callback.Wait();
            if (throws)
                throw new ApplicationException("Injected callback error");
        });

        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sameThread = new Pause();
        var submit = Run(() =>
        {
            Assert.True(recorder.RecordDiagnostic("first", Value));
            first.SetResult();
            sameThread.Wait();
            Assert.True(recorder.RecordDiagnostic("second", Value));
        });

        var task = await dispatched.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        if (duringCallback)
            await callback.Entered;
        else
            await first.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        launch.SetResult();
        Assert.IsType<InvalidOperationException>(await task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken));
        callback.Unblock();
        sameThread.Unblock();
        await submit.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        Assert.Contains(throws ? "2 次" : "1 次", recorder.Stop());
    }

    private static Task<T> Run<T>(Func<T> call) => Task.Factory.StartNew(
        call, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static Task Run(Action call) => Run(() =>
    {
        call();
        return true;
    });

    private static async Task Pending(Task task)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
        Assert.False(task.IsCompleted);
    }
}
