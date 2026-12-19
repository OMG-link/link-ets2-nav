using LinkEts2Nav.Replay;
using Xunit;
using static Replay.Tests.RecorderTestTools;

namespace Replay.Tests;

public sealed class ReplayRecorderTests
{
    [Fact]
    public void EachSessionStartsEmptyAndKeepsThePreviousNonemptyRing()
    {
        using var temp = new TestDirectory();
        var ring = temp.At(ReplayRecorder.RingFileName);
        byte[]? previous = null;
        for (var round = 0; round < 3; round++)
        {
            var id = Guid.NewGuid();
            var frame = 0L;
            var recorder = ReplayRecorder.Start(temp.Path, id, () => frame);
            var destination = temp.At($"saved-{round}");
            try
            {
                Assert.Equal(0, new FileInfo(ring).Length);
                if (previous is null) Assert.False(File.Exists(ring + ".bak"));
                else Assert.Equal(previous, File.ReadAllBytes(ring + ".bak"));

                Assert.Throws<ReplaySaveException>(() => recorder.SaveReplay(destination, null));
                Assert.True(recorder.RecordState("GameInput", Value));
                frame = 42;
                Assert.True(recorder.RecordState("Main", Value));
                recorder.SaveReplay(destination, null);
                var saved = ReadSaved(destination);
                Assert.Equal(["GameInput", "Main"], Modules(saved));
                Assert.Equal([1L, 2L], Sequences(saved));
                Assert.Equal([0L, 42L], saved.Select(row => row.GetProperty("frame").GetInt64()));
                Assert.All(saved, row => Assert.Equal(id, row.GetProperty("sessionId").GetGuid()));
            }
            finally { recorder.Stop(); }
            Assert.Throws<ObjectDisposedException>(() => recorder.RecordState("old", Value));
            previous = File.ReadAllBytes(ring);
        }
        Assert.Empty(Directory.EnumerateFiles(temp.Path, "*.log"));
    }

    [Fact]
    public void EmptyAndMissingFilesLeaveTheBackupAlone()
    {
        using var temp = new TestDirectory();
        var ring = temp.At(ReplayRecorder.RingFileName);
        File.WriteAllText(ring + ".bak", "previous ring");
        ReplayRecorder.Start(temp.Path, Guid.NewGuid(), () => 0).Stop();
        ReplayRecorder.Start(temp.Path, Guid.NewGuid(), () => 0).Stop();
        Assert.Equal("previous ring", File.ReadAllText(ring + ".bak"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedStartPreservesPreviousDataAndAllowsANewSession(bool failBackup)
    {
        using var temp = new TestDirectory();
        var ring = temp.At(ReplayRecorder.RingFileName);
        var obstacle = failBackup ? ring + ".bak" : ring;
        var previous = failBackup ? ring : ring + ".bak";
        File.WriteAllText(previous, "previous ring");
        Directory.CreateDirectory(obstacle);
        var disabled = ReplayRecorder.Start(temp.Path, Guid.NewGuid(), () => 0);
        Assert.False(disabled.RecordState("Main", Value));
        Assert.Throws<ReplaySaveException>(() => disabled.SaveReplay(temp.At("saved"), null));
        disabled.Stop();
        Assert.Equal("previous ring", File.ReadAllText(previous));
        Directory.Delete(obstacle);
        var restarted = ReplayRecorder.Start(temp.Path, Guid.NewGuid(), () => 0);
        try { Assert.True(restarted.RecordState("Main", Value)); }
        finally { restarted.Stop(); }
        Assert.Equal("previous ring", File.ReadAllText(ring + ".bak"));
    }

    [Theory]
    [InlineData("write")]
    [InlineData("clear")]
    [InlineData("flush")]
    [InlineData("export")]
    public void FileFailureIsReportedToCallerAndLaterOperationsSucceed(string operation)
    {
        using var temp = new TestDirectory();
        var file = new ControlledStream();
        var recorder = new ReplayRecorder(file, 1024);
        var saved = temp.At("saved");
        Assert.True(recorder.RecordState("A", Payload(512, "A")));
        if (operation == "export")
        {
            file.BeforeRead = () => throw new IOException("Injected read failure");
            Assert.Throws<ReplaySaveException>(() => recorder.SaveReplay(saved, null));
            Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Path));
            file.BeforeRead = null;
        }
        else
        {
            if (operation == "flush")
                file.BeforeFlush = () => throw new IOException("Injected flush failure");
            else
                file.BeforeWrite = _ => throw new IOException("Injected write failure");
            Assert.False(recorder.RecordState("B", operation == "clear" ? Payload(600, "B") : Value));
            file.BeforeWrite = null;
            file.BeforeFlush = null;
        }
        Assert.True(recorder.RecordState("C", Value));
        recorder.SaveReplay(saved, null);
        Assert.Equal(operation == "clear" ? ["C"] : new[] { "A", "C" }, Modules(ReadSaved(saved)));
        recorder.Stop();
    }
}
