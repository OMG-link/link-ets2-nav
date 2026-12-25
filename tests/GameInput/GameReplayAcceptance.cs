using System.Text;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Input;
using LinkEts2Nav.Replay;
using Replay.Tests;
using LogFixture = LinkEts2Nav.Tests.GameLogAcceptance.LogFixture;
using MapSource = (string MapPath, System.Collections.Generic.IReadOnlyList<string> ExtraSectorSources,
    System.Collections.Generic.IReadOnlyList<string> OfficialArchivePaths);

namespace LinkEts2Nav.Tests;

internal static partial class GameReplayAcceptance
{
    private const string Module = GameInputSession.ModuleName;
    private const string Save = "Loading save. Replay sample";
    private const string Initial = "Loading game state from initial save";
    private const string MapStart = "Map '/map/europe.mbd' loading started ....";
    private const string Preview = "[fs] device mods/example.scs mounted to mod pool.";

    internal static void Run(string? samples)
    {
        BoundariesAndCorrections();
        OfficialMapReplay();
        AvailabilityAtKeyframe();
        HistoricalLines(locked: false);
        HistoricalLines(locked: true);
        RecordingFailure();
        RetentionAndMissingKeyframe();
        Capacity(samples);
        if (samples is not null)
        {
            NativeRoundTrip(samples, "v3-capacity-and-indices");
            NativeRoundTrip(samples, "v3-events-and-availability");
        }
        Console.WriteLine("Game input recording and replay acceptance passed.");
    }

    private static void AvailabilityAtKeyframe()
    {
        using var recording = new Recording();
        using var pipe = new GamePipeSession(recording.Recorder);
        var input = pipe.Session;
        using var events = new Observations(input);
        recording.Begin(input);
        while (recording.Number < 49)
            recording.Frame(input, events);

        pipe.Connect();
        pipe.Enqueue(GameSample.Full());
        using var disconnected = new ManualResetEventSlim();
        ReceiverObservations.Disconnected = disconnected.Set;
        recording.Frame(input, events, afterSync: () =>
        {
            pipe.ClosePipe();
            Check.Wait(disconnected);
            Check.Equal(true, input.GetGameAvailability());
        });
        ReceiverObservations.Disconnected = null;
        recording.Frame(input, events);

        var rows = recording.Export();
        var checkpoint = Checkpoint(rows, 50);
        Check.Equal(new GameConnection(true, true), checkpoint.Connection);
        Check.Equal(10f, checkpoint.State!.Telemetry.Speed.Value);
        Check.Equal(false, recording.Observations[49].Available);
        Check.Equal(true, recording.Observations[50].Available);
        Check.Equal(false, recording.Observations[51].Available);
        Check.Equal("", WithWarnings(() => ReplayEveryStart(recording, rows)));

        var missingFull = ReplaceInput(rows, 50, frame => frame with
        {
            Pipe = frame.Pipe.Where(item => item.Kind != GamePipeInputKind.Message).ToArray()
        });
        using var playback = new Playback();
        var replay = playback.Input;
        ((IReplayState)replay).RestoreReplayKeyframe(rows.Single(row => row.Kind == RecordKind.Keyframe && row.Frame == 0).Entries[Module]);
        foreach (var row in missingFull.Where(row => row.Kind == RecordKind.FrameEnd && row.Frame < 50))
            replay.SynchronizeFrame();
        ((IReplayInput)replay).AcceptReplayInput(missingFull.Single(row => row.Frame == 50 && row.Kind == RecordKind.Input).Entries[Module]);
        replay.SynchronizeFrame();
        Check.Equal(new GameConnection(true, true), replay.FrameSnapshot.Connection);
        Check.Equal(false, replay.GetGameAvailability());
        Check.Equal<GameInputFrame?>(null, replay.Frame);
        var keyframe = rows.Single(row => row.Frame == 50 && row.Kind == RecordKind.Keyframe).Entries[Module];
        var warning = WithWarnings(() => Check.Equal(false, ((IReplayState)replay).CheckReplayKeyframe(keyframe)));
        Check.Equal(false, replay.GetGameAvailability());
        replay = playback.Reset(keyframe);
        Check.Equal(true, warning.Contains("游戏状态", StringComparison.Ordinal));
        Check.Equal(true, replay.GetGameAvailability());
        Check.Equal(10f, Check.Present(replay.Frame).Telemetry.Speed.Value);
        ((IReplayInput)replay).AcceptReplayInput(rows.Single(row => row.Frame == 51 && row.Kind == RecordKind.Input).Entries[Module]);
        replay.SynchronizeFrame();
        Check.Equal(false, replay.GetGameAvailability());
        Check.Equal<GameInputFrame?>(null, replay.Frame);
    }

    private static void BoundariesAndCorrections()
    {
        using var log = new LogFixture();
        log.AppendLines("[mods] Active 2 mods", Preview,
            "[hashfs] def.scs: Created and validated, 1 entries (old)",
            "[fs] device install/def.scs mounted to scs pool.",
            "[hashfs] dlc_east.scs: Created and validated, 1 entries (east)",
            MapStart, "Loading external map sectors from: /map/event2023");
        log.AppendText("00:10:17.557 : " + Save);

        using var recording = new Recording();
        using (var pipe = new GamePipeSession(recording.Recorder))
        using (var events = new Observations(pipe.Session))
        {
            var input = pipe.Session;
            var full = GameSample.Full(userDirectory: log.DirectoryPath);
            pipe.Connect();
            pipe.Enqueue(full);
            recording.Begin(input);

            recording.Frame(input, events);
            log.AppendText("\r\n");
            var speedBefore = GameSample.ChangeSpeed(12);
            var cargo = GameSample.Cargo(available: false);
            var fineBefore = GameSample.Event(0x20, time: 201);
            var toll = GameSample.Event(0x21, time: 201);
            pipe.Enqueue(speedBefore);
            pipe.Enqueue(cargo);
            pipe.Enqueue(fineBefore);
            pipe.Enqueue(toll);
            recording.Frame(input, events);

            while (recording.Number < 49)
                recording.Frame(input, events);

            var speed = GameSample.ChangeSpeed(55);
            var lists = GameSample.ChangeLists();
            var fineAfter = GameSample.Event(0x20, speed: 55, time: 202);
            pipe.Enqueue(speed);
            ReceiverObservations.Publishing = () => pipe.Enqueue(lists);
            try
            {
                recording.Frame(input, events, afterSync: () =>
                {
                    pipe.Enqueue(fineAfter);
                    recording.Recorder.AppendData("GameDataManager", [2]);
                });
            }
            finally
            {
                ReceiverObservations.Publishing = null;
            }

            log.AppendLines("[fs] device mods/other.scs mounted to mod pool.",
                "[fs] device install/dlc_east.scs mounted to scs pool.", "[ufs] scs pool: 2 packs, 2 files, 0 dirs",
                "Map loaded");
            recording.Frame(input, events);
            using var disconnected = new ManualResetEventSlim();
            ReceiverObservations.Disconnected = disconnected.Set;
            pipe.ClosePipe();
            Check.Wait(disconnected);
            while (recording.Number < 100)
                recording.Frame(input, events);

            log.AppendLines(Initial);
            recording.Frame(input, events);
            log.ReplaceWith(LogFixture.Lines(Save));
            recording.Frame(input, events);
            pipe.Connect();
            recording.Frame(input, events);
            pipe.Enqueue(GameSample.NewConnection());
            recording.Frame(input, events);
            ReceiverObservations.Disconnected = null;

            var records = recording.Export();
            var frames = records.Where(record => record.Kind == RecordKind.Input && record.Entries.ContainsKey(Module))
                .ToDictionary(record => record.Frame, record => GameReplayData.DecodeFrame(record.Entries[Module]));
            VerifyPipe(frames[1], [GamePipeInputKind.Connected, GamePipeInputKind.Message], full);
            VerifyPipe(frames[2], Enumerable.Repeat(GamePipeInputKind.Message, 4).ToArray(),
                speedBefore, cargo, fineBefore, toll);
            VerifyPipe(frames[50], [GamePipeInputKind.Message], speed);
            VerifyPipe(frames[51], [GamePipeInputKind.Message, GamePipeInputKind.Message], lists, fineAfter);
            VerifyPipe(frames[52], [GamePipeInputKind.Disconnected]);
            VerifyPipe(frames[103], [GamePipeInputKind.Connected]);
            Check.Equal(false, frames.ContainsKey(3));
            Check.Sequence(new[] { Module, "GameDataManager", "Driver" }, records.Where(r => r.Frame == 50 && r.Kind != RecordKind.Keyframe)
                .Select(r => r.Entries.Keys.Single()));

            Check.Equal(new GameLogInput(GameLogInputKind.NewLine, "00:10:17.557 : " + Save), frames[2].Log.Single());
            Check.Sequence(new[] { GameLogInputKind.Reset, GameLogInputKind.NewLine }, frames[102].Log.Select(row => row.Kind));
            Check.Equal(new GameConnection(false, false), Checkpoint(records, 0).Connection);
            Check.Equal(4, Checkpoint(records, 50).State!.Route.Value!.Count);
            Check.Equal(55f, Checkpoint(records, 50).State!.Telemetry.Speed.Value);
            Check.Equal(new GameConnection(true, false), Checkpoint(records, 100).Connection);
            Check.Equal(2, Checkpoint(records, 100).Parser.Snapshot().Mods.Value!.Paths.Count);
            Check.Equal(true, recording.Observations[104].Available);

            // The test driver continues after restart signals to verify the later input and checkpoints.
            File.Delete(Path.Combine(log.DirectoryPath, "game.log.txt"));
            Check.Equal("", WithWarnings(() => ReplayEveryStart(recording, records)));
            Check.Equal("", WithWarnings(() => Replay(recording, ReplaceInput(records, 1, frame =>
            {
                var items = frame.Pipe.ToArray();
                // After the four fixed telemetry fields, speed and navigation distance are both six-byte fields.
                var reordered = items[1].Message.ToArray();
                const int firstChannel = 3 + 2 + 10 + 3 + 10 + 10;
                var first = reordered.AsSpan(firstChannel, 6).ToArray();
                reordered.AsSpan(firstChannel + 6, 6).CopyTo(reordered.AsSpan(firstChannel, 6));
                first.CopyTo(reordered.AsSpan(firstChannel + 6, 6));
                items[1] = items[1] with { Message = reordered };
                return frame with { Pipe = items };
            }), 0)));

            var changed = ReplaceInput(records, 50, frame =>
                frame with { Pipe = [new(GamePipeInputKind.Message, GameSample.ChangeSpeed(77))] });
            using var logs = new ReplayDirectory();
            VerifySpeedWarning(null, DiagnosticLevel.Information);
            VerifySpeedWarning(logs.Directory.CreateSubdirectory("information").FullName, DiagnosticLevel.Information);
            VerifySpeedWarning(logs.Directory.CreateSubdirectory("error").FullName, DiagnosticLevel.Error);

            void VerifySpeedWarning(string? path, DiagnosticLevel minimum)
            {
                string MatchWarning(IEnumerable<string> lines)
                {
                    var warning = lines.Single();
                    Check.Equal(true, warning.Contains("[WRN]", StringComparison.Ordinal) &&
                        warning.Contains("[GameInput]", StringComparison.Ordinal) &&
                        warning.Contains("[50] [GameInput]", StringComparison.Ordinal) &&
                        warning.Contains("关键帧存在差异：游戏状态。", StringComparison.Ordinal));
                    return warning;
                }

                var output = WithWarnings(() => Replay(recording, changed, 0, differentFrame: 50,
                    logDirectory: path, consoleMinimumLevel: minimum));
                var consoleWarning = minimum == DiagnosticLevel.Information
                    ? MatchWarning(output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries))
                    : null;
                if (minimum == DiagnosticLevel.Error)
                    Check.Equal("", output);
                if (path is not null)
                {
                    var warning = MatchWarning(File.ReadLines(Directory.GetFiles(path, "*.log").Single()));
                    if (consoleWarning is not null)
                        Check.Equal(consoleWarning, warning);
                }
            }

            var mapWarnings = WithWarnings(() => Replay(recording, ReplaceInput(records, 1, frame =>
                frame with
                {
                    Log = frame.Log.Select(row => row.Line?.EndsWith(MapStart, StringComparison.Ordinal) == true
                        ? row with { Line = row.Line.Replace("/map/europe.mbd", "/map/changed.mbd", StringComparison.Ordinal) }
                        : row).ToArray()
                }), 0, differentProgressFrom: 1));
            Check.Equal(true, mapWarnings.Contains("GameInput", StringComparison.Ordinal) &&
                mapWarnings.Contains("50", StringComparison.Ordinal) && mapWarnings.Contains("日志解析进度", StringComparison.Ordinal));
        }
    }

    private static void HistoricalLines(bool locked)
    {
        using var log = new LogFixture();
        var history = new[] { "[mods] Active 1 mods", Save, "ordinary text", Preview };
        log.AppendLines(history);
        using var recording = new Recording();
        using var pipe = new GamePipeSession(recording.Recorder);
        using var events = new Observations(pipe.Session);
        recording.Begin(pipe.Session);
        recording.Frame(pipe.Session, events);
        pipe.Connect();
        recording.Frame(pipe.Session, events);
        var full = GameSample.Full(userDirectory: log.DirectoryPath);
        using (var writer = log.OpenWriter())
        {
            if (locked)
                writer.Lock(0, 1);
            pipe.Enqueue(full);
            if (locked)
                recording.Frame(pipe.Session, events);
            LogFixture.AppendText(writer, LogFixture.Lines(Save, Initial));
        }
        recording.Frame(pipe.Session, events);
        log.AppendLines(Save, Initial);
        recording.Frame(pipe.Session, events);

        var records = recording.Export();
        var inputs = records.Where(record => record.Kind == RecordKind.Input).Select(record =>
            (record.Frame, Data: GameReplayData.DecodeFrame(record.Entries[Module]))).ToArray();
        Check.Equal(locked ? 4 : 3, inputs.Length);
        Check.Equal(2L, inputs[0].Frame);
        Check.Equal(0, inputs[0].Data.Log.Count);
        var firstRead = inputs[^2];
        var logged = firstRead.Data.Log;
        Check.Equal(locked ? 4L : 3L, firstRead.Frame);
        var expected = LogFixture.Lines([.. history, Save, Initial]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Check.Sequence(expected, logged.Select(item => item.Line!));
        Check.Equal(true, logged.All(item => item.Kind == GameLogInputKind.History));
        Check.Equal(0, recording.Observations[firstRead.Frame].Saves.Length);
        Check.Equal(true, inputs[^1].Data.Log.All(item => item.Kind == GameLogInputKind.NewLine));
        Check.Sequence(new[] { Save, Initial }, recording.Observations[inputs[^1].Frame].Saves);
        File.Delete(Path.Combine(log.DirectoryPath, "game.log.txt"));
        Check.Equal("", WithWarnings(() => ReplayEveryStart(recording, records)));

        using var playback = new Playback();
        var sequence = new List<long>();
        int? mods = null;
        ReplayPlayback.Run(recording.Path, null, modules => playback.StartFrames(modules, beforeStop:
            input => mods = input.Frame?.ProfileConfiguration.Mods.Value?.Paths.Count), sequence.Add, static () => false);
        Check.Sequence(Enumerable.Range(0, (int)recording.Number + 1).Select(i => (long)i), sequence);
        Check.Equal<int?>(1, mods);
    }

    private static void RecordingFailure()
    {
        using var temp = new ReplayDirectory();
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var original = new IOException("Simulated input write failure.");
        IOException? reported = null;
        var frames = 0;
        try
        {
            NavigationSession.Run(exit.Token, owner =>
            {
                var recorder = owner.StartRecorder(temp.Directory.FullName, new ReplayTestDiagnostics());
                var pipe = new GamePipeSession(new TestReplayAppender((_, _) => throw original));
                owner.OnStop(pipe.Dispose);
                pipe.Connect();
                pipe.Enqueue(GameSample.Full());
                owner.ConfigureRecording(recorder, (Module, ((IReplayState)pipe.Session).CaptureKeyframe));
                owner.StartMainLoop(() =>
                {
                    ++frames;
                    pipe.Session.SynchronizeFrame();
                });
            });
        }
        catch (IOException error)
        {
            reported = error;
        }

        Check.Equal(1, frames);
        Check.Same(original, Check.Present(reported));
        var records = ReplayReader.Read(temp.Directory.GetFiles("*.lnr").Single().FullName).ToArray();
        Check.Equal(RecordKind.Keyframe, records.Single().Kind);
        Check.Equal(0L, records.Single().Frame);
    }

    private static void RetentionAndMissingKeyframe()
    {
        using var recording = new Recording();
        using var pipe = new GamePipeSession(recording.Recorder);
        using var events = new Observations(pipe.Session);
        recording.Begin(pipe.Session);
        // Two groups fit in one segment. Enough groups exercise the real rolling budget.
        var padding = new byte[10_100_000];
        for (var frame = 1; frame <= 601; frame++)
            recording.Frame(pipe.Session, events, afterSync: frame % 50 == 1
                ? () => recording.Recorder.AppendData("GameDataManager", padding) : null);

        var first = ReplayReader.Read(recording.ExportPath()).First();
        Check.Equal(RecordKind.Keyframe, first.Kind);
        Check.Equal(true, first.Frame > 0);
        using (var playback = new Playback())
        {
            var frames = new List<long>();
            ReplayPlayback.Run(recording.Path, null, modules => playback.StartFrames(modules), frames.Add, static () => false);
            Check.Equal(first.Frame, frames[0]);
            Check.Equal(601L, frames[^1]);
        }

        using var missing = new Recording();
        missing.Recorder.SaveKeyframe([("Driver", new byte[8])]);
        using var unstartable = new Playback();
        Check.Reject<InvalidDataException>(() => ReplayPlayback.Run(missing.ExportPath(), null, modules => unstartable.StartFrames(modules),
            _ => { }, static () => false));
    }

    private static void Capacity(string? samples)
    {
        using var log = new LogFixture();
        log.AppendLines(Enumerable.Range(0, 2000).Select(number => $"Startup line {number}: {new string('x', 100)}").ToArray());
        var messages = samples is null ? [GameSample.Full(pressure: true, userDirectory: log.DirectoryPath)] :
            NativeSamples.Read(samples, "v3-capacity-and-indices").ToArray();
        if (samples is not null)
        {
            // Point only this copy of the pressure snapshot at the temporary test log.
            var snapshot = (GameStateSnapshot)new GameStateDecoder().DecodeAndValidate(GamePipeMessage.Parse(messages[0]));
            var info = snapshot.Value.Game! with { UserDirectory = log.DirectoryPath };
            snapshot.Value.Apply(new(null, null, default, 0, default, null, info, default));
            messages[0] = GameStateEncoder.Encode(new(snapshot.Value, default));
        }

        using var recording = new Recording();
        using var pipe = new GamePipeSession(recording.Recorder);
        using var events = new Observations(pipe.Session);
        recording.Begin(pipe.Session);
        pipe.Connect();
        pipe.Enqueue(messages[0]);
        for (var frame = 1; frame <= 100; frame++)
        {
            if (frame > 1 && frame <= messages.Length)
                pipe.Enqueue(messages[frame - 1]);
            else if (frame > 1)
                pipe.Enqueue(GameSample.ChangeSpeed(frame));
            recording.Frame(pipe.Session, events);
        }
        var records = recording.Export();
        Check.Equal(new FileInfo(recording.Path).Length, records.Sum(EncodedLength));
        for (var index = 0; index < 2; index++)
        {
            var group = records.Where(record => record.Kind == RecordKind.Keyframe
                ? record.Frame == index * 50 : record.Frame > index * 50 && record.Frame <= (index + 1) * 50).ToArray();
            var gameBytes = group.Sum(record => record.Entries.TryGetValue(Module, out var payload)
                ? 8 + Encoding.UTF8.GetByteCount(Module) + payload.Length : 0);
            var bytes = group.Sum(EncodedLength);
            Check.Equal(true, bytes < 20_000_000);
            Console.WriteLine($"GameInput replay group {index + 1}: {gameBytes} GameInput entry bytes, {bytes} total encoded bytes.");
        }
        Check.Equal(2000, GameReplayData.DecodeFrame(records.Single(record => record.Frame == 1 && record.Kind == RecordKind.Input)
            .Entries[Module]).Log.Count(input => input.Kind == GameLogInputKind.History));
        Check.Equal("", WithWarnings(() => ReplayEveryStart(recording, records)));
    }

    private static void NativeRoundTrip(string samples, string name)
    {
        using var recording = new Recording();
        using var pipe = new GamePipeSession(recording.Recorder);
        using var observed = new Observations(pipe.Session);
        recording.Begin(pipe.Session);
        pipe.Connect();
        var raw = NativeSamples.Read(samples, name).ToArray();
        foreach (var message in raw)
        {
            pipe.Enqueue(message);
            recording.Frame(pipe.Session, observed);
        }

        var records = recording.Export();
        var messages = records.Where(record => record.Kind == RecordKind.Input)
            .SelectMany(record => GameReplayData.DecodeFrame(record.Entries[Module]).Pipe)
            .Where(item => item.Kind == GamePipeInputKind.Message).Select(item => item.Message.ToArray());
        Check.Sequence(raw, messages, (left, right) => left.AsSpan().SequenceEqual(right));
        Check.Equal("", WithWarnings(() => ReplayEveryStart(recording, records)));
    }

    private static void ReplayEveryStart(Recording recording, ReplayRow[] rows)
    {
        foreach (var start in rows.Where(row => row.Kind == RecordKind.Keyframe))
            Replay(recording, rows, start.Frame);
    }

    private static void Replay(Recording recording, ReplayRow[] rows, long start, long differentFrame = -1,
        long differentProgressFrom = long.MaxValue, string? logDirectory = null,
        DiagnosticLevel consoleMinimumLevel = DiagnosticLevel.Information,
        List<(long Frame, string Module, ReadOnlyMemory<byte> Data)>? submissions = null)
    {
        var frame = start;
        var appender = new TestReplayAppender((module, data) => submissions?.Add((frame, module, data.ToArray())));
        using var playback = new Playback(logDirectory, () => frame, consoleMinimumLevel, appender);
        var input = playback.Input;
        var events = new Observations(input);
        try
        {
            var first = Array.FindIndex(rows, row => row.Kind == RecordKind.Keyframe && row.Frame == start);
            var executed = 0L;
            foreach (var row in rows.Skip(first))
            {
                frame = row.Frame;
                switch (row.Kind)
                {
                    case RecordKind.Keyframe:
                        var checkpoint = row.Entries[Module];
                        var prior = input.Frame;
                        var matches = frame != start && ((IReplayState)input).CheckReplayKeyframe(checkpoint);
                        if (frame == start)
                            ((IReplayState)input).RestoreReplayKeyframe(checkpoint);
                        else if (!matches)
                        {
                            events.Dispose();
                            input = playback.Reset(checkpoint);
                            events = new Observations(input);
                        }
                        var expectedFrame = GameInputKeyframe.Decode(checkpoint);
                        Check.Equal(expectedFrame.Connection, input.FrameSnapshot.Connection);
                        Check.Equal(expectedFrame.State is not null, input.GetGameAvailability());
                        var restored = ((IReplayState)input).CaptureKeyframe();
                        Check.Sequence(checkpoint.ToArray(), restored.ToArray());
                        recording.Observations.TryGetValue(frame, out var observation);
                        CompareMapSource(observation?.Map, input.GetOfficialMapSource());
                        if (matches)
                            Check.Same(prior, input.Frame);
                        break;
                    case RecordKind.Input when row.Entries.TryGetValue(Module, out var data):
                        var previous = ((IReplayState)input).CaptureKeyframe();
                        var map = input.GetOfficialMapSource();
                        ((IReplayInput)input).AcceptReplayInput(data);
                        Check.Sequence(previous.ToArray(), ((IReplayState)input).CaptureKeyframe().ToArray());
                        Check.Equal(map, input.GetOfficialMapSource());
                        break;
                    case RecordKind.FrameEnd:
                        input.SynchronizeFrame();
                        var actual = events.Capture();
                        var expected = recording.Observations[frame];
                        Compare(expected, actual, frame == differentFrame,
                            frame >= differentProgressFrom && frame <= 50);
                        executed++;
                        break;
                }
            }
            Check.Equal(recording.Number - start, executed);
        }
        finally { events.Dispose(); }
    }

    private static void Compare(Observation expected, Observation actual, bool skipGame, bool skipProgress)
    {
        VerifyStatusAndEvents(expected, actual);
        if (!skipProgress)
            CompareMapSource(expected.Map, actual.Map);
        var first = new GameReplayReader(expected.State);
        var second = new GameReplayReader(actual.State);
        for (var field = 0; field < 3; field++)
            Check.Equal(first.Byte(), second.Byte());
        var expectedState = first.Bytes();
        var actualState = second.Bytes();
        if (!skipGame)
            Check.Sequence(expectedState.ToArray(), actualState.ToArray());
        Check.Sequence(first.Bytes().ToArray(), second.Bytes().ToArray());
        var expectedProgress = first.Bytes();
        var actualProgress = second.Bytes();
        if (!skipProgress)
            Check.Sequence(expectedProgress.ToArray(), actualProgress.ToArray());
    }

    private static void VerifyStatusAndEvents(Observation expected, Observation actual)
    {
        Check.Equal(expected.Available, actual.Available);
        Check.Equal(expected.Reconnects, actual.Reconnects);
        Check.Sequence(expected.Saves, actual.Saves);
        Check.Equal(expected.Events.Length, actual.Events.Length);
        for (var i = 0; i < expected.Events.Length; i++)
        {
            var first = expected.Events[i];
            var second = actual.Events[i];
            Check.Equal(first with { Telemetry = first.Telemetry with { Channels = null } },
                second with { Telemetry = second.Telemetry with { Channels = null } });
            var channels = first.Telemetry.Channels;
            var replayed = second.Telemetry.Channels;
            Check.Equal(channels?.Count, replayed?.Count);
            if (channels is not null)
                foreach (var entry in channels)
                {
                    Check.Equal(true, replayed!.TryGetValue(entry.Key, out var value));
                    Check.Equal(entry.Value, value);
                }
        }
    }

    private static GameInputKeyframe Checkpoint(ReplayRow[] rows, long frame) =>
        GameInputKeyframe.Decode(rows.Single(row => row.Frame == frame && row.Kind == RecordKind.Keyframe).Entries[Module]);

    private static ReplayRow[] ReplaceInput(ReplayRow[] records, long frame, Func<GameReplayFrame, GameReplayFrame> edit) =>
        records.Select(row =>
        {
            if (row.Frame != frame || row.Kind != RecordKind.Input || !row.Entries.TryGetValue(Module, out var data))
                return row;
            var changed = edit(GameReplayData.DecodeFrame(data));
            var entries = new Dictionary<string, ReadOnlyMemory<byte>>(row.Entries)
            {
                [Module] = GameReplayData.EncodeFrame(changed.Pipe, changed.Log)
            };
            return row with { Entries = entries };
        }).ToArray();

    internal static void VerifyPipe(GameReplayFrame frame, GamePipeInputKind[] kinds, params byte[][] messages)
    {
        Check.Sequence(kinds, frame.Pipe.Select(input => input.Kind));
        Check.Sequence(messages, frame.Pipe.Where(input => input.Kind == GamePipeInputKind.Message)
            .Select(input => input.Message.ToArray()), (left, right) => left.AsSpan().SequenceEqual(right));
    }

    private static long EncodedLength(ReplayRow row) => 49L + row.Entries.Sum(entry =>
        8 + Encoding.UTF8.GetByteCount(entry.Key) + entry.Value.Length);

    private static string WithWarnings(Action operation)
    {
        var original = Console.Error;
        using var captured = new StringWriter();
        Console.SetError(captured);
        try { operation(); }
        finally { Console.SetError(original); }
        return captured.ToString();
    }

    private sealed record ReplayRow(long Frame, RecordKind Kind, IReadOnlyDictionary<string, ReadOnlyMemory<byte>> Entries);
    private sealed record Observation(bool Available, MapSource? Map, ReadOnlyMemory<byte> State, GameEvent[] Events, string[] Saves,
        int Reconnects);

    private sealed class Observations(GameInputSession input) : IDisposable
    {
        private readonly GameInputSession.EventStream<GameFine>.Subscription fines = input.Fines.Subscribe();
        private readonly GameInputSession.EventStream<GameToll>.Subscription tolls = input.Tolls.Subscribe();
        private readonly GameInputSession.EventStream<GameFerry>.Subscription ferries = input.Ferries.Subscribe();
        private readonly GameInputSession.EventStream<GameTrain>.Subscription trains = input.Trains.Subscribe();
        private readonly GameInputSession.EventStream<GameJobCancelled>.Subscription cancelled = input.JobCancellations.Subscribe();
        private readonly GameInputSession.EventStream<GameJobDelivered>.Subscription delivered = input.JobDeliveries.Subscribe();
        private readonly GameInputSession.EventStream<GameSaveLoaded>.Subscription saves = input.SaveLoads.Subscribe();
        private readonly GameInputSession.EventStream<GameReconnected>.Subscription reconnects = input.Reconnects.Subscribe();

        internal Observation Capture() => new(input.GetGameAvailability(), input.GetOfficialMapSource(), ((IReplayState)input).CaptureKeyframe(),
            [.. input.Fines.ReadNew(fines), .. input.Tolls.ReadNew(tolls), .. input.Ferries.ReadNew(ferries),
                .. input.Trains.ReadNew(trains), .. input.JobCancellations.ReadNew(cancelled),
                .. input.JobDeliveries.ReadNew(delivered)],
            input.SaveLoads.ReadNew(saves).Select(record => record.Text).ToArray(), input.Reconnects.ReadNew(reconnects).Count);

        public void Dispose()
        {
            reconnects.Dispose();
            saves.Dispose();
            delivered.Dispose();
            cancelled.Dispose();
            trains.Dispose();
            ferries.Dispose();
            tolls.Dispose();
            fines.Dispose();
        }
    }

    private sealed class Recording : IDisposable
    {
        private readonly ReplayDirectory directory = new();
        private readonly SessionRecording recording;
        internal ReplayRecorder Recorder { get; }
        internal Dictionary<long, Observation> Observations { get; } = [];
        internal long Number { get; private set; }
        internal string Path => System.IO.Path.Combine(directory.Directory.FullName, "export", "replay.log");
        private Func<ReadOnlyMemory<byte>>? capture;

        internal Recording()
        {
            Recorder = ReplayRecorder.StartRolling(directory.Directory.FullName, 100_000_000, Guid.NewGuid(), () => Number,
                new ReplayTestDiagnostics());
            recording = new(Recorder, [(Module, () => capture!())]);
        }

        internal void Begin(GameInputSession input)
        {
            capture = ((IReplayState)input).CaptureKeyframe;
            recording.SaveKeyframe(0);
        }

        internal void Frame(GameInputSession input, Observations receipts, Action? afterSync = null)
        {
            Number++;
            input.SynchronizeFrame();
            Observations.Add(Number, receipts.Capture());
            afterSync?.Invoke();
            recording.FinishFrame(Number, 1000 + Number, restart: false);
        }

        internal string ExportPath()
        {
            Recorder.SaveReplay(System.IO.Path.GetDirectoryName(Path)!, null);
            return Path;
        }

        internal ReplayRow[] Export() => ReplayReader.Read(ExportPath())
            .Select(row => new ReplayRow(row.Frame, row.Kind, row.Entries)).ToArray();

        public void Dispose()
        {
            Recorder.Stop();
            directory.Dispose();
        }
    }

    internal sealed class Playback : IDisposable
    {
        private ModuleLifetime lifetime = new(error => throw error);
        private readonly IReplayAppender recorder;
        internal GameInputSession Input { get; private set; }

        private readonly DiagnosticLog diagnostics;

        internal Playback(string? directory = null, Func<long>? currentFrame = null,
            DiagnosticLevel consoleMinimumLevel = DiagnosticLevel.Information, IReplayAppender? recorder = null)
        {
            diagnostics = DiagnosticLog.Start(directory, Guid.NewGuid(), currentFrame ?? (() => 0), consoleMinimumLevel);
            this.recorder = recorder ?? new TestReplayAppender();
            Input = GameInputSession.StartReplay(lifetime.CreateContext(diagnostics), this.recorder);
        }

        internal GameInputSession Reset(ReadOnlyMemory<byte> state)
        {
            lifetime.Dispose();
            lifetime = new(error => throw error);
            Input = GameInputSession.StartReplay(lifetime.CreateContext(diagnostics), recorder);
            ((IReplayState)Input).RestoreReplayKeyframe(state);
            return Input;
        }

        internal ReplayFrameSession StartFrames(ModuleLifetime modules, Action<GameInputSession>? beforeStop = null) =>
            CreateFrames(modules, recorder, diagnostics, beforeStop: beforeStop);

        internal static ReplayFrameSession CreateFrames(ModuleLifetime modules, IReplayAppender recorder,
            IModuleLoggerRegistry diagnostics, Action<GameInputSession>? afterFrame = null,
            Action<GameInputSession>? beforeStop = null)
        {
            var input = GameInputSession.StartReplay(modules.CreateContext(diagnostics), recorder);
            if (beforeStop is not null) modules.OnStop(() => beforeStop(input));
            return new(input, [new(Module, input, input)], () => afterFrame?.Invoke(input));
        }

        public void Dispose()
        {
            try { lifetime.Dispose(); }
            finally { diagnostics.Stop(); }
        }
    }

    private sealed class ReplayDirectory : IDisposable
    {
        internal DirectoryInfo Directory { get; } = System.IO.Directory.CreateTempSubdirectory("game-input-replay-");
        public void Dispose() => Directory.Delete(recursive: true);
    }
}
