using LinkEts2Nav.Replay;
using static Replay.Tests.RecorderTestTools;

namespace Replay.Tests;

public sealed class ReplayRecorderTests
{
    [Fact]
    public void BinaryInputsAreCommittedOnlyByTheMatchingEndAndSnapshotsAreIndependent()
    {
        using var temp = new TestDirectory();
        long frame = 0;
        var session = Guid.NewGuid();
        var recorder = ReplayRecorder.Start(temp.Path, session, () => frame);
        try
        {
            Assert.Throws<ReplaySaveException>(() => recorder.SaveReplay(temp.At("empty"), null));
            recorder.SaveKeyframe([("Main", new byte[] { 0 }), ("GameInput", Value)]);
            frame = 1;
            var input = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
            recorder.AppendData("GameInput", input);
            recorder.AppendData("GameDataManager", "LNR1"u8);
            recorder.SaveReplay(temp.At("during"), null);
            Assert.Single(ReadSaved(temp.At("during")));
            recorder.AppendData("Main", [1]);
            recorder.Key();
            frame = 2;
            recorder.AppendData("Main", [2]);
            recorder.SaveReplay(temp.At("saved"), null);
            var saved = ReadSaved(temp.At("saved"));
            Assert.Equal([0L, 1L, 1L, 1L, 1L, 2L], saved.Select(row => row.Frame));
            Assert.Equal([1L, 2L, 3L, 4L, 5L, 6L], saved.Select(row => row.Sequence));
            Assert.Equal(new byte[] { 1, 2, 2, 3, 1, 3 }, saved.Select(row => row.Kind));
            Assert.All(saved, row => Assert.Equal(session, row.Session));
            Assert.Equal(Value, saved[0].Entries[1].Data);
            Assert.Equal(input, saved[1].Entries.Single().Data);
            Assert.Equal("GameDataManager", saved[2].Entries.Single().Module);
            Assert.Equal("LNR1"u8.ToArray(), saved[2].Entries.Single().Data);
            Assert.False(File.Exists(Path.Combine(temp.At("saved"), "comment.txt")));
            Assert.Single(ReadSaved(temp.At("during")));
        }
        finally { recorder.Stop(); }
        Assert.Throws<ObjectDisposedException>(() => recorder.Key());
        Assert.Throws<ObjectDisposedException>(() => recorder.AppendData("Main", []));
        recorder.Stop();
    }

    [Fact]
    public void HistoryStaysInPlaceButOnlyTheCurrentSessionIsExported()
    {
        using var temp = new TestDirectory();
        var old = ReplayRecorder.Start(temp.Path, Guid.NewGuid(), () => 0);
        try { old.Key(); }
        finally { old.Stop(); }
        var path = Assert.Single(Directory.GetFiles(temp.Path, "*.lnr"));
        var original = File.ReadAllBytes(path);
        var unrelated = temp.At("part-unrelate.lnr");
        File.WriteAllText(unrelated, "keep");
        ReplayRecorder.Start(temp.Path, Guid.NewGuid(), () => 0).Stop();
        var session = Guid.NewGuid();
        var fresh = ReplayRecorder.Start(temp.Path, session, () => 0);
        try
        {
            Assert.Throws<ReplaySaveException>(() => fresh.SaveReplay(temp.At("empty"), null));
            fresh.Key();
            fresh.SaveReplay(temp.At("saved"), null);
        }
        finally { fresh.Stop(); }
        var row = Assert.Single(ReadSaved(temp.At("saved")));
        Assert.Equal(session, row.Session);
        Assert.Equal(1, row.Sequence);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.True(File.Exists(temp.At("part-00000001.lnr")));
        Assert.False(Directory.Exists(temp.At("previous")));
        Assert.Equal("keep", File.ReadAllText(unrelated));
    }

    [Fact]
    public void FailureToCreateTheDirectoryFailsStartup()
    {
        using var temp = new TestDirectory();
        var path = temp.At("obstacle");
        File.WriteAllText(path, "keep");
        Assert.ThrowsAny<IOException>(() => ReplayRecorder.Start(path, Guid.NewGuid(), () => 0));
        Assert.Equal("keep", File.ReadAllText(path));
    }

    [Fact]
    public void AnAppendBeforeTheInitialKeyframeThrows()
    {
        using var temp = new TestDirectory();
        var recorder = ReplayRecorder.Start(temp.Path, Guid.NewGuid(), () => 0);
        try
        {
            Assert.Throws<InvalidOperationException>(() => recorder.AppendData("GameInput", Value));
            Assert.Empty(Directory.GetFiles(temp.Path));
        }
        finally { recorder.Stop(); }
    }

    [Theory]
    [InlineData("input")]
    [InlineData("end")]
    [InlineData("keyframe")]
    [InlineData("flush")]
    public void WriteFailurePropagatesTheOriginalExceptionAndLeavesOnlyCompleteRecordsForExport(string operation)
    {
        using var temp = new TestDirectory();
        var file = new ControlledStream();
        long frame = 0;
        var recorder = WithStream(temp.Path, file, () => frame);
        recorder.Key();
        frame = 1;
        recorder.AppendData("GameInput", Value);
        if (operation == "keyframe") recorder.AppendData("Main", [1]);
        var failure = new IOException($"Injected {operation} failure");
        if (operation == "flush")
            file.BeforeFlush = () => throw failure;
        else
            file.BeforeWrite = bytes =>
            {
                file.BeforeWrite = null;
                file.Write(bytes[..^1]);
                throw failure;
            };
        try
        {
            var error = Assert.Throws<IOException>(() =>
            {
                if (operation == "keyframe") recorder.Key("incomplete");
                else if (operation == "end") recorder.AppendData("Main", [1]);
                else recorder.AppendData("GameDataManager", Value);
            });
            Assert.Same(failure, error);
            recorder.SaveReplay(temp.At("saved"), null);
            Assert.Equal(operation == "keyframe" ? 3 : 1, ReadSaved(temp.At("saved")).Length);
        }
        finally { recorder.Stop(); }
    }

    [Fact]
    public void FailedExportCleansUpAndDoesNotInterruptRecording()
    {
        using var temp = new TestDirectory();
        var file = new ControlledStream();
        var recorder = WithStream(temp.Path, file);
        recorder.Key();
        file.BeforeRead = () => throw new IOException("Injected read failure");
        Assert.Throws<ReplaySaveException>(() => recorder.SaveReplay(temp.At("saved"), null));
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Path));
        file.BeforeRead = null;
        recorder.Key("other");
        recorder.SaveReplay(temp.At("saved"), null);
        Assert.Equal(2, ReadSaved(temp.At("saved")).Length);
        recorder.Stop();
    }
}
