using System.Buffers.Binary;
using System.Runtime.Versioning;
using GameDataManager.Tests;
using LinkEts2Nav;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Input;
using LinkEts2Nav.Map;
using LinkEts2Nav.Replay;
using LinkEts2Nav.Tests;
using Replay.Tests;
using static Main.Tests.RerecordInputTests;
using Gdm = LinkEts2Nav.Map.GameDataManager;
using Row = (long Frame, LinkEts2Nav.Replay.RecordKind Kind,
    System.Collections.Generic.IReadOnlyDictionary<string, System.ReadOnlyMemory<byte>> Entries);

namespace Main.Tests;

[SupportedOSPlatform("windows")]
[Collection(nameof(StandaloneCommands))]
public sealed class RerecordTests : IDisposable
{
    private const string Save = "Loading save. Rerecord test";
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("rerecord-");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RebuildsInputsAndCheckpointsFromAnEmptySession(bool keyframeAtEnd)
    {
        using var map = new MapFixture();
        var archive = map.CreateMap("source");
        var inputAt2 = GameReplayData.EncodeFrame([new(GamePipeInputKind.Connected)],
            [new(GameLogInputKind.History, Save), new(GameLogInputKind.History, $"[fs] device {archive} mounted to scs pool.")]);
        var inputAt3 = GameReplayData.EncodeFrame([new(GamePipeInputKind.Message, GameSample.Full())],
            [new(GameLogInputKind.History, "[ufs] scs pool: 1 packs"), new(GameLogInputKind.History, $"Map '{MapFixture.MapPath}' loading started"),
             new(GameLogInputKind.History, $"Loading external map sectors from: {MapFixture.ExtraPath}"),
             new(GameLogInputKind.History, "Map loaded")]);
        var reset = GameReplayData.EncodeFrame(
            keyframeAtEnd ? [new(GamePipeInputKind.Disconnected)] : [], [new(GameLogInputKind.Reset)]);
        var source = Path.Combine(directory.FullName, "source.log");
        var originalSession = Write(source, Rows());
        var original = File.ReadAllBytes(source);
        var modified = File.GetLastWriteTimeUtc(source);
        var path = Path.Combine(directory.FullName, "output.log");
        Run(new(source, path), 50);

        var output = ReplayFile.Read(path);
        Assert.All(output, row => Assert.NotEqual(originalSession, row.Session));
        Assert.Single(output.Select(row => row.Session).Distinct());
        Assert.Equal(Enumerable.Range(1, output.Length).Select(i => (long)i), output.Select(row => row.Sequence));
        Assert.Equal([0L, 50L], output.Where(row => row.Kind == 1).Select(row => row.Frame));
        Assert.All(output.Where(row => row.Kind == 1), row =>
            Assert.Equal(["Driver", "GameInput", "GameDataManager"], row.Entries.Select(entry => entry.Module)));
        Assert.Equal(Enumerable.Range(1, 50).Select(i => (long)i), output.Where(row => row.Kind == 3).Select(row => row.Frame));
        Assert.DoesNotContain(output, row => row.Kind == 4 || row.Kind == 2 && row.Entries[0].Module == "GameDataManager");
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(source));

        var inputs = output.Where(row => row.Kind == 2).ToArray();
        Assert.Equal([2L, 3L, 49L], inputs.Select(row => row.Frame));
        Assert.Equal(inputAt2, inputs[0].Entries[0].Data);
        Assert.Equal(inputAt3, inputs[1].Entries[0].Data);
        Assert.Equal(reset, inputs[2].Entries[0].Data);

        var replayTimes = new List<long>();
        Play(path, null, replayTimes);
        Assert.Equal(Enumerable.Range(0, 51).Select(i => (long)i), replayTimes);
        replayTimes.Clear();
        Play(path, 50, replayTimes);
        Assert.Equal([50L], replayTimes);

        var second = Path.Combine(directory.FullName, "second.log");
        Run(new(path, second), 50);
        Assert.Equal(inputs.Select(row => Convert.ToHexString(row.Entries[0].Data)),
            ReplayFile.Read(second).Where(row => row.Kind == 2).Select(row => Convert.ToHexString(row.Entries[0].Data)));

        IEnumerable<Row> Rows()
        {
            yield return Keyframe(0);
            for (long frame = 1; frame <= 50; frame++)
            {
                if (frame == 2) yield return Input(frame, inputAt2);
                if (frame == 3) yield return Input(frame, inputAt3);
                if (frame == 4)
                    yield return (4, RecordKind.Input, Entries(("GameDataManager", new byte[] { 255 })));
                if (frame == 7)
                    yield return (7, RecordKind.PluginRestart, Entries(("Main", Array.Empty<byte>())));
                if (frame == 49) yield return Input(frame, reset);
                yield return End(frame, frame % 2 == 0 ? long.MaxValue : long.MinValue);
            }
            if (keyframeAtEnd) yield return Keyframe(50);
        }
    }

    [Fact]
    public void UsesActualFrameStartTimesAndTheLiveFrameInterval()
    {
        var source = Path.Combine(directory.FullName, "clock.log");
        var path = Path.Combine(directory.FullName, "output.log");
        Write(source, [Keyframe(0), End(1, 100000), End(2, 0), End(3, -400000)]);
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Run(new(source, path), 3);
        var times = ReplayFile.Read(path).Where(row => row.Kind == 3)
            .Select(row => BinaryPrimitives.ReadInt64LittleEndian(row.Entries[0].Data)).ToArray();
        Assert.InRange(times[0], before, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Assert.InRange(times[1] - times[0], 175, 5000);
        Assert.InRange(times[2] - times[1], 175, 5000);
    }

    [Theory]
    [InlineData(49, true, false, false)]
    [InlineData(50, false, true, false)]
    [InlineData(50, true, true, false)]
    [InlineData(50, true, true, true)]
    public async Task NewRestartIsRecordedOnceAndVetoesLaterFrames(int restart, bool save, bool reconnect, bool hasMore)
    {
        var source = Path.Combine(directory.FullName, "original.log");
        var path = Path.Combine(directory.FullName, "rerecorded.log");
        Write(source, Rows());
        var (exit, stdout, stderr) = await StartupTests.Run(directory, "--rerecord", "original.log", "--output", "rerecorded.log");
        Assert.Equal(hasMore ? 1 : 0, exit);
        Assert.Single(stdout.Split(Environment.NewLine), line => line.Contains("导航会话已启动"));
        if (hasMore)
        {
            Assert.Contains($"第 {restart} 帧触发插件重启", stderr);
            Assert.Contains($"原回放仍有第 {restart + 1} 帧", stderr);
            Assert.Contains("文件可能不完整", stderr);
            Assert.Contains(path, stderr);
            Assert.DoesNotContain(nameof(GameReplayData.DecodeFrame), stderr);
        }
        else
        {
            Assert.DoesNotContain("重录失败", stderr);
            Assert.DoesNotContain("文件可能不完整", stderr);
            Assert.Contains($"已处理至第 {restart} 帧", stdout);
            Assert.Contains(path, stdout);
        }

        var output = ReplayFile.Read(path);
        Assert.Equal((long)restart, output.Last().Frame);
        Assert.Equal(new byte[] { 2, 3, 4 }, output.TakeLast(3).Select(row => row.Kind));
        Assert.Single(output, row => row.Kind == 1);
        Assert.Equal("Driver", Assert.Single(Assert.Single(output, row => row.Kind == 4).Entries).Module);

        IEnumerable<Row> Rows()
        {
            yield return Keyframe(0);
            yield return Input(1, GameReplayData.EncodeFrame(
                [new(GamePipeInputKind.Connected), new(GamePipeInputKind.Message, GameSample.Full())],
                [new(GameLogInputKind.History, Save)]));
            yield return End(1);
            for (var frame = 2; frame < restart; frame++) yield return End(frame);
            yield return Input(restart, GameReplayData.EncodeFrame(
                reconnect ? [new(GamePipeInputKind.Disconnected), new(GamePipeInputKind.Connected)] : [],
                save ? [new(GameLogInputKind.NewLine, Save)] : []));
            yield return End(restart);
            if (hasMore)
            {
                yield return Input(restart + 1, [255]);
                yield return End(restart + 1);
            }
        }
    }

    [Theory]
    [InlineData(2, "Main", 8, "帧号不连续")]
    [InlineData(1, "Main", 8, "帧号不连续")]
    [InlineData(4, "Main", 8, "帧号不连续")]
    [InlineData(3, "Main", 1, "帧开始时间")]
    [InlineData(3, "GameInput", 8, "缺少 Driver 条目")]
    public async Task RestartStillRejectsAnInvalidTrailingFrameEnd(long frame, string module, int bytes, string reason)
    {
        var source = Path.Combine(directory.FullName, "original.log");
        var path = Path.Combine(directory.FullName, "rerecorded.log");
        var save = GameReplayData.EncodeFrame([], [new(GameLogInputKind.NewLine, Save)]);
        Write(source, [Keyframe(0), End(1), Input(2, save), End(2),
            (2, RecordKind.PluginRestart, Entries(("Main", Array.Empty<byte>()))),
            (frame, RecordKind.FrameEnd, Entries((module, new byte[bytes])))]);
        var original = File.ReadAllBytes(source);

        var (exit, stdout, stderr) = await StartupTests.Run(directory,
            "--rerecord", "original.log", "--output", "rerecorded.log");
        Assert.Equal(1, exit);
        Assert.Contains("第 2 帧触发插件重启", stderr);
        Assert.Contains($"原回放第 {frame} 帧", stderr);
        Assert.Contains(reason, stderr);
        Assert.Contains(path, stderr);
        Assert.Contains("文件可能不完整", stderr);
        Assert.DoesNotContain("重录结束", stdout);
        Assert.Equal(original, File.ReadAllBytes(source));

        var output = ReplayFile.Read(path);
        Assert.Equal([1L, 2L], output.Where(row => row.Kind == (byte)RecordKind.FrameEnd).Select(row => row.Frame));
        Assert.Equal((byte)RecordKind.PluginRestart, output.Last().Kind);
        Assert.Equal(2L, output.Last().Frame);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DropsAPendingFrameAfterBadInputOrMissingEnd(bool malformed)
    {
        var source = Path.Combine(directory.FullName, "source.log");
        var path = Path.Combine(directory.FullName, "output.log");
        var valid = GameReplayData.EncodeFrame([], [new(GameLogInputKind.History, "history")]);
        Write(source, new[] { Keyframe(0) }.Concat(Enumerable.Range(1, 50).Select(i => End(i)))
            .Append(Input(51, malformed ? [255] : valid)));
        var run = new RerecordSession(source, path);
        var error = Assert.Throws<InvalidDataException>(() => Run(run, 50));
        if (malformed)
        {
            Assert.Equal(51L, error.Data[NavigationSession.ErrorFrameKey]);
            Assert.Contains(nameof(GameReplayData.DecodeFrame), error.StackTrace);
        }
        else
        {
            Assert.Contains("第 51 帧", error.Message);
            Assert.Contains("缺少对应的帧末记录", error.Message);
        }
        Assert.Null(run.CompletedFrame);
        Assert.Equal(50, ReplayFile.Read(path).Last().Frame);
        Assert.DoesNotContain(ReplayFile.Read(path), row => row.Kind == 2);
    }

    [Fact]
    public void DuplicateGameInputFailsBeforeItsFrameBegins()
    {
        var source = Path.Combine(directory.FullName, "source.log");
        var path = Path.Combine(directory.FullName, "output.log");
        var input = GameReplayData.EncodeFrame([], [new(GameLogInputKind.History, "history")]);
        Write(source, [Keyframe(0), End(1), Input(2, input), Input(2, input), End(2)]);
        var error = Assert.Throws<InvalidDataException>(() => Run(new(source, path), 1));
        Assert.Equal(2L, error.Data[NavigationSession.ErrorFrameKey]);
        Assert.Contains(nameof(IReplayInput.AcceptReplayInput), error.StackTrace);
        Assert.Equal(1, ReplayFile.Read(path).Last().Frame);
    }

    [Fact]
    public void RejectsOversizeUnitAndPreservesOnlyCompletedFrames()
    {
        var source = Path.Combine(directory.FullName, "source.log");
        var path = Path.Combine(directory.FullName, "output.log");
        var payload = GameReplayData.EncodeFrame([], [new(GameLogInputKind.History, new string('x', 10_100_000))]);
        Write(source, [Keyframe(0), Input(1, payload), End(1), Input(2, payload), End(2)]);
        var run = new RerecordSession(source, path);
        var error = Assert.Throws<InvalidOperationException>(() => Run(run, 1));
        Assert.Contains("20000000", error.Message);
        Assert.Equal(2L, error.Data[NavigationSession.ErrorFrameKey]);
        Assert.Equal(1, ReplayFile.Read(path).Last().Frame);
    }

    [Fact]
    public void PlaybackRestoresTheActualStateAtFrame50AndPublishesOnlyExecutedEvents()
    {
        using var map = new MapFixture();
        var archive = map.CreateMap("frame50");
        var log = new[] { $"[fs] device {archive} mounted to scs pool.", "[ufs] scs pool: 1 packs",
            $"Map '{MapFixture.MapPath}' loading started", $"Loading external map sectors from: {MapFixture.ExtraPath}", "Map loaded" };
        var source = Path.Combine(directory.FullName, "original.log");
        var path = Path.Combine(directory.FullName, "rerecorded.log");
        var initial = GameReplayData.EncodeFrame(
            [new(GamePipeInputKind.Connected), new(GamePipeInputKind.Message, GameSample.Full())], []);
        var changed = GameReplayData.EncodeFrame(
            [new(GamePipeInputKind.Message, GameSample.ChangeSpeed(50)), new(GamePipeInputKind.Message, GameSample.Event(0x20, time: 50))],
            log.Select(line => new GameLogInput(GameLogInputKind.History, line)).ToArray());
        var after = GameReplayData.EncodeFrame(
            [new(GamePipeInputKind.Message, GameSample.ChangeSpeed(51)), new(GamePipeInputKind.Message, GameSample.Event(0x20, time: 51))], []);
        Write(source, new[] { Keyframe(0), Input(1, initial), End(1) }
            .Concat(Enumerable.Range(2, 48).Select(i => End(i)))
            .Concat([Input(50, changed), End(50), Keyframe(50), Input(51, after), End(51)]));
        Run(new(source, path), 51);

        var rows = ReplayReader.Read(path).ToArray();
        var checkpoint = Assert.Single(rows, row => row.Frame == 50 && row.Kind == RecordKind.Keyframe).Entries;
        var game = GameInputKeyframe.Decode(checkpoint[GameInputSession.ModuleName]);
        Assert.Equal(50f, game.State!.Telemetry.Speed.Value);
        var gdmKey = SectorKeyframe.Decode(checkpoint[Gdm.ModuleName]);
        Assert.True(SectorKeyframe.EqualSource(map.Source(archive), gdmKey.Source));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(gdmKey.Coordinates.Span));
        var frame51 = rows.Where(row => row.Frame == 51).ToArray();
        Assert.Equal([RecordKind.Input, RecordKind.FrameEnd], frame51.Select(row => row.Kind));
        Assert.Equal(after, frame51[0].Entries[GameInputSession.ModuleName].ToArray());

        Observe(from: null);
        Observe(from: 50);

        void Observe(long? from)
        {
            using var trace = new ReplayObservation();
            ReplayPlayback.Run(path, from, trace.Start, frame =>
            {
                trace.Frame = frame;
                if (frame == 50 && from is null)
                {
                    Assert.Equal(GameSample.Speed, trace.Input.Frame!.Telemetry.Speed.Value);
                    Assert.Null(trace.Input.GetOfficialMapSource());
                    Assert.Null(trace.GdmSource());
                }
                if (frame != 51) return;

                Assert.Equal(50f, trace.Input.Frame!.Telemetry.Speed.Value);
                Assert.True(SectorKeyframe.EqualSource(map.Source(archive), trace.Input.GetOfficialMapSource()));
                Assert.True(SectorKeyframe.EqualSource(map.Source(archive), trace.GdmSource()));
                Assert.Equal(from is null ? [50UL] : Array.Empty<ulong>(), trace.ReadFines());
            }, static () => false);
            Assert.Equal(1, trace.Starts);
            Assert.Equal(51, trace.Frame);
            Assert.Equal(51f, trace.LastSpeed);
            Assert.Equal([51UL], trace.FinalFines);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void CommonFrameConsumesBothReceiptsAndOnlyDispatchesWhenAvailable(
        bool available, bool save, bool reconnect)
    {
        var modules = new ModuleLifetime(error => throw error);
        var recorder = ReplayRecorder.StartBlackHole();
        modules.OnStop(recorder.Stop);
        var log = DiagnosticLog.Start(null, Guid.NewGuid(), () => 1, DiagnosticLevel.Error);
        modules.OnStop(log.Stop);
        try
        {
            var input = GameInputSession.StartReplay(modules.CreateContext(log), recorder);
            var state = (IReplayState)input;
            state.RestoreReplayKeyframe(state.CaptureKeyframe());
            using var saves = input.SubscribeSaveLoads();
            using var reconnects = input.SubscribeReconnects();
            using var otherSaves = input.SubscribeSaveLoads();
            using var otherReconnects = input.SubscribeReconnects();

            if (available)
                ((IReplayInput)input).AcceptReplayInput(GameReplayData.EncodeFrame(
                    [new(GamePipeInputKind.Connected), new(GamePipeInputKind.Message, GameSample.Full())], []));
            var updates = 0;
            Assert.False(NavigationSession.RunGameFrame(input, saves, reconnects, () => updates++));
            Assert.Equal(available ? 1 : 0, updates);
            updates = 0;

            if (save || reconnect)
                ((IReplayInput)input).AcceptReplayInput(GameReplayData.EncodeFrame(
                    reconnect ? [new(GamePipeInputKind.Disconnected), new(GamePipeInputKind.Connected)] : [],
                    save ? [new(GameLogInputKind.NewLine, Save)] : []));
            Assert.Equal(save || reconnect, NavigationSession.RunGameFrame(input, saves, reconnects, () => updates++));
            Assert.Equal(save, otherSaves.ReadNew());
            Assert.Equal(reconnect, otherReconnects.ReadNew());
            Assert.False(saves.ReadNew());
            Assert.False(reconnects.ReadNew());
            Assert.Equal(available && !save && !reconnect ? 1 : 0, updates);
        }
        finally { modules.Dispose(); }
    }

    private sealed class ReplayObservation : IDisposable
    {
        private readonly ReplayRecorder recorder = ReplayRecorder.StartBlackHole();
        private readonly DiagnosticLog log = DiagnosticLog.Start(null, Guid.NewGuid(), static () => 0, DiagnosticLevel.Error);
        private IReplayState gdm = null!;
        private GameInputSession.EventStream<GameFine>.Subscription fines = null!;
        internal GameInputSession Input { get; private set; } = null!;
        internal long Frame { get; set; }
        internal int Starts { get; private set; }
        internal float? LastSpeed { get; private set; }
        internal ulong[] FinalFines { get; private set; } = [];

        internal ReplayFrameSession Start(ModuleLifetime modules)
        {
            Starts++;
            var session = NavigationDriver.StartReplayModules(modules.CreateContext(log), recorder);
            Input = (GameInputSession)session.Modules.Single(module => module.Name == GameInputSession.ModuleName).State;
            gdm = session.Modules.Single(module => module.Name == Gdm.ModuleName).State;
            var input = Input;
            var receipt = fines = input.Fines.Subscribe();
            modules.OnStop(receipt.Dispose);
            modules.OnStop(() =>
            {
                LastSpeed = input.Frame?.Telemetry.Speed.Value;
                FinalFines = input.Fines.ReadNew(receipt).Select(fine => fine.SimulationTime).ToArray();
            });
            return session;
        }

        internal (string MapPath, IReadOnlyList<string> ExtraSectorSources, IReadOnlyList<string> OfficialArchivePaths)?
            GdmSource() => SectorKeyframe.Decode(gdm.CaptureKeyframe()).Source;

        internal ulong[] ReadFines() => Input.Fines.ReadNew(fines).Select(fine => fine.SimulationTime).ToArray();

        public void Dispose()
        {
            recorder.Stop();
            log.Stop();
        }
    }

    private static Row Input(long frame, byte[] payload) => (frame, RecordKind.Input, Entries(("GameInput", payload)));

    private static void Run(RerecordSession driver, long expected)
    {
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var sessions = 0;
        NavigationSession.Run(exit.Token, owner =>
        {
            sessions++;
            var diagnostics = DiagnosticLog.Start(null, owner.Id, owner.CurrentFrame, DiagnosticLevel.Error);
            owner.OnStop(diagnostics.Stop);
            driver.Start(owner, diagnostics, exit.Cancel);
        });
        Assert.Equal(1, sessions);
        Assert.True(driver.CreatedOutput);
        Assert.Equal(expected, driver.CompletedFrame);
    }

    private static void Play(string path, long? from, List<long> frames)
    {
        var recorder = ReplayRecorder.StartBlackHole();
        var diagnostics = DiagnosticLog.Start(null, Guid.NewGuid(), () => frames.LastOrDefault(), DiagnosticLevel.Error);
        try
        {
            ReplayPlayback.Run(path, from, modules => NavigationDriver.StartReplayModules(modules.CreateContext(diagnostics), recorder),
                frames.Add, static () => false);
        }
        finally
        {
            recorder.Stop();
            diagnostics.Stop();
        }
    }

    public void Dispose() => directory.Delete(recursive: true);
}
