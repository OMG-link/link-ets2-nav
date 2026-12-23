using System.Buffers.Binary;
using System.Diagnostics;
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
            Assert.Equal(["Main", "GameInput", "GameDataManager"], row.Entries.Select(entry => entry.Module)));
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
        Run(new(source, path), 3, interval: 200);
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
    public void NewRestartIsRecordedOnceAndVetoesLaterFrames(int restart, bool save, bool reconnect, bool hasMore)
    {
        var source = Path.Combine(directory.FullName, "original.log");
        var path = Path.Combine(directory.FullName, "rerecorded.log");
        Write(source, Rows());
        var run = new RerecordSession(source, path);
        if (hasMore)
        {
            var error = Assert.Throws<InvalidDataException>(() => Run(run, restart));
            Assert.Contains($"第 {restart} 帧触发插件重启", error.Message);
        }
        else Run(run, restart);

        var output = ReplayFile.Read(path);
        Assert.Equal((long)restart, output.Last().Frame);
        Assert.Equal(new byte[] { 2, 3, 4 }, output.TakeLast(3).Select(row => row.Kind));
        Assert.Single(output, row => row.Kind == 1);
        Assert.Single(output, row => row.Kind == 4);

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
    [InlineData(51)]
    [InlineData(100)]
    public void BudgetStopsWritingAtStopOrAtTheNextKeyframeButExecutionCompletes(int count)
    {
        var source = Path.Combine(directory.FullName, "source.log");
        var path = Path.Combine(directory.FullName, "output.log");
        var log = Path.Combine(directory.FullName, "diagnostics");
        Write(source, new[] { Keyframe(0) }.Concat(Enumerable.Range(1, count).Select(i => End(i))));
        Run(new(source, path), count, budget: 3700, log: log);

        var rows = ReplayFile.Read(path);
        Assert.Equal(50, rows.Last().Frame);
        Assert.Equal(3, rows.Last().Kind);
        var warning = Assert.Single(Directory.EnumerateFiles(log, "*.log").SelectMany(File.ReadLines),
            line => line.Contains("[WRN]") && line.Contains("[Replay]"));
        Assert.Contains("已停止录制", warning);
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
        Assert.Contains("第 51 帧", error.Message);
        Assert.Contains("GameInput", error.Message);
        if (malformed) Assert.IsType<InvalidDataException>(error.InnerException);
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
        Assert.Contains("GameInput", error.Message);
        Assert.Contains("2", error.Message);
        Assert.IsType<InvalidDataException>(error.InnerException);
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
        Assert.Equal(2L, error.Data["NavigationFrame"]);
        Assert.Equal("GameInput", error.Data["NavigationModule"]);
        Assert.Equal(1, ReplayFile.Read(path).Last().Frame);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public void WriteFailureDuringStopOrAtTheNextKeyframeKeepsTheCreatedFile(int count)
    {
        var source = Path.Combine(directory.FullName, "source.log");
        var path = Path.Combine(directory.FullName, "output.log");
        Write(source, new[] { Keyframe(0) }.Concat(Enumerable.Range(1, count).Select(i => End(i))));
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var driver = new RerecordSession(source, path);
        FileStream? blocker = null;
        var error = Assert.ThrowsAny<IOException>(() => NavigationSession.Run(exit.Token, owner =>
        {
            var diagnostics = DiagnosticLog.Start(null, owner.Id, owner.CurrentFrame, DiagnosticLevel.Error);
            owner.OnStop(diagnostics.Stop);
            owner.OnStop(() => blocker?.Dispose());
            driver.Start(owner, diagnostics, exit.Cancel, onInitialized: (_, _) =>
            {
                blocker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                blocker.Lock(0, 4096);
            });
        }, frameIntervalMs: 0));

        Assert.True(driver.CreatedOutput);
        Assert.Equal((long)count, error.Data["NavigationFrame"]);
        Assert.Equal("Replay", error.Data["NavigationModule"]);
        Assert.True(File.Exists(path));
        Assert.Equal(count == 1 ? 1L : (long?)null, driver.CompletedFrame);
        using var closed = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void StartupFailureAfterCreatingOutputStillReleasesTheReaderAndRecorder()
    {
        var source = Path.Combine(directory.FullName, "source.log");
        var path = Path.Combine(directory.FullName, "output.log");
        Write(source, [Keyframe(0), End(1)]);
        var driver = new RerecordSession(source, path);
        var expected = new IOException("Test startup failed after the modules were created.");
        var actual = Assert.Throws<IOException>(() => Run(driver, 0, initialize: (_, _, _) => throw expected));
        Assert.Same(expected, actual);
        Assert.True(driver.CreatedOutput);
        Assert.Null(driver.CompletedFrame);
        using var original = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var output = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public void CompleteRecordingCanExceedTheRollingBudget()
    {
        var source = Path.Combine(directory.FullName, "large-source");
        var path = Path.Combine(directory.FullName, "large-output");
        var payload = GameReplayData.EncodeFrame([], [new(GameLogInputKind.History, new string('x', 350_000))]);
        Write(source, Rows());
        Run(new(source, path), 300);
        Assert.InRange(new FileInfo(path).Length, 100_000_001, RerecordSession.RecordingBudgetBytes - 1);
        Assert.Equal(300, ReplayReader.Read(path).Count(row => row.Kind == RecordKind.FrameEnd));

        IEnumerable<Row> Rows()
        {
            yield return Keyframe(0);
            for (var frame = 1; frame <= 300; frame++)
            {
                yield return Input(frame, payload);
                yield return End(frame);
                if (frame % 50 == 0) yield return Keyframe(frame);
            }
        }
    }

    [Fact]
    public void NewSectorArrivesFromTheBackgroundReaderAndUsesTheSharedFrameFunction()
    {
        using var map = new MapFixture();
        var archive = map.CreateMap("actual");
        var source = Path.Combine(directory.FullName, "source.log");
        var path = Path.Combine(directory.FullName, "rerecorded.log");
        var log = new[] { $"[fs] device {archive} mounted to scs pool.", "[ufs] scs pool: 1 packs",
            $"Map '{MapFixture.MapPath}' loading started", $"Loading external map sectors from: {MapFixture.ExtraPath}", "Map loaded" };
        var connection = GameReplayData.EncodeFrame([new(GamePipeInputKind.Connected), new(GamePipeInputKind.Message, GameSample.Full())],
            log.Select(line => new GameLogInput(GameLogInputKind.History, line)).ToArray());
        Write(source, new[] { Keyframe(0), Input(1, connection), End(1),
                (2L, RecordKind.Input, Entries(("GameDataManager", new byte[] { 255 }))), End(2) }
            .Concat(Enumerable.Range(3, 18).Select(i => End(i))));

        var callbacks = new List<long>();
        string[]? rerecordMethods = null;
        Run(new(source, path), 20, interval: 200, initialize: (owner, input, gdm) =>
        {
            Assert.False(input.GetGameAvailability());
            var registry = (ISectorLoadCallbackRegistry)gdm;
            var requests = (ISectorLoadRequester)gdm;
            registry.RegisterSectorLoaded(0, 0, () =>
            {
                callbacks.Add(owner.CurrentFrame());
                rerecordMethods = SharedFrameMethods();
                requests.RequestSector(1, 0);
            });
            registry.RegisterSectorLoaded(1, 0, () => callbacks.Add(owner.CurrentFrame()));
            requests.RequestSector(0, 0);
        });
        var output = ReplayFile.Read(path);
        Assert.Equal(2, callbacks.Count);
        Assert.InRange(callbacks[0], 2, 19);
        Assert.InRange(callbacks[1], callbacks[0] + 1, 20);
        Assert.Equal(callbacks, output.Where(row => row.Kind == 2 && row.Entries[0].Module == "GameDataManager")
            .Select(row => row.Frame));

        string[]? liveMethods = null;
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        NavigationSession.Run(exit.Token, owner =>
        {
            var diagnostics = DiagnosticLog.Start(null, owner.Id, owner.CurrentFrame, DiagnosticLevel.Error);
            owner.OnStop(diagnostics.Stop);
            var recorder = owner.StartRecorder(Path.Combine(directory.FullName, "rolling"));
            var input = GameInputSession.StartReplay(owner.OnStop, recorder, diagnostics);
            var state = (IReplayState)input;
            state.RestoreReplayKeyframe(state.CaptureKeyframe());
            ((IReplayInput)input).AcceptReplayInput(connection);
            owner.ConfigureRecording(recorder);
            owner.StartGameLoop(input, () =>
            {
                liveMethods = SharedFrameMethods();
                exit.Cancel();
            });
        });
        Assert.NotNull(rerecordMethods);
        Assert.Equal(["RunGameFrame", "ExecuteFrame"], rerecordMethods);
        Assert.Equal(liveMethods, rerecordMethods);
    }

    private static string[] SharedFrameMethods() => new StackTrace().GetFrames()
        .Select(frame => frame.GetMethod()?.Name)
        .Where(name => name is "RunGameFrame" or "ExecuteFrame").Cast<string>().ToArray();

    private static Row Input(long frame, byte[] payload) => (frame, RecordKind.Input, Entries(("GameInput", payload)));

    private static void Run(RerecordSession driver, long expected, int interval = 0,
        long budget = RerecordSession.RecordingBudgetBytes, string? log = null,
        Action<NavigationSession, GameInputSession, Gdm>? initialize = null)
    {
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var sessions = 0;
        NavigationSession.Run(exit.Token, owner =>
        {
            sessions++;
            var diagnostics = DiagnosticLog.Start(log, owner.Id, owner.CurrentFrame, DiagnosticLevel.Error);
            owner.OnStop(diagnostics.Stop);
            driver.Start(owner, diagnostics, exit.Cancel, budget, (input, gdm) => initialize?.Invoke(owner, input, gdm));
        }, interval);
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
            ReplayPlayback.Run(path, from, onStop => Program.StartReplayModules(onStop, recorder, diagnostics),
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
