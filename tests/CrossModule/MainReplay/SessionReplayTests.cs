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
        NavigationSession.Run(exit.Token, session =>
        {
            ids.Add(session.Id);
            session.StartRecording(directory.FullName);
            session.StartMainLoop(() =>
            {
                if (ids.Count == 1) session.RequestRestart();
                else exit.Cancel();
            });
        });

        Assert.Equal(2, ids.Distinct().Count());
        var parts = directory.GetFiles("*.lnr").OrderBy(file => file.Name).ToArray();
        Assert.Equal(2, parts.Length);
        CheckSession(parts[0].FullName, ids[0]);
        CheckSession(parts[1].FullName, ids[1]);

        static void CheckSession(string path, Guid expected)
        {
            var records = ReplayFile.Read(path);
            Assert.All(records, record => Assert.Equal(expected, record.Session));
            Assert.Equal([0L, 1L], records.Select(record => record.Frame));
            Assert.Equal(new byte[] { 1, 3 }, records.Select(record => record.Kind));
            var end = Assert.Single(records[1].Entries);
            Assert.Equal("Main", end.Module);
            Assert.True(BinaryPrimitives.ReadInt64LittleEndian(end.Data) > 0);
        }
    }

    [Fact]
    public void EachModuleAppendsIndependentlyAndMainCapturesStateAfterFrameFifty()
    {
        long frame = 0;
        var id = Guid.NewGuid();
        var recorder = ReplayRecorder.Start(directory.FullName, id, () => frame);
        var captured = new List<long>();
        var recording = new SessionRecording(recorder, [
            ("GameInput", () => { captured.Add(frame); return new byte[] { (byte)frame }; }),
            ("GameDataManager", () => new byte[] { 0x1e, 0 })
        ]);
        var saved = Path.Combine(directory.FullName, "export");
        try
        {
            Assert.True(recording.SaveKeyframe(0));
            for (frame = 1; frame <= 51; ++frame)
            {
                if (frame == 50)
                {
                    Assert.True(recorder.AppendData("GameInput", [1]));
                    Assert.True(recorder.AppendData("GameDataManager", [2]));
                }
                recording.FinishFrame(frame, 1000 + frame);
            }
            recorder.SaveReplay(saved, null);
        }
        finally { recorder.Stop(); }

        Assert.Equal([0L, 50L], captured);
        var entries = ReplayFile.Read(Path.Combine(saved, "replay.log"));
        Assert.Equal(55, entries.Length);
        Assert.Equal([50L, 50L, 50L, 50L, 51L], entries.TakeLast(5).Select(row => row.Frame));
        Assert.Equal(new byte[] { 2, 2, 3, 1, 3 }, entries.TakeLast(5).Select(row => row.Kind));
        Assert.Equal(["GameInput", "GameDataManager", "Main"],
            entries.Skip(50).Take(3).Select(row => row.Entries.Single().Module));
        Assert.Equal(1050, BinaryPrimitives.ReadInt64LittleEndian(entries[^3].Entries[0].Data));
        Assert.Equal(["Main", "GameInput", "GameDataManager"], entries[^2].Entries.Select(e => e.Module));
        Assert.Equal(50, entries[^2].Entries[1].Data.Single());
    }

    [Fact]
    public void DiskErrorDuringInputTriggersOneReplacementKeyframeAndNoPartialFrame()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Requires mandatory Windows byte-range locks.");
            return;
        }

        long frame = 0;
        var recorder = ReplayRecorder.Start(directory.FullName, Guid.NewGuid(), () => frame);
        var recording = new SessionRecording(recorder, []);
        var saved = Path.Combine(directory.FullName, "saved");
        try
        {
            Assert.True(recording.SaveKeyframe(0));
            frame++;
            Assert.True(recorder.AppendData("GameInput", [1]));
            using (var blocker = Assert.Single(directory.GetFiles("*.lnr"))
                .Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                blocker.Lock(blocker.Length, 4096);
                Assert.False(recorder.AppendData("GameDataManager", [2]));
            }
            recording.FinishFrame(frame, 1001);
            frame++;
            recording.FinishFrame(frame, 1002);
            recorder.SaveReplay(saved, null);
        }
        finally { recorder.Stop(); }

        var rows = ReplayFile.Read(Path.Combine(saved, "replay.log"));
        Assert.Equal([0L, 1L, 2L], rows.Select(row => row.Frame));
        Assert.Equal(new byte[] { 1, 1, 3 }, rows.Select(row => row.Kind));
    }

    public void Dispose() => directory.Delete(recursive: true);
}
