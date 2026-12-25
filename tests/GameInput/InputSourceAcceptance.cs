using System.IO.Pipes;
using LinkEts2Nav.Input;
using LinkEts2Nav.Replay;
using LogFixture = LinkEts2Nav.Tests.GameLogAcceptance.LogFixture;

namespace LinkEts2Nav.Tests;

internal static class InputSourceAcceptance
{
    internal static void Run()
    {
        QueryOrder();
        FrameBatchBoundary();
        FirstFullAndDisconnect();
        ReplayBoundaries();
        ExceptionPaths();
    }

    private static void QueryOrder()
    {
        const string first = "Loading save. A";
        const string second = "Loading game state from initial save";
        var full = GameSample.Full();
        var source = new TestSource(
            new([], []),
            new([new(GamePipeInputKind.Connected), new(GamePipeInputKind.Message, full)], []),
            new([], [new(GameLogInputKind.History, "Map '/map/old.mbd' loading started ...."),
                new(GameLogInputKind.History, "Map loaded")]),
            new([new(GamePipeInputKind.Message, GameSample.ChangeSpeed(15))],
                [new(GameLogInputKind.Reset), new(GameLogInputKind.NewLine, first), new(GameLogInputKind.NewLine, second)]),
            new([], []));
        var writes = new List<(int Frame, byte[] Data)>();
        var input = new GameInputSession(source, new TestReplayAppender((module, data) =>
        {
            Check.Equal(GameInputSession.ModuleName, module);
            writes.Add((source.Frame, data.ToArray()));
        }), new GamePipeSession.SilentDiagnostics());
        using var saves = input.SaveLoads.Subscribe();
        source.BeforeLogs = () =>
        {
            if (source.Frame == 4)
                Check.Equal(15f, Check.Present(input.DynamicState()).Telemetry.Speed.Value);
        };

        for (var frame = 1; frame <= 5; frame++)
        {
            input.SynchronizeFrame();
            if (frame == 3)
                Check.Equal("/map/old.mbd", Check.Present(input.Frame).ProfileConfiguration.Map.Value?.Path);
            if (frame == 4)
            {
                Check.Equal(default, Check.Present(input.Frame).ProfileConfiguration.Map);
                Check.Sequence(new[] { first, second }, input.SaveLoads.ReadNew(saves).Select(item => item.Text));
            }
        }
        Check.Equal(0, input.SaveLoads.ReadNew(saves).Count);
        Check.Sequence(Enumerable.Range(1, 5).SelectMany(frame => new[] { (frame, "pipe"), (frame, "log") }), source.Calls);
        Check.Sequence(new[] { 2, 3, 4 }, writes.Select(write => write.Frame));
        Check.Sequence(source.Batches[3].Log, GameReplayData.DecodeFrame(writes[^1].Data).Log);
        var state = (IReplayState)input;
        var keyframe = state.CaptureKeyframe();
        Check.Reject<InvalidOperationException>(() => ((IReplayInput)input).AcceptReplayInput(writes[^1].Data));
        Check.Reject<InvalidOperationException>(() => state.CheckReplayKeyframe(keyframe));
        Check.Reject<InvalidOperationException>(() => state.RestoreReplayKeyframe(keyframe));
    }

    private static void FrameBatchBoundary()
    {
        var submissions = new List<(int Frame, byte[] Data)>();
        var frame = 1;
        using var pipe = new GamePipeSession(new TestReplayAppender((_, data) => submissions.Add((frame, data.ToArray()))));
        var input = pipe.Session;
        using var fines = input.Fines.Subscribe();
        pipe.Connect();
        pipe.Enqueue(GameSample.Full());
        input.SynchronizeFrame();
        var old = Check.Present(input.Frame);

        var speed = GameSample.ChangeSpeed(12);
        var nextSpeed = GameSample.ChangeSpeed(15);
        var fine = GameSample.Event(0x20, speed: 15);
        pipe.Enqueue(speed);
        Check.Equal(10f, Check.Present(pipe.DynamicState).Telemetry.Speed.Value);
        using var disconnected = new ManualResetEventSlim();
        ReceiverObservations.Disconnected = disconnected.Set;
        ReceiverObservations.Processing = _ =>
        {
            pipe.Enqueue(nextSpeed);
            pipe.Enqueue(fine);
            pipe.ClosePipe();
            Check.Wait(disconnected);
        };
        frame = 50;
        try { input.SynchronizeFrame(); }
        finally { ReceiverObservations.Processing = null; }
        Check.Equal(12f, Check.Present(input.Frame).Telemetry.Speed.Value);
        Check.Equal(10f, old.Telemetry.Speed.Value);
        Check.Equal(0, input.Fines.ReadNew(fines).Count);
        Check.Equal(12f, GameInputKeyframe.Decode(((IReplayState)input).CaptureKeyframe()).State!.Telemetry.Speed.Value);
        GameReplayAcceptance.VerifyPipe(GameReplayData.DecodeFrame(submissions[^1].Data), [GamePipeInputKind.Message], speed);

        frame = 51;
        input.SynchronizeFrame();
        Check.Equal(false, input.GetGameAvailability());
        Check.Equal(15f, input.Fines.ReadNew(fines).Single().Telemetry.Speed.Value);
        GameReplayAcceptance.VerifyPipe(GameReplayData.DecodeFrame(submissions[^1].Data),
            [GamePipeInputKind.Message, GamePipeInputKind.Message, GamePipeInputKind.Disconnected], nextSpeed, fine);
        Check.Sequence(new[] { 1, 50, 51 }, submissions.Select(submission => submission.Frame));
    }

    private static void FirstFullAndDisconnect()
    {
        const string save = "Loading save. A";
        using var log = new LogFixture();
        log.AppendLines("Map '/map/first.mbd' loading started ....", "Map loaded", save);
        var writes = new List<byte[]>();
        using var pipe = new GamePipeSession(new TestReplayAppender((_, data) => writes.Add(data.ToArray())));
        var live = pipe.Session;
        var initial = ((IReplayState)live).CaptureKeyframe();
        using var saves = live.SubscribeSaveLoads();
        using var disconnected = new ManualResetEventSlim();
        var decodes = new List<byte>();
        var commits = 0;
        var reads = 0;
        ReceiverObservations.Decoding = decodes.Add;
        ReceiverObservations.Committing = () => commits++;
        ReceiverObservations.Reading = () => reads++;
        try
        {
            var full = GameSample.Full(userDirectory: log.DirectoryPath);
            pipe.Connect();
            pipe.Enqueue(full);
            ReceiverObservations.Disconnected = disconnected.Set;
            pipe.ClosePipe();
            Check.Wait(disconnected);
            Check.Equal(0, decodes.Count);
            live.SynchronizeFrame();
            Check.Equal(false, live.GetGameAvailability());
            Check.Equal(false, saves.ReadNew());
            var first = GameReplayData.DecodeFrame(writes[0]);
            Check.Equal(3, first.Log.Count);
            Check.Equal(true, first.Log.All(item => item.Kind == GameLogInputKind.History));
            GameReplayAcceptance.VerifyPipe(first,
                [GamePipeInputKind.Connected, GamePipeInputKind.Message, GamePipeInputKind.Disconnected], full);

            log.AppendLines(save);
            live.SynchronizeFrame();
            Check.Equal(true, saves.ReadNew());
            Check.Equal(0, GameReplayData.DecodeFrame(writes[1]).Pipe.Count);
            pipe.Connect();
            live.SynchronizeFrame();
            Check.Equal(false, live.GetGameAvailability());
            // The next snapshot intentionally points outside the original log directory.
            pipe.Enqueue(GameSample.Full(userDirectory: Path.Combine(log.DirectoryPath, "different")));
            live.SynchronizeFrame();
            pipe.Enqueue(GameSample.ChangeSpeed(19));
            live.SynchronizeFrame();
            Check.Equal("/map/first.mbd", Check.Present(live.Frame).ProfileConfiguration.Map.Value?.Path);
            Check.Equal(19f, Check.Present(live.Frame).Telemetry.Speed.Value);
            Check.Sequence(new byte[] { 0x10, 0x10, 0x10, 0x11 }, decodes);
            Check.Equal(3, commits);
            Check.Equal(5, reads);
            Check.Wait(pipe.RequestStop());

            decodes.Clear();
            commits = reads = 0;
            var liveConnections = 0;
            ReceiverObservations.Connected = () => Interlocked.Increment(ref liveConnections);
            var replayed = new List<byte[]>();
            var lifetime = new ModuleLifetime(error => throw error);
            var replay = GameInputSession.StartReplay(lifetime.CreateContext(new GamePipeSession.SilentDiagnostics()),
                new TestReplayAppender((module, data) =>
                {
                    Check.Equal(GameInputSession.ModuleName, module);
                    replayed.Add(data.ToArray());
                }));
            using var replaySaves = replay.SubscribeSaveLoads();
            try
            {
                ((IReplayState)replay).RestoreReplayKeyframe(initial);
                foreach (var data in writes)
                {
                    ((IReplayInput)replay).AcceptReplayInput(data);
                    replay.SynchronizeFrame();
                }
                Check.Equal(true, replaySaves.ReadNew());
                Check.Equal("/map/first.mbd", Check.Present(replay.Frame).ProfileConfiguration.Map.Value?.Path);
                Check.Equal(19f, Check.Present(replay.Frame).Telemetry.Speed.Value);
                Check.Sequence(new byte[] { 0x10, 0x10, 0x11 }, decodes);
                Check.Equal(3, commits);
                Check.Equal(0, reads);
                Check.Equal(0, liveConnections);
                Check.Sequence(writes, replayed, (left, right) => left.AsSpan().SequenceEqual(right));
            }
            finally { lifetime.Dispose(); }
        }
        finally
        {
            ReceiverObservations.Reading = null;
            ReceiverObservations.Decoding = null;
            ReceiverObservations.Committing = null;
        }
    }

    private static void ReplayBoundaries()
    {
        using var pipe = new GamePipeSession();
        var initial = ((IReplayState)pipe.Session).CaptureKeyframe();
        const string save = "Loading save. Replay boundary";
        var full = GameReplayData.EncodeFrame(
            [new(GamePipeInputKind.Connected), new(GamePipeInputKind.Message, GameSample.Full()),
                new(GamePipeInputKind.Message, GameSample.Event(0x20))],
            [new(GameLogInputKind.NewLine, save)]);
        var lifetime = new ModuleLifetime(error => throw error);
        var writes = 0;
        var replay = GameInputSession.StartReplay(lifetime.CreateContext(new GamePipeSession.SilentDiagnostics()),
            new TestReplayAppender((_, _) => writes++));
        var state = (IReplayState)replay;
        var inputs = (IReplayInput)replay;
        using var saves = replay.SaveLoads.Subscribe();
        using var fines = replay.Fines.Subscribe();
        try
        {
            Check.Reject<InvalidDataException>(replay.SynchronizeFrame);
            Check.Reject<InvalidDataException>(() => inputs.AcceptReplayInput(full));
            Check.Reject<InvalidDataException>(() => state.CheckReplayKeyframe(initial));
            Check.Reject<InvalidDataException>(() => state.RestoreReplayKeyframe(initial[..^1]));
            state.RestoreReplayKeyframe(initial);
            replay.SynchronizeFrame();
            Check.Equal(true, state.CheckReplayKeyframe(initial));
            Check.Reject<InvalidOperationException>(() => state.RestoreReplayKeyframe(initial));
            var before = replay.FrameSnapshot;
            inputs.AcceptReplayInput(full);
            Check.Same(before, replay.FrameSnapshot);
            Check.Equal<GameState?>(null, replay.DynamicState());
            Check.Equal(0, replay.SaveLoads.ReadNew(saves).Count);
            Check.Equal(0, replay.Fines.ReadNew(fines).Count);
            Check.Equal(0, writes);
            Check.Reject<InvalidDataException>(() => inputs.AcceptReplayInput(full));
            Check.Reject<InvalidDataException>(() => state.CheckReplayKeyframe(initial));

            replay.SynchronizeFrame();
            Check.Equal(true, replay.GetGameAvailability());
            Check.Equal(save, replay.SaveLoads.ReadNew(saves).Single().Text);
            Check.Equal(10f, replay.Fines.ReadNew(fines).Single().Telemetry.Speed.Value);
            Check.Equal(1, writes);
            replay.SynchronizeFrame();
            Check.Equal(0, replay.SaveLoads.ReadNew(saves).Count);
            Check.Equal(0, replay.Fines.ReadNew(fines).Count);

            inputs.AcceptReplayInput(GameReplayData.EncodeFrame([], [new(GameLogInputKind.NewLine, save)]));
        }
        finally { lifetime.Dispose(); }
        Check.Equal(1, writes);

        Reject([new(GamePipeInputKind.Message, GameSample.Full())]);
        Reject([new(GamePipeInputKind.Connected), new(GamePipeInputKind.Message, GameSample.ChangeSpeed(1))]);
        Reject([new(GamePipeInputKind.Connected), new(GamePipeInputKind.Disconnected), new(GamePipeInputKind.Disconnected)]);

        void Reject(IReadOnlyList<GamePipeInput> invalid)
        {
            using var invalidLifetime = new ModuleLifetime(error => throw error);
            var instance = GameInputSession.StartReplay(invalidLifetime.CreateContext(new GamePipeSession.SilentDiagnostics()),
                new TestReplayAppender((_, _) => throw new InvalidOperationException("Unexpected submission.")));
            ((IReplayState)instance).RestoreReplayKeyframe(initial);
            ((IReplayInput)instance).AcceptReplayInput(GameReplayData.EncodeFrame(invalid, []));
            Check.Reject<InvalidDataException>(instance.SynchronizeFrame);
        }
    }

    private static void ExceptionPaths()
    {
        using (var pipe = new GamePipeSession())
        {
            pipe.Connect();
            pipe.Enqueue([3, 0x11]);
            Check.Reject<InvalidDataException>(pipe.Session.SynchronizeFrame);
            Check.Equal(0, pipe.ReportCount);
        }

        var name = $"LinkEts2Nav.GameInput.Error.{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Message,
            PipeOptions.Asynchronous, 0, GamePipeMessage.MaxMessageSize);
        var source = new LiveGameInputSource(name);
        var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reports = 0;
        source.Start(CancellationToken.None, error =>
        {
            Interlocked.Increment(ref reports);
            reported.TrySetResult(error);
        });
        try
        {
            Check.Wait(server.WaitForConnectionAsync());
            try { Check.Wait(server.WriteAsync(new byte[GamePipeMessage.MaxMessageSize + 1]).AsTask()); }
            catch (IOException) { }
            var error = reported.Task.WaitAsync(GamePipeSession.Timeout).GetAwaiter().GetResult();
            Check.Equal(typeof(InvalidDataException), error.GetType());
        }
        finally { source.Stop(); }
        Check.Equal(1, reports);
    }

    private sealed class TestSource(params GameReplayFrame[] batches) : IGameInputSource
    {
        internal GameReplayFrame[] Batches { get; } = batches;
        internal int Frame { get; private set; }
        internal List<(int, string)> Calls { get; } = [];
        internal Action? BeforeLogs { get; set; }

        public IReadOnlyList<GamePipeInput> TakePipeInputs()
        {
            Calls.Add((++Frame, "pipe"));
            return Batches[Frame - 1].Pipe;
        }

        public IReadOnlyList<GameLogInput> TakeLogInputs()
        {
            Calls.Add((Frame, "log"));
            BeforeLogs?.Invoke();
            return Batches[Frame - 1].Log;
        }
    }
}
