using System.Buffers.Binary;
using System.Collections.Concurrent;
using GameDataManager.Tests;
using LinkEts2Nav;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Input;
using LinkEts2Nav.Map;
using LinkEts2Nav.Replay;
using LinkEts2Nav.Tests;
using Gdm = LinkEts2Nav.Map.GameDataManager;

namespace Main.Tests;

public sealed class GdmReplayTests
{
    [Fact]
    public void RecordedSectorBatchesAppearAtTheirFrameEndsDuringReplay()
    {
        using var fixture = new MapFixture();
        var maps = new MapProvider(fixture.Source(fixture.CreateMap("frames")));
        var replayPath = Path.Combine(fixture.Directory.FullName, "export");
        var diagnosticsDirectory = Path.Combine(fixture.Directory.FullName, "diagnostics");
        var cleanup = new Stack<Action>();
        var errors = new ConcurrentQueue<Exception>();
        long frame = 0;
        var diagnostics = DiagnosticLog.Start(diagnosticsDirectory, Guid.NewGuid(), () => frame, DiagnosticLevel.Error);
        cleanup.Push(diagnostics.Stop);
        var recorder = ReplayRecorder.Start(fixture.Directory.FullName, Guid.NewGuid(), () => frame);
        cleanup.Push(recorder.Stop);
        try
        {
            var live = Gdm.Start(TestContext.Current.CancellationToken, errors.Enqueue, cleanup.Push, recorder, diagnostics, maps);
            var requests = (ISectorLoadRequester)live;
            var recording = new SessionRecording(recorder, [(Gdm.ModuleName, live.CaptureKeyframe)]);
            recording.SaveKeyframe(0);
            for (frame = 1; frame <= 52; frame++)
            {
                if (frame == 50) Load(0);
                if (frame == 52) Load(1);
                live.SynchronizeFrame();
                recording.FinishFrame(frame, frame + 1000);
            }
            Assert.Empty(errors);
            recorder.SaveReplay(replayPath, null);

            void Load(int x)
            {
                var ready = false;
                ((ISectorLoadCallbackRegistry)live).RegisterSectorLoaded(x, 0, () => ready = true);
                requests.RequestSector(x, 0);
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    live.SynchronizeFrame();
                    return ready || !errors.IsEmpty;
                }, TimeSpan.FromSeconds(10)));
            }

            var records = ReplayReader.Read(Path.Combine(replayPath, "replay.log")).ToArray();
            var keys = records.Where(record => record.Kind == RecordKind.Keyframe).ToArray();
            Assert.Equal([0L, 50L], keys.Select(record => record.Frame));
            Assert.Equal([0, 1], keys.Select(record => Count(record.Entries[Gdm.ModuleName])));
            var inputs = records.Where(record => record.Kind == RecordKind.Input && record.Entries.ContainsKey(Gdm.ModuleName)).ToArray();
            Assert.Equal([50L, 52L], inputs.Select(record => record.Frame));
            Assert.All(inputs, record => Assert.Equal(1, Count(record.Entries[Gdm.ModuleName])));

            var replayRecorder = ReplayRecorder.StartReplay();
            cleanup.Push(replayRecorder.Stop);
            var fromStart = Gdm.StartReplay(cleanup.Push, replayRecorder, diagnostics, maps);
            fromStart.RestoreReplayKeyframe(keys[0].Entries[Gdm.ModuleName]);
            Assert.Equal(0, Count(fromStart.CaptureKeyframe()));

            var replay = Gdm.StartReplay(cleanup.Push, replayRecorder, diagnostics, maps);
            frame = 50;
            replay.RestoreReplayKeyframe(keys[1].Entries[Gdm.ModuleName]);
            Assert.Equal(KeyframeCheckResult.Matched, replay.CheckReplayKeyframe(keys[1].Entries[Gdm.ModuleName]));
            Assert.Equal(KeyframeCheckResult.RequiresGlobalRestore, replay.CheckReplayKeyframe(keys[0].Entries[Gdm.ModuleName]));
            var called = 0;
            ((ISectorLoadCallbackRegistry)replay).RegisterSectorLoaded(1, 0, () => called++);

            frame = 51;
            replay.SynchronizeFrame();
            Assert.Equal(0, called);
            replay.AcceptReplayInput(inputs[1].Entries[Gdm.ModuleName]);
            Assert.Equal(1, Count(replay.CaptureKeyframe()));
            Assert.Equal(0, called);

            frame = 52;
            replay.SynchronizeFrame();
            Assert.Equal(2, Count(replay.CaptureKeyframe()));
            Assert.Equal(1, called);
        }
        finally
        {
            while (cleanup.TryPop(out var stop)) stop();
        }
        var warning = Assert.Single(Directory.EnumerateFiles(diagnosticsDirectory, "*.log")
            .SelectMany(File.ReadLines), line => line.Contains("[WRN]"));
        Assert.Contains("[50] [GameDataManager]", warning);
    }

    [Fact]
    public void ReplayKeepsTheFirstPublishedSourceButAnUnavailableKeyframeCannotSupplyIt()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Game input is available on Windows.");
            return;
        }
        using var fixture = new MapFixture();
        var archive = fixture.CreateMap("published");
        var cleanup = new Stack<Action>();
        var recorder = ReplayRecorder.StartReplay();
        cleanup.Push(recorder.Stop);
        var diagnostics = DiagnosticLog.Start(null, Guid.NewGuid(), () => 0, DiagnosticLevel.Error);
        cleanup.Push(diagnostics.Stop);
        try
        {
            var input = GameInputSession.StartReplay(cleanup.Push, recorder, diagnostics);
            var replay = Gdm.StartReplay(cleanup.Push, recorder, diagnostics, input);
            input.RestoreReplayKeyframe(0, input.CaptureKeyframe());
            byte[] empty = [0, 0, 0, 0];
            byte[] firstSector = [1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
            replay.RestoreReplayKeyframe(empty);

            var log = new[]
            {
                $"[fs] device {archive} mounted to scs pool.",
                "[ufs] scs pool: 1 packs",
                $"Map '{MapFixture.MapPath}' loading started",
                $"Loading external map sectors from: {MapFixture.ExtraPath}",
                "Map loaded"
            };

            input.AcceptReplayInput(GameReplayData.EncodeFrame(
                [new(GamePipeInputKind.Connected), new(GamePipeInputKind.Message, GameSample.Full())],
                log.Select(line => new GameLogInput(GameLogInputKind.NewLine, line)).ToArray()));
            Assert.Null(input.GetOfficialMapSource());
            Assert.Throws<InvalidOperationException>(() => replay.AcceptReplayInput(firstSector));
            using var saves = input.SubscribeSaveLoads();
            using var reconnects = input.SubscribeReconnects();
            Assert.False(NavigationSession.RunGameFrame(input, saves, reconnects, replay.SynchronizeFrame));
            Assert.Equal(archive, Assert.Single(input.GetOfficialMapSource()!.Value.OfficialArchivePaths));
            replay.AcceptReplayInput(firstSector);
            Assert.Equal(0, Count(replay.CaptureKeyframe()));
            Assert.False(NavigationSession.RunGameFrame(input, saves, reconnects, replay.SynchronizeFrame));
            Assert.Equal(1, Count(replay.CaptureKeyframe()));

            var available = input.CaptureKeyframe();
            var restoredInput = GameInputSession.StartReplay(cleanup.Push, recorder, diagnostics);
            var restoredReplay = Gdm.StartReplay(cleanup.Push, recorder, diagnostics, restoredInput);
            restoredInput.RestoreReplayKeyframe(2, available);
            restoredReplay.RestoreReplayKeyframe(firstSector);
            Assert.Equal(KeyframeCheckResult.Matched, restoredReplay.CheckReplayKeyframe(firstSector));

            input.AcceptReplayInput(GameReplayData.EncodeFrame([new(GamePipeInputKind.Disconnected)], []));
            Assert.False(NavigationSession.RunGameFrame(input, saves, reconnects,
                () => throw new InvalidOperationException("A disconnected frame ran its map synchronization.")));
            Assert.Null(input.GetOfficialMapSource());
            Assert.Equal(KeyframeCheckResult.Matched, replay.CheckReplayKeyframe(firstSector));

            var disconnected = input.CaptureKeyframe();
            var fromDisconnect = GameInputSession.StartReplay(cleanup.Push, recorder, diagnostics);
            var mapFromDisconnect = Gdm.StartReplay(cleanup.Push, recorder, diagnostics, fromDisconnect);
            fromDisconnect.RestoreReplayKeyframe(3, disconnected);
            Assert.Contains("(0, 0)", Assert.Throws<InvalidOperationException>(() =>
                mapFromDisconnect.RestoreReplayKeyframe(firstSector)).Message);
            Assert.Equal(0, Count(mapFromDisconnect.CaptureKeyframe()));
        }
        finally
        {
            while (cleanup.TryPop(out var stop)) stop();
        }
    }

    private static int Count(ReadOnlyMemory<byte> data) => BinaryPrimitives.ReadInt32LittleEndian(data.Span);

    private sealed class MapProvider((string, IReadOnlyList<string>, IReadOnlyList<string>) source) : IOfficialMapSourceProvider
    {
        public (string MapPath, IReadOnlyList<string> ExtraSectorSources, IReadOnlyList<string> OfficialArchivePaths)?
            GetOfficialMapSource() => source;
    }
}
