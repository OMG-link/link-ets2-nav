using LinkEts2Nav.Replay;
using Xunit;
using static Replay.Tests.RecorderTestTools;

namespace Replay.Tests;

public sealed class RecorderConcurrencyTests
{
    [Fact]
    public async Task SaveReservesItsSlotBeforeWaitingAndCopiesWithTheFileLockHeld()
    {
        using var temp = new TestDirectory();
        var replay = new ControlledStream();
        var recorder = WithStream(temp.Path, replay);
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

        recorder.Key("initial");
        var initial = Run(() => recorder.Key("buffered"));
        await write.Entered;
        const string comment = "中文备注\r\n 第二行 ";
        var first = Run(() => recorder.SaveReplay(temp.At("first"), comment));
        await Pending(first);
        await RejectSecondSave();
        write.Unblock();

        await read.Entered;
        await RejectSecondSave();
        var state = Run(() => recorder.Key("state"));
        await Pending(state);
        Assert.False(Directory.Exists(temp.At("first")));
        read.Unblock();

        await first.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        await initial.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        await state.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(["initial", "buffered"], Modules(ReadSaved(temp.At("first"))));
        Assert.Equal(comment, File.ReadAllText(Path.Combine(temp.At("first"), ReplayRecorder.CommentFileName)));
        Assert.Throws<ReplaySaveException>(() => recorder.SaveReplay(temp.At("first"), "replace"));
        Assert.Equal(["initial", "buffered"], Modules(ReadSaved(temp.At("first"))));
        recorder.Key("retry");
        recorder.SaveReplay(temp.At("retried"), new string('备', 4000));
        Assert.Equal(4, ReadSaved(temp.At("retried")).Length);
        Assert.Throws<ReplaySaveException>(() => recorder.SaveReplay(temp.At("long"), new string('备', 4001)));
        Assert.False(Directory.Exists(temp.At("long")));
        recorder.Stop();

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
    [InlineData("save")]
    public async Task StopRejectsNewWorkAndWaitsForTheEntireAcceptedCall(string stage)
    {
        using var temp = new TestDirectory();
        var replay = new ControlledStream();
        var recorder = WithStream(temp.Path, replay);
        using var paused = new Pause();
        recorder.Key("initial");
        if (stage == "write")
        {
            replay.BeforeWrite = _ =>
            {
                replay.BeforeWrite = null;
                paused.Wait();
            };
        }
        else
        {
            recorder.Key("buffered");
            replay.BeforeRead = paused.Wait;
        }

        var active = Run(() =>
        {
            if (stage == "save")
                recorder.SaveReplay(temp.At("saved"), null);
            else
                recorder.Key("buffered");
        });
        await paused.Entered;

        // Publish the Stop thread so the test can distinguish a blocked Stop from one
        // that has not reached the admission gate yet.
        var started = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = Run(() =>
        {
            started.SetResult(Thread.CurrentThread);
            recorder.Stop();
        });
        var stoppingThread = await started.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        Assert.True(SpinWait.SpinUntil(() => stoppingThread.ThreadState.HasFlag(ThreadState.WaitSleepJoin), TestTimeout));

        Assert.Throws<ObjectDisposedException>(() => recorder.AppendData("new", Value));
        Assert.Throws<ObjectDisposedException>(() => recorder.SaveReplay(temp.At("new"), null));
        await Pending(stop);
        paused.Unblock();
        await active.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        await stop.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        recorder.Stop();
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
