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
        var recorder = ReplayRecorder.StartRolling(temp.Path, 100_000_000, session, () => frame,
            new ReplayTestDiagnostics());
        try
        {
            Assert.Throws<ReplaySaveException>(() => recorder.SaveReplay(temp.At("empty"), null));
            recorder.SaveKeyframe([("Driver", new byte[] { 0 }), ("GameInput", Value)]);
            frame = 1;
            var input = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
            recorder.AppendData("GameInput", input);
            recorder.AppendData("GameDataManager", "LNR1"u8);
            recorder.SaveReplay(temp.At("during"), null);
            Assert.Single(ReadSaved(temp.At("during")));
            recorder.AppendData("Driver", [1]);
            recorder.Key();
            frame = 2;
            recorder.AppendData("Driver", [2]);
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
        Assert.Throws<ObjectDisposedException>(() => recorder.AppendData("Driver", []));
        recorder.Stop();
    }

    [Fact]
    public void HistoryStaysInPlaceButOnlyTheCurrentSessionIsExported()
    {
        using var temp = new TestDirectory();
        var old = ReplayRecorder.StartRolling(temp.Path, 100_000_000, Guid.NewGuid(), () => 0,
            new ReplayTestDiagnostics());
        try { old.Key(); }
        finally { old.Stop(); }
        var path = Assert.Single(Directory.GetFiles(temp.Path, "*.lnr"));
        var original = File.ReadAllBytes(path);
        var unrelated = temp.At("part-unrelate.lnr");
        File.WriteAllText(unrelated, "keep");
        ReplayRecorder.StartRolling(temp.Path, 100_000_000, Guid.NewGuid(), () => 0, new ReplayTestDiagnostics()).Stop();
        var session = Guid.NewGuid();
        var fresh = ReplayRecorder.StartRolling(temp.Path, 100_000_000, session, () => 0, new ReplayTestDiagnostics());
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
        Assert.ThrowsAny<IOException>(() => ReplayRecorder.StartRolling(path, 100_000_000, Guid.NewGuid(), () => 0,
            new ReplayTestDiagnostics()));
        Assert.Equal("keep", File.ReadAllText(path));
    }

    [Fact]
    public void AnAppendBeforeTheInitialKeyframeThrows()
    {
        using var temp = new TestDirectory();
        var recorder = ReplayRecorder.StartRolling(temp.Path, 100_000_000, Guid.NewGuid(), () => 0,
            new ReplayTestDiagnostics());
        try
        {
            Assert.Throws<InvalidOperationException>(() => recorder.AppendData("GameInput", Value));
            Assert.Empty(Directory.GetFiles(temp.Path));
        }
        finally { recorder.Stop(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void UnitWriteFailurePropagatesTheOriginalExceptionAndIsNeverRetried(bool atStop, bool atFlush)
    {
        using var temp = new TestDirectory();
        var file = new ControlledStream();
        long frame = 0;
        var recorder = WithStream(temp.Path, file, () => frame);
        recorder.Key("previous");
        frame = 1;
        recorder.AppendData("GameInput", Value);
        recorder.AppendData("Driver", [1]);
        recorder.Key("next");
        frame = 2;
        recorder.AppendData("GameInput", Value);
        recorder.AppendData("Driver", [2]);
        var failure = new IOException("Injected unit write failure");
        var attempts = 0;
        if (atFlush)
            file.BeforeFlush = () => { attempts++; throw failure; };
        else
            file.BeforeWrite = bytes =>
            {
                attempts++;
                file.BeforeWrite = null;
                file.Write(bytes[..^1]);
                throw failure;
            };
        if (atStop)
        {
            file.AfterClose = () => throw new IOException("Injected close failure");
            Assert.Same(failure, Assert.Throws<IOException>(recorder.Stop));
        }
        else
        {
            Assert.Same(failure, Assert.Throws<IOException>(() => recorder.Key("unused")));
            recorder.SaveReplay(temp.At("saved"), null);
            Assert.Equal(["previous", "GameInput", "Driver"], Modules(ReadSaved(temp.At("saved"))));
            recorder.Stop();
        }

        recorder.Stop();
        Assert.Equal(1, attempts);
        Assert.False(file.CanWrite);
    }

    [Fact]
    public void FailedExportCleanupWarnsOnceAndPreservesTheExportFailure()
    {
        using var temp = new TestDirectory();
        var file = new ControlledStream();
        var diagnostics = new ReplayTestDiagnostics();
        var recorder = WithStream(temp.Path, file, log: diagnostics);
        try
        {
            recorder.Key();
            recorder.Key();
            var failure = new IOException("Injected export failure");
            foreach (var folder in new[] { "first", "second" })
            {
                var parent = Directory.CreateDirectory(temp.At(folder));
                file.BeforeRead = () =>
                {
                    var staging = Assert.Single(parent.GetDirectories(".replay-*"));
                    File.WriteAllText(Path.Combine(staging.FullName, "keep"), "Keep the directory nonempty");
                    throw failure;
                };
                var error = Assert.Throws<ReplaySaveException>(() => recorder.SaveReplay(temp.At(folder + "/saved"), null));
                Assert.Same(failure, error.InnerException);
                Assert.Contains("临时目录", Assert.Single(diagnostics.Warnings).Template);
            }

            file.BeforeRead = null;
            recorder.Key();
            recorder.SaveReplay(temp.At("saved"), null);
            Assert.Equal(3, ReadSaved(temp.At("saved")).Length);
        }
        finally { recorder.Stop(); }
    }

    [Fact]
    public void FailedExportCleansUpAndDoesNotInterruptRecording()
    {
        using var temp = new TestDirectory();
        var file = new ControlledStream();
        long frame = 0;
        var recorder = WithStream(temp.Path, file, () => frame);
        var destination = temp.At("saved");
        try
        {
            recorder.SaveKeyframe([("Driver", new byte[] { 0 })]);
            frame = 1;
            recorder.AppendData("GameInput", [0xA1]);
            recorder.AppendData("Driver", [1]);
            recorder.SaveKeyframe([("Driver", new byte[] { 1 })]);
            frame = 2;
            recorder.AppendData("GameInput", [0xA2]);

            file.BeforeRead = () => throw new IOException("Injected read failure");
            Assert.Throws<ReplaySaveException>(() => recorder.SaveReplay(destination, null));
            Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Path));
            file.BeforeRead = null;

            recorder.AppendData("Driver", [2]);
            recorder.SaveKeyframe([("Driver", new byte[] { 2 })]);
            frame = 3;
            recorder.AppendData("Driver", [3]);
            recorder.AppendPluginRestart();
            recorder.SaveReplay(destination, null);

            Assert.Equal(
                [
                    (1L, 0L, RecordKind.Keyframe, "Driver", "00"),
                    (2L, 1L, RecordKind.Input, "GameInput", "A1"),
                    (3L, 1L, RecordKind.FrameEnd, "Driver", "01"),
                    (4L, 1L, RecordKind.Keyframe, "Driver", "01"),
                    (5L, 2L, RecordKind.Input, "GameInput", "A2"),
                    (6L, 2L, RecordKind.FrameEnd, "Driver", "02"),
                    (7L, 2L, RecordKind.Keyframe, "Driver", "02"),
                    (8L, 3L, RecordKind.FrameEnd, "Driver", "03"),
                    (9L, 3L, RecordKind.PluginRestart, "Driver", "")
                ],
                ReadSaved(destination).Select(row =>
                {
                    var (module, data) = Assert.Single(row.Entries);
                    return (row.Sequence, row.Frame, (RecordKind)row.Kind, module, Convert.ToHexString(data));
                }));
        }
        finally { recorder.Stop(); }
    }
}
