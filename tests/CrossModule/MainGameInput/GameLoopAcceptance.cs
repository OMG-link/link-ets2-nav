using System.Buffers.Binary;
using LinkEts2Nav.Input;
using LinkEts2Nav.Replay;
using Replay.Tests;

namespace LinkEts2Nav.Tests;

internal static class GameLoopAcceptance
{
    internal static void Run()
    {
        foreach (var frame in new[] { 49, 50 })
        {
            CheckRestart(frame, save: true, reconnect: false);
            CheckRestart(frame, save: false, reconnect: true);
            CheckRestart(frame, save: true, reconnect: true);
        }
        CheckOrdinaryFrame(available: true);
        CheckOrdinaryFrame(available: false);
        Console.WriteLine("Main verified restart records and replay at frame boundaries.");
    }

    private static void CheckRestart(int target, bool save, bool reconnect)
    {
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var directory = Directory.CreateTempSubdirectory("GameLoop-");
        var log = Path.Combine(directory.FullName, "game.log.txt");
        var replayDirectory = Path.Combine(directory.FullName, "Replay");
        var oldExport = Path.Combine(directory.FullName, "old");
        var newExport = Path.Combine(directory.FullName, "new");
        var ids = new List<Guid>();
        var recorders = new List<ReplayRecorder>();
        var oldCaptures = new List<long>();
        var wakeups = 0;
        try
        {
            File.WriteAllText(log, "Loading save. History\n");
            NavigationSession.Run(exit.Token, session =>
            {
                ids.Add(session.Id);
                var recorder = session.StartRecorder(replayDirectory);
                recorders.Add(recorder);
                var old = ids.Count == 1;
                var pipe = new GamePipeSession(recorder);
                session.OnStop(pipe.Dispose);
                if (!old)
                    session.OnStop(() => recorder.SaveReplay(newExport, null));

                var recording = session.ConfigureRecording(recorder, (GameInputSession.ModuleName, () =>
                {
                    if (old) oldCaptures.Add(session.CurrentFrame());
                    return pipe.Session.CaptureKeyframe();
                }));
                pipe.Connect();
                pipe.Commit(GameSample.Full(userDirectory: directory.FullName));

                NavigationSession.Restarting = () =>
                {
                    Check.Equal(true, old);
                    Check.Equal(target, session.CurrentFrame());
                    Check.Equal(target, recording.LastCompleteFrame);
                    Check.Sequence(new long[] { 0 }, oldCaptures);
                    recorder.SaveReplay(oldExport, null);
                    var rows = ReplayFile.Read(Path.Combine(oldExport, "replay.log"));
                    VerifyRestart(rows, session.Id, target);
                    ++wakeups;
                };
                NavigationSession.GameFrameStarting = frame =>
                {
                    if (!old)
                    {
                        Check.Equal(1L, frame);
                        exit.Cancel();
                        return;
                    }
                    if (frame != target)
                        return;
                    if (save)
                        File.AppendAllText(log, "Loading save. New\n");
                    if (reconnect)
                    {
                        using var disconnected = new ManualResetEventSlim();
                        GameStateReceiver.Disconnected = disconnected.Set;
                        pipe.ClosePipe();
                        Check.Wait(disconnected);
                        GameStateReceiver.Disconnected = null;
                        pipe.Connect(); // The new pipe sends no full state this frame.
                    }
                };
                NavigationSession.RunFramesWithoutDelay = true;
                session.StartGameLoop(pipe.Session);
            });

            Check.Equal(1, wakeups);
            Check.Equal(2, ids.Count);
            Check.Distinct(recorders[0], recorders[1]);
            Check.Equal(true, ids[0] != ids[1]);
            var oldPath = Path.Combine(oldExport, "replay.log");
            var rows = ReplayFile.Read(oldPath);
            VerifyRestart(rows, ids[0], target);
            var newPath = Path.Combine(newExport, "replay.log");
            var fresh = ReplayFile.Read(newPath);
            Check.Sequence(new[] { 0L, 1, 1 }, fresh.Select(row => row.Frame));
            Check.Sequence(new byte[] { 1, 2, 3 }, fresh.Select(row => row.Kind));
            Check.Equal(true, fresh.All(row => row.Session == ids[1]));
            Check.Equal(1L, fresh[0].Sequence);

            VerifyPlayback(oldPath, target, continued: target - 1, finalAvailable: !reconnect);
            VerifyPlayback(newPath, 1, continued: 1, finalAvailable: true);

            // Read and validate the marker after the restart frame even when that frame requested a restart.
            var bytes = File.ReadAllBytes(oldPath);
            var markerSize = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(bytes.Length - sizeof(int)));
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(bytes.Length - markerSize + 32), target + 1);
            var bad = Path.Combine(directory.FullName, "bad-marker.log");
            File.WriteAllBytes(bad, bytes);
            Action? stop = null;
            var input = GameInputSession.StartReplay(cleanup => stop = cleanup);
            try
            {
                Check.Reject<InvalidDataException>(() => ReplayPlayback.Run(bad, null, input,
                    _ => { }, () => { }, static () => false));
            }
            finally { stop!(); }
        }
        finally
        {
            NavigationSession.GameFrameStarting = null;
            NavigationSession.Restarting = null;
            NavigationSession.RunFramesWithoutDelay = false;
            directory.Delete(recursive: true);
        }
    }

    private static void CheckOrdinaryFrame(bool available)
    {
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var directory = Directory.CreateTempSubdirectory("GameLoop-Ordinary-");
        var captures = new List<long>();
        try
        {
            NavigationSession.Run(exit.Token, session =>
            {
                var recorder = session.StartRecorder(directory.FullName);
                var pipe = new GamePipeSession(recorder);
                session.OnStop(pipe.Dispose);
                session.ConfigureRecording(recorder, (GameInputSession.ModuleName, () =>
                {
                    captures.Add(session.CurrentFrame());
                    return pipe.Session.CaptureKeyframe();
                }));
                if (available)
                {
                    pipe.Connect();
                    pipe.Commit(GameSample.Full(userDirectory: directory.FullName));
                }

                NavigationSession.GameFrameStarting = frame =>
                {
                    if (frame == 50)
                        exit.Cancel();
                };
                NavigationSession.RunFramesWithoutDelay = true;
                session.StartGameLoop(pipe.Session);
            });

            Check.Sequence(new long[] { 0, 50 }, captures);
            var path = directory.GetFiles("*.lnr").Single().FullName;
            var last = ReplayFile.Read(path).TakeLast(2);
            Check.Sequence(new byte[] { 3, 1 }, last.Select(row => row.Kind));
            Check.Sequence(new long[] { 50, 50 }, last.Select(row => row.Frame));
            VerifyPlayback(path, 50, continued: available ? 50 : 0, finalAvailable: available);
        }
        finally
        {
            NavigationSession.GameFrameStarting = null;
            NavigationSession.RunFramesWithoutDelay = false;
            directory.Delete(recursive: true);
        }
    }

    private static void VerifyRestart(ReplayFile[] rows, Guid id, long frame)
    {
        Check.Equal(true, rows.All(row => row.Session == id));
        Check.Sequence(Enumerable.Range(1, rows.Length).Select(i => (long)i), rows.Select(row => row.Sequence));
        var final = rows.TakeLast(3).ToArray();
        Check.Sequence(new byte[] { 2, 3, 4 }, final.Select(row => row.Kind));
        Check.Sequence(new[] { frame, frame, frame }, final.Select(row => row.Frame));
        Check.Sequence(new[] { GameInputSession.ModuleName, "Main", "Main" },
            final.Select(row => row.Entries.Single().Module));
        Check.Equal(sizeof(long), final[1].Entries.Single().Data.Length);
        Check.Equal(0, final[2].Entries.Single().Data.Length);
        Check.Equal(1, rows.Count(row => row.Kind == 4));
    }

    private static void VerifyPlayback(string path, long target, long continued, bool finalAvailable)
    {
        var synchronized = new List<long>();
        var ran = new List<long>();
        var frame = -1L;
        Action? stop = null;
        var input = GameInputSession.StartReplay(cleanup => stop = cleanup);
        GameInputSession.Publishing = () => synchronized.Add(frame);
        try
        {
            ReplayPlayback.Run(path, null, input, number => frame = number, () => ran.Add(frame), static () => false);
            Check.Sequence(Enumerable.Range(1, (int)target).Select(i => (long)i), synchronized);
            Check.Sequence(Enumerable.Range(1, (int)continued).Select(i => (long)i), ran);
            Check.Equal(target, frame);
            Check.Equal(finalAvailable, input.GetGameAvailability());
        }
        finally
        {
            GameInputSession.Publishing = null;
            stop!();
        }
    }
}
