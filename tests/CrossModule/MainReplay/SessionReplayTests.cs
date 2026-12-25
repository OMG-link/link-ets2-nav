using System.Buffers.Binary;
using LinkEts2Nav;
using LinkEts2Nav.Replay;
using Replay.Tests;

namespace Main.Tests;

[Trait("Group", "CrossModule")]
public sealed class SessionReplayTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("main-replay-");

    [Fact]
    public void RestartClosesTheEarlyFrameAndUsesAnIndependentInitialKeyframe()
    {
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ids = new List<Guid>();
        var recorders = new List<ReplayRecorder>();
        NavigationSession.Run(exit.Token, session =>
        {
            ids.Add(session.Id);
            var recorder = session.StartRecorder(directory.FullName, new ReplayTestDiagnostics());
            recorders.Add(recorder);
            session.ConfigureRecording(recorder);
            session.StartMainLoop(() =>
            {
                if (ids.Count == 1) return true;
                exit.Cancel();
                return false;
            });
        });

        Assert.Equal(2, ids.Distinct().Count());
        Assert.NotSame(recorders[0], recorders[1]);
        var parts = directory.GetFiles("*.lnr").OrderBy(file => file.Name).ToArray();
        Assert.Equal(2, parts.Length);
        CheckSession(parts[0].FullName, ids[0], restart: true);
        CheckSession(parts[1].FullName, ids[1], restart: false);

        static void CheckSession(string path, Guid expected, bool restart)
        {
            var records = ReplayFile.Read(path);
            Assert.All(records, record => Assert.Equal(expected, record.Session));
            Assert.Equal(restart ? new long[] { 0, 1, 1 } : [0, 1], records.Select(record => record.Frame));
            Assert.Equal(restart ? new byte[] { 1, 3, 4 } : [1, 3], records.Select(record => record.Kind));
            var end = Assert.Single(records[1].Entries);
            Assert.Equal("Driver", end.Module);
            Assert.True(BinaryPrimitives.ReadInt64LittleEndian(end.Data) > 0);
            if (restart)
            {
                var marker = Assert.Single(records[2].Entries);
                Assert.Equal("Driver", marker.Module);
                Assert.Empty(marker.Data);
            }
        }
    }

    [Fact]
    public void EachModuleAppendsIndependentlyAndDriverCapturesStateAfterFrameFifty()
    {
        long frame = 0;
        var id = Guid.NewGuid();
        var recorder = ReplayRecorder.StartRolling(directory.FullName, 100_000_000, id, () => frame,
            new ReplayTestDiagnostics());
        var captured = new List<long>();
        var recording = new SessionRecording(recorder, [
            ("GameInput", () => { captured.Add(frame); return new byte[] { (byte)frame }; }),
            ("GameDataManager", () => new byte[] { 0x1e, 0 })
        ]);
        var saved = Path.Combine(directory.FullName, "export");
        try
        {
            recording.SaveKeyframe(0);
            for (frame = 1; frame <= 51; ++frame)
            {
                if (frame == 50)
                {
                    recorder.AppendData("GameInput", [1]);
                    recorder.AppendData("GameDataManager", [2]);
                }
                recording.FinishFrame(frame, 1000 + frame, restart: false);
            }
            recorder.SaveReplay(saved, null);
        }
        finally { recorder.Stop(); }

        Assert.Equal([0L, 50L], captured);
        var entries = ReplayFile.Read(Path.Combine(saved, "replay.log"));
        Assert.Equal(55, entries.Length);
        Assert.Equal([50L, 50L, 50L, 50L, 51L], entries.TakeLast(5).Select(row => row.Frame));
        Assert.Equal(new byte[] { 2, 2, 3, 1, 3 }, entries.TakeLast(5).Select(row => row.Kind));
        Assert.Equal(["GameInput", "GameDataManager", "Driver"],
            entries.Skip(50).Take(3).Select(row => row.Entries.Single().Module));
        Assert.Equal(1050, BinaryPrimitives.ReadInt64LittleEndian(entries[^3].Entries[0].Data));
        Assert.Equal(["Driver", "GameInput", "GameDataManager"], entries[^2].Entries.Select(e => e.Module));
        Assert.Equal(50, entries[^2].Entries[1].Data.Single());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void UnitWriteFailureStopsTheSessionWithoutRetryOrRestart(bool atStop, bool restart)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Requires mandatory Windows byte-range locks.");
            return;
        }

        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var captures = new List<long>();
        var frames = new List<long>();
        var sessions = 0;
        FileStream? blocker = null;
        Assert.ThrowsAny<IOException>(() => NavigationSession.Run(exit.Token, session =>
        {
            Assert.Equal(1, ++sessions);
            // Keep the second unit's destination locked through recorder cleanup.
            session.OnStop(() => blocker?.Dispose());
            session.SetReplayFrame(49);
            var recorder = session.StartRecorder(directory.FullName, new ReplayTestDiagnostics());
            session.ConfigureRecording(recorder, ("GameInput", () =>
            {
                captures.Add(session.CurrentFrame());
                return new byte[] { 1 };
            }));
            session.StartMainLoop(() =>
            {
                var frame = session.CurrentFrame();
                frames.Add(frame);
                if (frame == 51)
                {
                    blocker = Assert.Single(directory.GetFiles("*.lnr"))
                        .Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    blocker.Lock(blocker.Length, 4096);
                    if (atStop && !restart) exit.Cancel();
                    return restart;
                }
                return false;
            });
        }));

        Assert.NotNull(blocker);
        Assert.False(blocker.CanRead);
        Assert.Equal(1, sessions);
        Assert.Equal(atStop ? [49L, 50] : new long[] { 49, 50, 100 }, captures);
        Assert.Equal(Enumerable.Range(50, atStop ? 2 : 51).Select(frame => (long)frame), frames);
        var rows = ReplayFile.Read(Assert.Single(directory.GetFiles("*.lnr")).FullName);
        Assert.Equal(new byte[] { 1, 3 }, rows.Select(row => row.Kind));
        Assert.Equal([49L, 50], rows.Select(row => row.Frame));
    }

    public void Dispose() => directory.Delete(recursive: true);
}
