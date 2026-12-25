using System.Buffers.Binary;
using System.Security.Cryptography;
using LinkEts2Nav.Diagnostics;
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
        Console.WriteLine("Driver verified restart records and replay at frame boundaries.");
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
        var oldGdmFrames = new List<long>();
        var wakeups = 0;
        try
        {
            File.WriteAllText(log, "Loading save. History\n");
            NavigationSession.Run(exit.Token, session =>
            {
                ids.Add(session.Id);
                var recorder = session.StartRecorder(replayDirectory, new ReplayTestDiagnostics());
                recorders.Add(recorder);
                var old = ids.Count == 1;
                var pipe = new GamePipeSession(recorder);
                session.OnStop(pipe.Dispose);
                if (!old)
                    session.OnStop(() => recorder.SaveReplay(newExport, null));

                var recording = session.ConfigureRecording(recorder, (GameInputSession.ModuleName, () =>
                {
                    if (old) oldCaptures.Add(session.CurrentFrame());
                    return ((IReplayState)pipe.Session).CaptureKeyframe();
                }));
                pipe.Connect();
                pipe.Enqueue(GameSample.Full(userDirectory: directory.FullName));

                GameLoopObservations.Restarting = () =>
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
                GameLoopObservations.GameFrameStarting = frame =>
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
                        ReceiverObservations.Disconnected = disconnected.Set;
                        pipe.ClosePipe();
                        Check.Wait(disconnected);
                        ReceiverObservations.Disconnected = null;
                        pipe.Connect(); // The new pipe sends no full state this frame.
                    }
                };
                GameLoopObservations.RunFramesWithoutDelay = true;
                session.StartGameLoop(pipe.Session, () =>
                {
                    if (old) oldGdmFrames.Add(session.CurrentFrame());
                }, source: null);
            });

            Check.Equal(1, wakeups);
            Check.Sequence(Enumerable.Range(1, target - 1).Select(frame => (long)frame), oldGdmFrames);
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
            using var playback = new GameReplayAcceptance.Playback();
            Check.Reject<InvalidDataException>(() => ReplayPlayback.Run(bad, null, lifetime => playback.StartFrames(lifetime),
                _ => { }, static () => false));
        }
        finally
        {
            GameLoopObservations.GameFrameStarting = null;
            GameLoopObservations.Restarting = null;
            GameLoopObservations.RunFramesWithoutDelay = false;
            directory.Delete(recursive: true);
        }
    }

    private static void CheckOrdinaryFrame(bool available)
    {
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var directory = Directory.CreateTempSubdirectory("GameLoop-Ordinary-");
        var captures = new List<long>();
        var gdmFrames = new List<long>();
        try
        {
            NavigationSession.Run(exit.Token, session =>
            {
                var recorder = session.StartRecorder(directory.FullName, new ReplayTestDiagnostics());
                var pipe = new GamePipeSession(recorder);
                session.OnStop(pipe.Dispose);
                session.ConfigureRecording(recorder, (GameInputSession.ModuleName, () =>
                {
                    captures.Add(session.CurrentFrame());
                    return ((IReplayState)pipe.Session).CaptureKeyframe();
                }));
                if (available)
                {
                    pipe.Connect();
                    pipe.Enqueue(GameSample.Full(userDirectory: directory.FullName));
                }

                GameLoopObservations.GameFrameStarting = frame =>
                {
                    if (frame == 51)
                        exit.Cancel();
                };
                GameLoopObservations.RunFramesWithoutDelay = true;
                session.StartGameLoop(pipe.Session, () => gdmFrames.Add(session.CurrentFrame()), source: null);
            });

            Check.Sequence(new long[] { 0, 50 }, captures);
            Check.Sequence(available ? Enumerable.Range(1, 51).Select(frame => (long)frame) : [], gdmFrames);
            var path = directory.GetFiles("*.lnr").Single().FullName;
            var last = ReplayFile.Read(path).TakeLast(3);
            Check.Sequence(new byte[] { 3, 1, 3 }, last.Select(row => row.Kind));
            Check.Sequence(new long[] { 50, 50, 51 }, last.Select(row => row.Frame));
            VerifyPlayback(path, 51, continued: available ? 51 : 0, finalAvailable: available);
            if (available)
                CheckPlaybackStorage(path);
        }
        finally
        {
            GameLoopObservations.GameFrameStarting = null;
            GameLoopObservations.RunFramesWithoutDelay = false;
            directory.Delete(recursive: true);
        }
    }

    private static void CheckPlaybackStorage(string source)
    {
        var directory = Directory.CreateTempSubdirectory("PlaybackStorage-");
        var diagnosticsPath = Path.Combine(directory.FullName, "Diagnostics");
        var recorder = Path.Combine(directory.FullName, "Recorder");
        var store = Path.Combine(recorder, "Replay");
        try
        {
            Directory.CreateDirectory(recorder);
            var from = Path.Combine(recorder, "source.log");
            var damaged = Path.Combine(recorder, "damaged.log");
            var saved = Directory.CreateDirectory(Path.Combine(recorder, "existing-copy"));
            File.Copy(source, from);
            File.Copy(source, Path.Combine(saved.FullName, "replay.log"));
            File.WriteAllText(Path.Combine(saved.FullName, "comment.txt"), "existing copy");
            var bytes = File.ReadAllBytes(from);
            bytes[0] ^= 1;
            File.WriteAllBytes(damaged, bytes);
            string? originalReadError = null;
            try { _ = ReplayReader.Read(damaged).First(); }
            catch (InvalidDataException error) { originalReadError = error.Message; }
            var damagedReadError = Check.Present(originalReadError);

            // Repeat with no recording directory, with a file blocking that path,
            // and with history that a new live segment would trim.
            VerifyAllExits(damagedReadError);
            File.WriteAllText(store, "blocks directory creation");
            VerifyAllExits(damagedReadError);
            File.Delete(store);
            Directory.CreateDirectory(store);
            using (var oversized = File.Create(Path.Combine(store, "part-00000010.lnr")))
            {
                oversized.Write("history"u8);
                oversized.SetLength(100_000_001);
            }
            File.WriteAllBytes(Path.Combine(store, "part-00000011.lnr"), [1, 2, 3]);
            VerifyAllExits(damagedReadError);
        }
        finally { directory.Delete(recursive: true); }

        void VerifyAllExits(string damagedReadError)
        {
            var knownTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            foreach (var path in Directory.EnumerateFiles(recorder, "*", SearchOption.AllDirectories))
                File.SetLastWriteTimeUtc(path, knownTime);
            var before = Snapshot();
            RunPlayback("source.log", null, cancel: false, expectedError: null);
            RunPlayback("source.log", 50, cancel: false, expectedError: null);
            RunPlayback("source.log", null, cancel: true, expectedError: null);
            RunPlayback("damaged.log", null, cancel: false, expectedError: damagedReadError);
            var after = Snapshot();
            Check.Sequence(before.Select(item => item.Name), after.Select(item => item.Name));
            foreach (var (original, current) in before.Zip(after))
                Check.Equal(original, current);
        }

        void RunPlayback(string file, long? fromFrame, bool cancel, string? expectedError)
        {
            using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var playing = new List<long>();
            ReplayRecorder? playback = null;
            var sessions = 0;
            string? readError = null;
            try
            {
                NavigationSession.Run(exit.Token, session =>
                {
                    ++sessions;
                    var diagnostics = DiagnosticLog.Start(diagnosticsPath, session.Id, session.CurrentFrame, DiagnosticLevel.Information);
                    session.OnStop(diagnostics.Stop);
                    diagnostics.Register("Driver").Write(DiagnosticLevel.Information, "Playback storage acceptance");
                    playback = ReplayRecorder.StartBlackHole();
                    session.OnStop(playback.Stop);

                    playback.SaveKeyframe([("Driver", new byte[] { 0 })]);
                    ReplayPlayback.Run(Path.Combine(recorder, file), fromFrame,
                        lifetime => GameReplayAcceptance.Playback.CreateFrames(lifetime, playback, diagnostics, _ =>
                    {
                        playing.Add(session.CurrentFrame());
                        playback.AppendData("GameInput", [1]);
                        playback.AppendData("Driver", [2]);
                        if (cancel)
                            exit.Cancel();
                    }), session.SetReplayFrame, session.IsStopping);

                    Check.Reject<ReplaySaveException>(() =>
                        playback.SaveReplay(Path.Combine(recorder, "unexpected-copy"), null));
                    exit.Cancel();
                });
            }
            catch (InvalidDataException error) { readError = error.Message; }

            Check.Equal(1, sessions);
            Check.Reject<ObjectDisposedException>(() => Check.Present(playback).AppendPluginRestart());
            if (expectedError is not null)
            {
                Check.Equal(expectedError, readError);
                Check.Equal(0, playing.Count);
                return;
            }

            Check.Equal<string?>(null, readError);
            var start = (int)(fromFrame ?? 0) + 1;
            Check.Sequence(Enumerable.Range(start, cancel ? 1 : 52 - start).Select(frame => (long)frame), playing);
            Check.Equal(true, Directory.EnumerateFiles(diagnosticsPath, "*.log").Any(file => new FileInfo(file).Length > 0));
        }

        (string Name, DateTime LastWrite, string? Content)[] Snapshot() =>
            new DirectoryInfo(recorder).EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
                .OrderBy(item => item.FullName, StringComparer.Ordinal)
                .Select(item => (Path.GetRelativePath(recorder, item.FullName), item is FileInfo ? item.LastWriteTimeUtc : default,
                    item is FileInfo file ? Fingerprint(file) : null))
                .ToArray();

        static string Fingerprint(FileInfo file)
        {
            using var stream = file.OpenRead();
            return Convert.ToHexString(SHA256.HashData(stream));
        }
    }


    private static void VerifyRestart(ReplayFile[] rows, Guid id, long frame)
    {
        Check.Equal(true, rows.All(row => row.Session == id));
        Check.Sequence(Enumerable.Range(1, rows.Length).Select(i => (long)i), rows.Select(row => row.Sequence));
        var final = rows.TakeLast(3).ToArray();
        Check.Sequence(new byte[] { 2, 3, 4 }, final.Select(row => row.Kind));
        Check.Sequence(new[] { frame, frame, frame }, final.Select(row => row.Frame));
        Check.Sequence(new[] { GameInputSession.ModuleName, "Driver", "Driver" },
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
        bool? available = null;
        ReceiverObservations.Publishing = () => synchronized.Add(frame);
        try
        {
            var diagnostics = DiagnosticLog.Start(null, Guid.NewGuid(), () => frame, DiagnosticLevel.Error);
            var recorder = ReplayRecorder.StartBlackHole();
            try
            {
                ReplayPlayback.Run(path, null, lifetime => GameReplayAcceptance.Playback.CreateFrames(lifetime, recorder,
                    diagnostics, _ => ran.Add(frame), input => available = input.GetGameAvailability()),
                    number => frame = number, static () => false);
            }
            finally
            {
                recorder.Stop();
                diagnostics.Stop();
            }
            Check.Sequence(Enumerable.Range(1, (int)target).Select(i => (long)i), synchronized);
            Check.Sequence(Enumerable.Range(1, (int)continued).Select(i => (long)i), ran);
            Check.Equal(target, frame);
            Check.Equal<bool?>(finalAvailable, available);
        }
        finally
        {
            ReceiverObservations.Publishing = null;
        }
    }
}
