using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Versioning;
using GameDataManager.Tests;
using LinkEts2Nav;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Input;
using LinkEts2Nav.Map;
using LinkEts2Nav.Replay;
using Replay.Tests;
using LinkEts2Nav.Tests;
using Gdm = LinkEts2Nav.Map.GameDataManager;
using ReplayRow = (long Frame, LinkEts2Nav.Replay.RecordKind Kind,
    System.Collections.Generic.IReadOnlyDictionary<string, System.ReadOnlyMemory<byte>> Entries);

namespace Main.Tests;

[SupportedOSPlatform("windows")]
public sealed class GdmReplayTests
{
    [Theory]
    [InlineData(null, false, false, false)]
    [InlineData(50L, false, false, false)]
    [InlineData(null, true, false, false)]
    [InlineData(null, false, true, false)]
    [InlineData(null, false, false, true)]
    [InlineData(null, true, true, false)]
    public void PlaybackMatchesRecordingAfterTheCheckpoint(long? start, bool speed, bool missing, bool extra)
    {
        using var recording = new Recording();
        var rows = recording.Rows;
        var path = speed || missing || extra ? recording.WriteVariant(Change) : recording.Path;
        var rebuilt = speed || missing || extra;
        var result = Play(recording, path, start, rebuilt);

        Assert.Null(result.Error);
        Assert.Equal(rebuilt ? 2 : 1, result.Sessions.Count);
        Assert.Equal(result.Sessions, result.Stopped);
        Assert.Equal(start is null
            ? new[] { (50L, Gdm.ModuleName), (50L, GameInputSession.ModuleName) }
            : [], result.Checks.OrderBy(check => check.Module, StringComparer.Ordinal));
        Assert.Equal(start is null ? Enumerable.Range(1, 52).Select(i => (long)i) : [51L, 52L],
            result.Frames.Select(frame => frame.Number));
        Assert.Equal(recording.Frames.Where(frame => frame.Number > 50), result.Frames.Where(frame => frame.Number > 50));
        Assert.Equal(start is null ? [50L, 51L] : new long[] { 51 }, result.Frames
            .Where(frame => frame.Fine is not null).Select(frame => frame.Number));

        Assert.Equal(missing || start is not null ? [] : new long[] { 50 }, result.FirstSectorCallbacks);
        Assert.Equal([52L], result.SecondSectorCallbacks);
        Assert.Empty(result.OldCallbacks);
        Assert.Equal(rebuilt ? [51L] : Array.Empty<long>(), result.NewCallbacks);
        Assert.Equal(start is null && !missing ? 1 : 0,
            result.Reads.Count(read => read.Session == 1 && read.Frame == 49 && read.Coordinate == new SectorCoordinate(0, 0)));
        Assert.Equal(rebuilt || start is not null ? 1 : 0,
            result.Reads.Count(read => read.Frame == 50 && read.Coordinate == new SectorCoordinate(0, 0)));
        Assert.Equal(1, result.Reads.Count(read => read.Coordinate == new SectorCoordinate(1, 0)));
        Assert.Equal(extra ? 1 : 0, result.Reads.Count(read => read.Coordinate == new SectorCoordinate(4, 0)));
        Assert.Equal(speed ? 1 : 0, result.Warnings.Count(line => line.Contains("[50] [GameInput]")));
        Assert.Equal(missing || extra ? 1 : 0, result.Warnings.Count(line => line.Contains("[50] [GameDataManager]")));
        Assert.Equal((speed ? 1 : 0) + (missing || extra ? 1 : 0), result.Warnings.Length);

        IEnumerable<ReplayRow> Change()
        {
            foreach (var row in rows)
            {
                if (speed && row.Frame == 50 && row.Kind == RecordKind.Input &&
                    row.Entries.TryGetValue(GameInputSession.ModuleName, out var data))
                {
                    var input = GameReplayData.DecodeFrame(data);
                    yield return row with { Entries = new Dictionary<string, ReadOnlyMemory<byte>>
                    {
                        [GameInputSession.ModuleName] = GameReplayData.EncodeFrame(
                            [new(GamePipeInputKind.Message, GameSample.ChangeSpeed(77)), .. input.Pipe], input.Log)
                    } };
                    continue;
                }
                if (extra && row.Frame == 49 && row.Kind == RecordKind.FrameEnd)
                    yield return (49, RecordKind.Input, new Dictionary<string, ReadOnlyMemory<byte>>
                    {
                        [Gdm.ModuleName] = Coordinates(4)
                    });
                if (missing && row.Frame == 50 && row.Kind == RecordKind.Input && row.Entries.ContainsKey(Gdm.ModuleName))
                    continue;
                yield return row;
            }
        }
    }

    [Fact]
    public void DefaultPlaybackStartsAtTheFirstCompleteCheckpoint()
    {
        using var recording = new Recording();
        var path = recording.WriteVariant(() => recording.Rows.Select(row =>
            row.Frame == 0 && row.Kind == RecordKind.Keyframe
                ? row with { Entries = row.Entries.Where(entry => entry.Key != Gdm.ModuleName).ToDictionary() }
                : row));
        var frames = new List<long>();
        var synchronized = new List<long>();
        var recorder = ReplayRecorder.StartBlackHole();
        var diagnostics = DiagnosticLog.Start(null, Guid.NewGuid(), () => frames.LastOrDefault(), DiagnosticLevel.Error);
        try
        {
            ReplayPlayback.Run(path, null, Start, frames.Add, static () => false);
            Assert.Equal([50L, 51L, 52L], frames);
            Assert.Equal([51L, 52L], synchronized);
            var error = Assert.Throws<InvalidDataException>(() => ReplayPlayback.Run(path, 0, Start, frames.Add,
                static () => false));
            Assert.Equal(0L, error.Data[NavigationSession.ErrorFrameKey]);
            Assert.Contains(Gdm.ModuleName, error.Message);
        }
        finally
        {
            recorder.Stop();
            diagnostics.Stop();
        }

        ReplayFrameSession Start(ModuleLifetime lifetime)
        {
            var session = NavigationDriver.StartReplayModules(lifetime.CreateContext(diagnostics), recorder);
            ObserveGdmFrames(session, _ => synchronized.Add(frames.Last()));
            return session;
        }
    }

    private static void ObserveGdmFrames(ReplayFrameSession session, Action<Gdm> completed)
    {
        var gdm = Assert.IsType<Gdm>(session.Modules.Single(m => m.Name == Gdm.ModuleName).State);
        // Observe the actual continuation supplied by StartReplayModules, including empty frames.
        var field = Assert.Single(typeof(ReplayFrameSession).GetFields(BindingFlags.NonPublic | BindingFlags.Instance),
            candidate => candidate.FieldType == typeof(Action));
        var synchronize = Assert.IsType<Action>(field.GetValue(session));
        Assert.Equal((Action)gdm.SynchronizeFrame, synchronize);
        field.SetValue(session, synchronize + (Action)(() => completed(gdm)));
    }

    [Theory]
    [InlineData("save")]
    [InlineData("disconnect")]
    [InlineData("reconnect")]
    public void ProductionReplayRunsGdmOncePerAvailableFrameAndSkipsTheFinalFrame(string reason)
    {
        using var recording = new Recording();
        var lastInput = reason switch
        {
            "save" => GameReplayData.EncodeFrame([], [new(GameLogInputKind.NewLine, "Loading save. Replay")]),
            "disconnect" => GameReplayData.EncodeFrame([new(GamePipeInputKind.Disconnected)], []),
            "reconnect" => GameReplayData.EncodeFrame([new(GamePipeInputKind.Disconnected),
                new(GamePipeInputKind.Connected), new(GamePipeInputKind.Message, GameSample.Full())], []),
            _ => throw new ArgumentOutOfRangeException(nameof(reason))
        };
        var path = recording.WriteVariant(() => recording.Rows.Select(row =>
            row.Frame == 51 && row.Kind == RecordKind.Input
                ? row with { Entries = new Dictionary<string, ReadOnlyMemory<byte>> { [GameInputSession.ModuleName] = lastInput } }
                : row).Where(row => row.Frame <= 51));
        var frame = -1L;
        var synchronized = new List<long>();
        var published = new List<long>();
        var recorder = ReplayRecorder.StartBlackHole();
        var diagnostics = DiagnosticLog.Start(null, Guid.NewGuid(), () => frame, DiagnosticLevel.Error);
        try
        {
            ReplayPlayback.Run(path, null, lifetime =>
            {
                var session = NavigationDriver.StartReplayModules(lifetime.CreateContext(diagnostics), recorder);
                ObserveGdmFrames(session, gdm =>
                {
                    synchronized.Add(frame);
                    if (frame == 1)
                        ((ISectorLoadCallbackRegistry)gdm).RegisterSectorLoaded(0, 0, () => published.Add(frame));
                });
                return session;
            }, next => frame = next, static () => false);
            Assert.Equal(51, frame);
            Assert.Equal(Enumerable.Range(1, 50).Select(n => (long)n), synchronized);
            Assert.Equal([50L], published);
        }
        finally
        {
            recorder.Stop();
            diagnostics.Stop();
        }
    }

    [Fact]
    public void FrameFailureKeepsItsOriginalStackAndTakesPrecedenceOverCleanup()
    {
        using var recording = new Recording();
        var frame = -1L;
        var recorder = ReplayRecorder.StartBlackHole();
        var diagnostics = DiagnosticLog.Start(null, Guid.NewGuid(), () => frame, DiagnosticLevel.Error);
        var original = new IOException("Frame failed.");
        var cleanedUp = false;
        void FailInContinuation(Gdm _) => throw original;

        try
        {
            var error = Assert.Throws<IOException>(() => ReplayPlayback.Run(recording.Path, null, lifetime =>
            {
                lifetime.OnStop(() => cleanedUp = true);
                var session = NavigationDriver.StartReplayModules(lifetime.CreateContext(diagnostics), recorder);
                lifetime.OnStop(() => throw new InvalidOperationException("Later cleanup failure."));
                ObserveGdmFrames(session, FailInContinuation);
                return session;
            }, next => frame = next, static () => false));
            Assert.Same(original, error);
            Assert.Contains(nameof(FailInContinuation), error.StackTrace);
            Assert.Equal(1L, error.Data[NavigationSession.ErrorFrameKey]);
            Assert.True(cleanedUp);
        }
        finally
        {
            recorder.Stop();
            diagnostics.Stop();
        }
    }

    [Fact]
    public void InvalidEntryLengthReportsTheRecordFrameAndTheParsingError()
    {
        using var recording = new Recording();
        var path = recording.WriteVariant(() => recording.Rows.Where(row => row.Frame <= 50));
        var bytes = File.ReadAllBytes(path);
        // The final record is the frame 50 checkpoint. Damage only the GDM data length.
        var size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(^sizeof(int)..));
        var checkpoint = bytes.AsSpan(^size..);
        var name = checkpoint.IndexOf("GameDataManager"u8);
        Assert.True(name >= 8);
        BinaryPrimitives.WriteInt32LittleEndian(checkpoint[(name - sizeof(int))..], int.MaxValue);
        File.WriteAllBytes(path, bytes);

        var result = Play(recording, path, null);
        var error = Assert.IsType<InvalidDataException>(result.Error);
        Assert.Contains("第 50 帧", error.Message);
        var cause = Assert.IsType<InvalidDataException>(error.InnerException);
        Assert.Contains("数据长度无效", cause.Message);
        Assert.Contains(nameof(ReplayReader), cause.StackTrace);
        Assert.Equal(result.Sessions, result.Stopped);
    }

    [Fact]
    public void DiscontinuousInputReportsTheOffendingRecordInsteadOfTheLastFrame()
    {
        using var recording = new Recording();
        var path = recording.WriteVariant(() => recording.Rows.Where(row =>
            row.Frame < 50 || row.Frame == 52 && (row.Kind == RecordKind.FrameEnd || row.Entries.ContainsKey(Gdm.ModuleName))));
        var result = Play(recording, path, null);
        var error = Assert.IsType<InvalidDataException>(result.Error);
        Assert.Equal(52L, error.Data[NavigationSession.ErrorFrameKey]);
        Assert.Contains("帧号不连续", error.Message);
        Assert.Contains("上一帧为 49", error.Message);
        Assert.Equal(49, result.Frames.Last().Number);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(50L)]
    public void DamagedMapPreservesTheReadFailureAndRecordFrameDuringInputAndRestore(long? start)
    {
        using var recording = new Recording();
        var broken = recording.Map.CreateMap("damaged", corruptFirst: true);
        File.Copy(broken, recording.Archive, overwrite: true);
        var result = Play(recording, recording.Path, start);
        var error = Assert.IsType<InvalidDataException>(result.Error);
        Assert.Equal(start is null ? 49L : 50L, Assert.Single(result.Reads).Frame);
        Assert.Equal(50L, error.Data[NavigationSession.ErrorFrameKey]);
        Assert.Contains("sec+0000+0000", error.Message);
        Assert.Contains(nameof(MapReader.LoadSector), error.StackTrace);
        Assert.IsType<EndOfStreamException>(error.InnerException);
        Assert.Equal(result.Sessions, result.Stopped);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("failed restore")]
    public void CheckpointFailurePreservesTheCauseAndFrameAndCleansUp(string fault)
    {
        using var recording = new Recording();
        var broken = fault == "failed restore" ? recording.Map.CreateMap("broken", corruptSecond: true, alternate: true) : null;
        var path = recording.WriteVariant(() => recording.Rows.Select(row =>
        {
            if (row.Frame != 50 || row.Kind != RecordKind.Keyframe) return row;
            var entries = new Dictionary<string, ReadOnlyMemory<byte>>(row.Entries);
            switch (fault)
            {
                case "missing": entries.Remove(Gdm.ModuleName); break;
                case "corrupt": entries[Gdm.ModuleName] = new byte[] { 2 }; break;
                case "failed restore":
                    entries[Gdm.ModuleName] = SectorKeyframe.Encode(recording.Map.Source(broken!), Coordinates(0, 1));
                    break;
            }
            return row with { Entries = entries };
        }));
        var result = Play(recording, path, null);
        var error = Assert.IsType<InvalidDataException>(result.Error);
        Assert.Equal(50L, error.Data[NavigationSession.ErrorFrameKey]);
        Assert.Equal(fault == "failed restore" ? 2 : 1, result.Sessions.Count);
        Assert.Equal(result.Sessions, result.Stopped);
        Assert.Equal(50, result.Frames.Last().Number);
        if (fault == "failed restore")
        {
            Assert.Contains("sec+0001+0000", error.Message);
            Assert.Contains(nameof(MapReader.LoadSector), error.StackTrace);
            Assert.IsType<EndOfStreamException>(error.InnerException);
            Assert.Contains((2, 50L, new SectorCoordinate(1, 0)), result.Reads);
        }
        if (fault == "corrupt")
        {
            Assert.Contains("地图来源标记无效", error.Message);
            Assert.Contains(nameof(SectorKeyframe), error.StackTrace);
        }
        if (fault == "missing") Assert.Contains($"缺少 {Gdm.ModuleName} 关键帧状态", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestoringGdmUsesItsOwnSourceWithDisconnectedOrDifferentGameInput(bool disconnected)
    {
        using var map = new MapFixture();
        var original = map.CreateMap("original");
        var different = map.CreateMap("different", corruptSecond: true, alternate: true);
        var lifetime = new ModuleLifetime(error => throw error);
        var recorder = ReplayRecorder.StartBlackHole();
        lifetime.OnStop(recorder.Stop);
        var diagnostics = DiagnosticLog.Start(null, Guid.NewGuid(), () => 50, DiagnosticLevel.Error);
        lifetime.OnStop(diagnostics.Stop);
        try
        {
            var context = lifetime.CreateContext(diagnostics);
            var input = GameInputSession.StartReplay(context, recorder);
            var inputState = (IReplayState)input;
            inputState.RestoreReplayKeyframe(inputState.CaptureKeyframe());
            ((IReplayInput)input).AcceptReplayInput(InitialInput(different));
            input.SynchronizeFrame();
            if (disconnected)
            {
                ((IReplayInput)input).AcceptReplayInput(GameReplayData.EncodeFrame([new(GamePipeInputKind.Disconnected)], []));
                input.SynchronizeFrame();
                Assert.Null(input.GetOfficialMapSource());
            }
            else
            {
                Assert.Equal(different, Assert.Single(input.GetOfficialMapSource()!.Value.OfficialArchivePaths));
            }

            var gdm = Gdm.StartReplay(context, recorder, input);
            var state = (IReplayState)gdm;
            var checkpoint = SectorKeyframe.Encode(map.Source(original), Coordinates(0, 1));
            state.RestoreReplayKeyframe(checkpoint);
            Assert.True(state.CheckReplayKeyframe(checkpoint));
            Assert.False(state.CheckReplayKeyframe(SectorKeyframe.Encode(map.Source(different), Coordinates(0, 1))));
            Assert.Null(((ISectorLoadCallbackRegistry)gdm).RegisterSectorLoaded(1, 0, () => { }));
        }
        finally { lifetime.Dispose(); }
    }

    private static PlaybackResult Play(Recording recording, string path, long? start, bool waitForOldCallback = false)
    {
        var result = new PlaybackResult();
        var diagnosticsDirectory = recording.Map.Directory.CreateSubdirectory("playback").FullName;
        var frame = -1L;
        var recorder = ReplayRecorder.StartBlackHole();
        var diagnostics = DiagnosticLog.Start(diagnosticsDirectory, Guid.NewGuid(), () => frame, DiagnosticLevel.Error);
        try
        {
            ReplayPlayback.Run(path, start, lifetime =>
            {
                Assert.Equal(result.Sessions, result.Stopped);
                var context = lifetime.CreateContext(diagnostics);
                var token = context.GetStoppingToken();
                Assert.True(token.CanBeCanceled);
                Assert.False(token.IsCancellationRequested);
                Assert.Same(diagnostics, context.GetDiagnostics());
                GameInputSession? started = null;
                ISectorLoadCallbackRegistry? oldCallbacks = null;
                context.OnStop(() =>
                {
                    Assert.True(token.IsCancellationRequested);
                    var stopped = Assert.IsType<GameInputSession>(started);
                    Assert.Throws<ObjectDisposedException>(() => ((IReplayState)stopped).CaptureKeyframe());
                    Assert.Null(oldCallbacks!.RegisterSectorLoaded(0, 0, () => Assert.Fail("Stopped GDM ran a callback.")));
                    result.Stopped.Add(stopped);
                });
                var input = started = GameInputSession.StartReplay(context, recorder);
                result.Sessions.Add(input);
                var index = result.Sessions.Count;
                var gdm = new Gdm(recorder, diagnostics.Register(Gdm.ModuleName), input,
                    _ => new CountingReader(new ReplaySectorReadDriver(context.OnStop),
                        coordinate => result.Reads.Add((index, frame, coordinate))), context.OnStop);
                oldCallbacks = gdm;
                var modules = NavigationDriver.ReplayModules(input, gdm).Select(module => module with
                {
                    State = new CheckedState(module.State, () => result.Checks.Add((frame, module.Name)))
                }).ToArray();
                var fines = input.Fines.Subscribe();
                context.OnStop(() =>
                {
                    Assert.True(token.IsCancellationRequested);
                    fines.Dispose();
                });

                var callbacks = (ISectorLoadCallbackRegistry)gdm;
                var registered = false;
                return new ReplayFrameSession(input, modules, () =>
                {
                    if (!registered)
                    {
                        if (start is null && index == 1)
                        {
                            callbacks.RegisterSectorLoaded(0, 0, () => result.FirstSectorCallbacks.Add(frame));
                            if (waitForOldCallback)
                                callbacks.RegisterSectorLoaded(1, 0, () => result.OldCallbacks.Add(frame));
                        }
                        callbacks.RegisterSectorLoaded(1, 0, () => result.SecondSectorCallbacks.Add(frame));
                        if (index > 1)
                            Assert.Null(callbacks.RegisterSectorLoaded(0, 0, () => result.NewCallbacks.Add(frame)));
                        registered = true;
                    }
                    gdm.SynchronizeFrame();
                    result.Frames.Add(Observe(frame, input, gdm, fines));
                });
            }, next => frame = next, () => TestContext.Current.CancellationToken.IsCancellationRequested);
        }
        catch (InvalidDataException error) { result.Error = error; }
        finally
        {
            recorder.Stop();
            diagnostics.Stop();
        }
        result.Warnings = Directory.EnumerateFiles(diagnosticsDirectory, "*.log").SelectMany(File.ReadLines)
            .Where(line => line.Contains("[WRN]")).ToArray();
        return result;
    }

    private static FrameObservation Observe(long frame, GameInputSession input, Gdm gdm,
        GameInputSession.EventStream<GameFine>.Subscription fines)
    {
        var game = ((IReplayState)input).CaptureKeyframe();
        var sectors = SectorKeyframe.Decode(((IReplayState)gdm).CaptureKeyframe()).Coordinates;
        var fine = input.Fines.ReadNew(fines).SingleOrDefault();
        return new(frame, Convert.ToHexString(game.Span),
            fine is null ? null : (fine.SimulationTime, fine.Amount, fine.Offence), Convert.ToHexString(sectors.Span));
    }

    private static ReadOnlyMemory<byte> InitialInput(string archive)
    {
        var lines = new[] { $"[fs] device {archive} mounted to scs pool.", "[ufs] scs pool: 1 packs",
            $"Map '{MapFixture.MapPath}' loading started", $"Loading external map sectors from: {MapFixture.ExtraPath}",
            "Map loaded" };
        return GameReplayData.EncodeFrame([new(GamePipeInputKind.Connected), new(GamePipeInputKind.Message, GameSample.Full())],
            lines.Select(line => new GameLogInput(GameLogInputKind.History, line)).ToArray());
    }

    private static byte[] Coordinates(params int[] xValues)
    {
        var bytes = new byte[sizeof(int) + xValues.Length * 2 * sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, xValues.Length);
        for (var i = 0; i < xValues.Length; i++)
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(sizeof(int) + i * 2 * sizeof(int)), xValues[i]);
        return bytes;
    }

    private sealed class Recording : IDisposable
    {
        internal MapFixture Map { get; } = new();
        internal string Archive { get; }
        internal string Path { get; }
        internal ReplayRow[] Rows { get; }
        internal List<FrameObservation> Frames { get; } = [];

        internal Recording()
        {
            Archive = Map.CreateMap("recorded");
            var directory = Map.Directory.CreateSubdirectory("recording");
            var lifetime = new ModuleLifetime(error => throw error);
            var errors = new ConcurrentQueue<Exception>();
            long frame = 0;
            var diagnostics = DiagnosticLog.Start(null, Guid.NewGuid(), () => frame, DiagnosticLevel.Error);
            lifetime.OnStop(diagnostics.Stop);
            var recorder = ReplayRecorder.StartRolling(directory.FullName, 100_000_000, Guid.NewGuid(), () => frame, diagnostics);
            lifetime.OnStop(recorder.Stop);
            try
            {
                var context = lifetime.CreateContext(diagnostics, errors.Enqueue);
                var input = GameInputSession.StartReplay(context, recorder);
                var state = (IReplayState)input;
                state.RestoreReplayKeyframe(state.CaptureKeyframe());
                var gdm = Gdm.Start(context, recorder, input);
                using var fines = input.Fines.Subscribe();
                using var saves = input.SubscribeSaveLoads();
                using var reconnects = input.SubscribeReconnects();
                var recording = new SessionRecording(recorder,
                    NavigationDriver.ReplayModules(input, gdm).Select(module => module.CaptureSource()).ToArray());
                recording.SaveKeyframe(0);
                for (frame = 1; frame <= 52; frame++)
                {
                    if (frame == 1) ((IReplayInput)input).AcceptReplayInput(InitialInput(Archive));
                    if (frame is 50 or 51)
                        ((IReplayInput)input).AcceptReplayInput(GameReplayData.EncodeFrame(
                            [new(GamePipeInputKind.Message, GameSample.Event(0x20, time: (ulong)frame))], []));
                    Assert.False(NavigationSession.RunGameFrame(input, saves, reconnects, () =>
                    {
                        if (frame == 50) Load(0);
                        else if (frame == 52) Load(1);
                        else gdm.SynchronizeFrame();
                    }));
                    Frames.Add(Observe(frame, input, gdm, fines));
                    recording.FinishFrame(frame, frame + 1000, restart: false);
                }
                var export = System.IO.Path.Combine(directory.FullName, "export");
                recorder.SaveReplay(export, null);
                Path = System.IO.Path.Combine(export, "replay.log");
                Rows = ReplayReader.Read(Path).ToArray();

                void Load(int x)
                {
                    var ready = false;
                    ((ISectorLoadCallbackRegistry)gdm).RegisterSectorLoaded(x, 0, () => ready = true);
                    ((ISectorLoadRequester)gdm).RequestSector(x, 0);
                    Assert.True(SpinWait.SpinUntil(() =>
                    {
                        gdm.SynchronizeFrame();
                        return ready || !errors.IsEmpty;
                    }, TimeSpan.FromSeconds(10)));
                    Assert.Empty(errors);
                }
            }
            finally { lifetime.Dispose(); }
        }

        internal string WriteVariant(Func<IEnumerable<ReplayRow>> rows)
        {
            long frame = 0;
            var dir = Map.Directory.CreateSubdirectory("variant");
            var recorder = ReplayRecorder.StartRolling(dir.FullName, 100_000_000, Guid.NewGuid(), () => frame,
                new ReplayTestDiagnostics());
            try
            {
                foreach (var row in rows())
                {
                    frame = row.Frame;
                    if (row.Kind == RecordKind.Keyframe)
                        recorder.SaveKeyframe(row.Entries.Select(entry => (entry.Key, entry.Value)).ToArray());
                    else
                    {
                        var entry = Assert.Single(row.Entries);
                        recorder.AppendData(entry.Key, entry.Value.Span);
                    }
                }
                var export = System.IO.Path.Combine(dir.FullName, "export");
                recorder.SaveReplay(export, null);
                return System.IO.Path.Combine(export, "replay.log");
            }
            finally { recorder.Stop(); }
        }

        public void Dispose() => Map.Dispose();
    }

    private sealed record FrameObservation(long Number, string State,
        (ulong Time, long Amount, string Offence)? Fine, string Sectors);

    private sealed class PlaybackResult
    {
        internal List<GameInputSession> Sessions { get; } = [];
        internal List<GameInputSession> Stopped { get; } = [];
        internal List<FrameObservation> Frames { get; } = [];
        internal List<(long Frame, string Module)> Checks { get; } = [];
        internal List<(int Session, long Frame, SectorCoordinate Coordinate)> Reads { get; } = [];
        internal List<long> FirstSectorCallbacks { get; } = [];
        internal List<long> SecondSectorCallbacks { get; } = [];
        internal List<long> OldCallbacks { get; } = [];
        internal List<long> NewCallbacks { get; } = [];
        internal InvalidDataException? Error { get; set; }
        internal string[] Warnings { get; set; } = [];
    }

    private sealed class CheckedState(IReplayState state, Action check) : IReplayState
    {
        public ReadOnlyMemory<byte> CaptureKeyframe() => state.CaptureKeyframe();
        public bool CheckReplayKeyframe(ReadOnlyMemory<byte> data)
        {
            check();
            return state.CheckReplayKeyframe(data);
        }
        public void RestoreReplayKeyframe(ReadOnlyMemory<byte> data) => state.RestoreReplayKeyframe(data);
    }

    private sealed class CountingReader(IReplaySectorReadDriver reader, Action<SectorCoordinate> observe)
        : IReplaySectorReadDriver
    {
        public void RequestSector(int x, int z) => reader.RequestSector(x, z);
        public void SetMapSource((string MapPath, IReadOnlyList<string> ExtraSectorSources, IReadOnlyList<string> OfficialArchivePaths) source)
            => reader.SetMapSource(source);
        public IReadOnlyList<SectorResult> ReadSectors(IReadOnlyList<SectorCoordinate> sectors)
        {
            foreach (var coordinate in sectors) observe(coordinate);
            return reader.ReadSectors(sectors);
        }
    }
}
