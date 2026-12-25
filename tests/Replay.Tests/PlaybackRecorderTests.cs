using LinkEts2Nav.Replay;
using static Replay.Tests.RecorderTestTools;

namespace Replay.Tests;

public sealed class PlaybackRecorderTests
{
    [Theory]
    [InlineData(32, false)]
    [InlineData(40, true)]
    public void TruncatedHeaderOnlyReportsInformationFromTheCurrentRecord(int bytesRead, bool hasFrame)
    {
        using var temp = new TestDirectory();
        long frame = 77;
        var recorder = ReplayRecorder.StartRolling(temp.At("live"), 100_000_000, Guid.NewGuid(), () => frame,
            new ReplayTestDiagnostics());
        try
        {
            recorder.Key("PreviousModule");
            frame++;
            recorder.AppendData("CurrentModule", Value);
            recorder.AppendData("Driver", Value);
            recorder.SaveReplay(temp.At("saved"), null);
        }
        finally { recorder.Stop(); }

        var path = temp.At(Path.Combine("saved", ReplayRecorder.ReplayFileName));
        var bytes = File.ReadAllBytes(path);
        var firstSize = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4));
        File.WriteAllBytes(path, bytes.AsSpan(0, firstSize + bytesRead));
        var error = Assert.Throws<InvalidDataException>(() => ReplayReader.Read(path).ToArray());
        Assert.IsType<EndOfStreamException>(error.InnerException);
        Assert.Equal(hasFrame, error.Message.Contains("78", StringComparison.Ordinal));
        Assert.DoesNotContain("77", error.Message);
        Assert.DoesNotContain("Module", error.Message);
    }

    [Fact]
    public void SameProducerSubmitsTheSameRecordsInBothModes()
    {
        using var temp = new TestDirectory();
        long frame = 0;
        var live = ReplayRecorder.StartRolling(temp.At("live"), 100_000_000, Guid.NewGuid(), () => frame,
            new ReplayTestDiagnostics());
        var playback = ReplayRecorder.StartBlackHole();
        try
        {
            var liveCalls = SubmitFrames(live);
            var replayCalls = SubmitFrames(playback);
            Assert.Equal(liveCalls, replayCalls);
            Assert.Equal(55, liveCalls.Count);

            var export = temp.At("saved");
            live.SaveReplay(export, null);
            var actual = ReplayReader.Read(Path.Combine(export, ReplayRecorder.ReplayFileName)).ToArray();
            Assert.Equal(liveCalls, actual.Select(row =>
                (row.Frame, row.Kind, Entries(row.Entries.Select(entry => (entry.Key, entry.Value))))));
            Assert.Equal([(0L, RecordKind.Keyframe), (50L, RecordKind.Keyframe)],
                actual.Where(row => row.Kind == RecordKind.Keyframe).Select(row => (row.Frame, row.Kind)));
            Assert.Equal(RecordKind.PluginRestart, actual[^1].Kind);

            var denied = temp.At("denied");
            var empty = ReplayRecorder.StartRolling(temp.At("empty"), 100_000_000, Guid.NewGuid(), () => frame,
                new ReplayTestDiagnostics());
            try
            {
                var noRecords = Assert.Throws<ReplaySaveException>(() => empty.SaveReplay(denied, null));
                Assert.Equal(noRecords.Message,
                    Assert.Throws<ReplaySaveException>(() => playback.SaveReplay(denied, null)).Message);
            }
            finally { empty.Stop(); }
            Assert.False(Path.Exists(denied));
        }
        finally
        {
            playback.Stop();
            live.Stop();
        }

        List<(long Frame, RecordKind Kind, string Payload)> SubmitFrames(ReplayRecorder recorder)
        {
            var calls = new List<(long, RecordKind, string)>();
            frame = 0;
            Keyframe();
            for (frame = 1; frame <= 51; frame++)
            {
                if (frame == 50)
                    Data("GameInput", Value, RecordKind.Input);
                Data("Driver", [(byte)frame], RecordKind.FrameEnd);
                if (frame == 50)
                    Keyframe();
                if (frame == 51)
                {
                    calls.Add((frame, RecordKind.PluginRestart, Entries([("Driver", ReadOnlyMemory<byte>.Empty)])));
                    recorder.AppendPluginRestart();
                }
            }
            return calls;

            void Keyframe()
            {
                (string, ReadOnlyMemory<byte>)[] states = [("Driver", new byte[] { (byte)frame }), ("GameInput", Value)];
                calls.Add((frame, RecordKind.Keyframe, Entries(states)));
                recorder.SaveKeyframe(states);
            }

            void Data(string module, byte[] data, RecordKind kind)
            {
                calls.Add((frame, kind, Entries([(module, data)])));
                recorder.AppendData(module, data);
            }
        }

        static string Entries(IEnumerable<(string Module, ReadOnlyMemory<byte> Data)> entries) =>
            string.Join(",", entries.Select(entry => $"{entry.Module}={Convert.ToHexString(entry.Data.Span)}"));
    }

    [Fact]
    public void PlaybackSkipsRecordConstructionAndAcceptsUnorderedAndOversizedSubmissionsUntilStopped()
    {
        using var temp = new TestDirectory();
        var playback = ReplayRecorder.StartBlackHole();
        try
        {
            playback.AppendData("GameInput", Value);
            playback.AppendPluginRestart();
            playback.AppendData("GameInput", new byte[ReplayUnits.MaximumUnitBytes + 1]);
            playback.AppendData(null!, []);
            playback.SaveKeyframe(null!);
        }
        finally { playback.Stop(); }

        playback.Stop();
        Assert.Throws<ObjectDisposedException>(() => playback.SaveKeyframe(null!));
        Assert.Throws<ObjectDisposedException>(() => playback.AppendData(null!, []));
        Assert.Throws<ObjectDisposedException>(playback.AppendPluginRestart);
        Assert.Throws<ObjectDisposedException>(() => playback.SaveReplay(temp.At("denied"), null));
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Path));
    }

    [Fact]
    public void InterleavingPlaybackDoesNotChangeLiveRotationOrTheNextSession()
    {
        using var temp = new TestDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var baseline = RunLive(temp.At("baseline"), interleave: false);
        var interleaved = RunLive(temp.At("interleaved"), interleave: true);
        Assert.Equal(baseline.Files, interleaved.Files);
        Assert.Equal(baseline.FirstExport, interleaved.FirstExport);
        Assert.Equal(baseline.NextExport, interleaved.NextExport);
        Assert.Equal(["part-00000003.lnr"], interleaved.Files);
        Assert.True(ReplayFile.Read(interleaved.FirstExport)[0].Sequence > 1);
        Assert.DoesNotContain("part-00000000.lnr", interleaved.Files);

        (string[] Files, byte[] FirstExport, byte[] NextExport) RunLive(string path, bool interleave)
        {
            long frame = 0;
            var recorder = ReplayRecorder.StartRolling(path, 1500, first, () => frame, new ReplayTestDiagnostics());
            var playback = interleave ? ReplayRecorder.StartBlackHole() : null;
            var firstCopy = Path.Combine(path, "first");
            try
            {
                var state = new byte[2_000_000];
                for (frame = 0; frame < 25; frame++)
                {
                    state[0] = (byte)frame;
                    recorder.SaveKeyframe([("Driver", state)]);
                    recorder.AppendData("Driver", [state[0]]);
                    if (frame < 15)
                    {
                        playback?.AppendData("Driver", Value);
                        playback?.SaveKeyframe([("Driver", state)]);
                    }
                    if (frame == 15 && playback is not null)
                    {
                        playback.Stop();
                        playback.Stop();
                        Assert.Throws<ObjectDisposedException>(() => playback.AppendData("Driver", []));
                    }
                }
                recorder.SaveReplay(firstCopy, null);
            }
            finally
            {
                playback?.Stop();
                recorder.Stop();
            }

            var next = ReplayRecorder.StartRolling(path, 1500, second, () => 0, new ReplayTestDiagnostics());
            var nextCopy = Path.Combine(path, "next");
            try
            {
                next.Key();
                next.SaveReplay(nextCopy, null);
            }
            finally { next.Stop(); }

            var files = Directory.EnumerateFiles(path, "*.lnr").Select(file => Path.GetFileName(file)!).Order().ToArray();
            return (files, File.ReadAllBytes(Path.Combine(firstCopy, ReplayRecorder.ReplayFileName)),
                File.ReadAllBytes(Path.Combine(nextCopy, ReplayRecorder.ReplayFileName)));
        }
    }
}
