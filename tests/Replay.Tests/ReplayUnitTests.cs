using LinkEts2Nav.Replay;
using static Replay.Tests.RecorderTestTools;

namespace Replay.Tests;

public sealed class ReplayUnitTests
{
    [Fact]
    public void FlushSnapshotsTheSubmittedBytesAndFrameAndLeavesTheNextKeyframeBuffered()
    {
        using var temp = new TestDirectory();
        var frame = 0L;
        var recorder = ReplayRecorder.StartRolling(temp.Path, 1_000_000, Guid.NewGuid(), () => frame,
            new ReplayTestDiagnostics());
        var state = new byte[] { 4 };
        var input = new byte[] { 9 };
        var rows = new (string, ReadOnlyMemory<byte>)[] { ("GameInput", state) };
        try
        {
            recorder.SaveKeyframe(rows);
            state[0] = 5;
            rows[0] = ("Other", new byte[] { 6 });
            frame = 1;
            recorder.AppendData("GameInput", input);
            input[0] = 10;
            recorder.AppendData("Driver", [7]);
            Assert.Empty(Directory.EnumerateFiles(temp.Path));
            frame = 50;
            recorder.Key("next");
            var part = Assert.Single(Directory.EnumerateFiles(temp.Path, "*.lnr"));
            var committed = ReadOpenPart(part);
            Assert.Equal([0L, 1, 1], committed.Select(row => row.Frame));
            Assert.Equal(4, committed[0].Entries.Single().Data[0]);
            Assert.Equal(9, committed[1].Entries.Single().Data[0]);

            frame++;
            recorder.AppendData("GameInput", [11]);
            recorder.SaveReplay(temp.At("saved"), null);
            Assert.Equal([0L, 1, 1, 50], ReadSaved(temp.At("saved")).Select(record => record.Frame));
            Assert.Equal(3, ReadOpenPart(part).Length);
        }
        finally { recorder.Stop(); }
        recorder.Stop();
        var finished = ReplayFile.Read(Assert.Single(Directory.EnumerateFiles(temp.Path, "*.lnr")));
        Assert.Equal([0L, 1, 1, 50], finished.Select(row => row.Frame));
        Assert.Equal([1L, 2, 3, 4], finished.Select(row => row.Sequence));
    }

    private static ReplayFile[] ReadOpenPart(string path)
    {
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        source.CopyTo(copy);
        return ReplayFile.Read(copy.ToArray());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void StopWritesTheFinalUnitExactlyOnce(bool completeFrame, bool restart)
    {
        using var temp = new TestDirectory();
        long frame = 0;
        var recorder = ReplayRecorder.StartRolling(temp.Path, 1_000_000, Guid.NewGuid(), () => frame,
            new ReplayTestDiagnostics());
        recorder.Key();
        frame++;
        recorder.AppendData("GameInput", [1]);
        if (completeFrame)
            recorder.AppendData("Driver", [2]);
        if (restart)
            recorder.AppendPluginRestart();

        Assert.Empty(Directory.EnumerateFiles(temp.Path));
        recorder.Stop();
        recorder.Stop();
        var rows = ReplayReader.Read(Assert.Single(Directory.EnumerateFiles(temp.Path))).Select(row => row.Kind);
        Assert.Equal(restart ? [RecordKind.Keyframe, RecordKind.Input, RecordKind.FrameEnd, RecordKind.PluginRestart]
            : completeFrame ? [RecordKind.Keyframe, RecordKind.Input, RecordKind.FrameEnd] : new[] { RecordKind.Keyframe }, rows);
    }

    [Fact]
    public void AUnitCanEndAtFrameFiftyButRequiresAKeyframeBeforeAnotherFrame()
    {
        using var temp = new TestDirectory();
        long frame = 0;
        var recorder = ReplayRecorder.StartRolling(temp.Path, 1_000_000, Guid.NewGuid(), () => frame,
            new ReplayTestDiagnostics());
        try
        {
            recorder.Key();
            for (frame = 1; frame <= 50; frame++)
                recorder.AppendData("Driver", []);
            Assert.Throws<InvalidOperationException>(() => recorder.AppendData("GameInput", []));
            Assert.Throws<InvalidOperationException>(() => recorder.AppendData("Driver", []));
            frame = 50;
            recorder.Key();
            frame++;
            recorder.AppendData("Driver", []);
        }
        finally { recorder.Stop(); }
        var records = ReplayReader.Read(Assert.Single(Directory.EnumerateFiles(temp.Path))).ToArray();
        Assert.Equal(53, records.Length);
        Assert.Equal((51L, RecordKind.FrameEnd), (records[^1].Frame, records[^1].Kind));
    }
}
