using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Input;
using LinkEts2Nav.Replay;
using LogFixture = LinkEts2Nav.Tests.GameLogAcceptance.LogFixture;
using MapSource = (string MapPath, System.Collections.Generic.IReadOnlyList<string> ExtraSectorSources,
    System.Collections.Generic.IReadOnlyList<string> OfficialArchivePaths);

namespace LinkEts2Nav.Tests;

internal static partial class GameReplayAcceptance
{
    private static void OfficialMapReplay()
    {
        const string archiveWarning = "官方归档池 dlc 数量不符：游戏报告 1 个，实际保留 0 个。";
        const string correctionWarning = "关键帧存在差异：日志解析进度。";
        using var log = new LogFixture();
        using var recording = new Recording();
        using var logs = new ReplayDirectory();
        var diagnostics = DiagnosticLog.Start(null, Guid.NewGuid(), () => recording.Number, DiagnosticLevel.Information);
        ReplayRow[] rows;
        try
        {
            using var pipe = new GamePipeSession(recording.Recorder, diagnostics);
            var input = pipe.Session;
            using var events = new Observations(input);
            recording.Begin(input);
            pipe.Connect();
            pipe.Enqueue(GameSample.Full(userDirectory: log.DirectoryPath));
            Advance(1, "[fs] device install/def.scs mounted to scs pool.",
                "[fs] device install/core.scs mounted to core pool.", "[ufs] core pool: 1 packs");
            Advance(50, MapStart, "Loading external map sectors from: /map/extra");
            Advance(100, "Map loaded", "[ufs] scs pool: 1 packs",
                "[fs] device install/dlc_east.scs mounted to scs pool.", "[ufs] dlc pool: 0 packs");
            var liveWarnings = WithWarnings(() =>
            {
                Advance(150, "[ufs] scs pool: 2 packs", "[ufs] dlc pool: 1 packs");
                Check.Equal(null, input.GetOfficialMapSource());
                Check.Equal(null, input.GetOfficialMapSource());
                Advance(151);
            });
            CheckWarnings(liveWarnings, archiveWarning);
            Advance(200, "[ufs] dlc pool: 0 packs");
            Advance(201, "[ufs] dlc pool: 0 packs", "[ufs] scs pool: 2 packs",
                "[ufs] core pool: 1 packs", Save);
            using var disconnected = new ManualResetEventSlim();
            ReceiverObservations.Disconnected = disconnected.Set;
            pipe.ClosePipe();
            Check.Wait(disconnected);
            pipe.Connect();
            Advance(202);
            pipe.Enqueue(GameSample.Full(userDirectory: log.DirectoryPath));
            Advance(203);
            ReceiverObservations.Disconnected = null;
            rows = recording.Export();

            void Advance(long frame, params string[] lines)
            {
                while (recording.Number < frame - 1)
                    recording.Frame(input, events);
                log.AppendLines(lines);
                recording.Frame(input, events);
            }
        }
        finally { diagnostics.Stop(); }
        File.Delete(Path.Combine(log.DirectoryPath, "game.log.txt"));

        foreach (var frame in new long[] { 50, 100, 150, 202 })
            Check.Equal(null, recording.Observations[frame].Map);
        GameLogAcceptance.AssertSource(recording.Observations[200].Map, "/map/europe.mbd", ["/map/extra"],
            ["install/def.scs", "install/core.scs", "install/dlc_east.scs"]);

        CheckWarnings(WithWarnings(() => ReplayEveryStart(recording, rows)), archiveWarning, archiveWarning, archiveWarning);
        var submissions = new List<(long Frame, string Module, ReadOnlyMemory<byte> Data)>();
        CheckWarnings(WithWarnings(() => Replay(recording, rows, 0, submissions: submissions)), archiveWarning);
        var recorded = rows.Where(row => row.Kind == RecordKind.Input && row.Entries.ContainsKey(Module))
            .Select(row => (row.Frame, Module, Data: row.Entries[Module])).ToArray();
        Check.Equal(true, recorded.Any(row => row.Frame == 201));
        Check.Equal(false, recorded.Any(row => row.Frame == 2));
        VerifyPipe(GameReplayData.DecodeFrame(recorded.Single(row => row.Frame == 202).Data),
            [GamePipeInputKind.Disconnected, GamePipeInputKind.Connected]);
        Check.Equal(1, recording.Observations[202].Reconnects);
        CompareMapSource(recording.Observations[200].Map, recording.Observations[203].Map);
        Check.Sequence(recorded, submissions, (left, right) => left.Frame == right.Frame && left.Module == right.Module &&
            left.Data.Span.SequenceEqual(right.Data.Span));

        var changed = ReplaceInput(rows, 200, frame => frame with
        {
            Log = frame.Log.Select(line => line with
            {
                Line = line.Line!.Replace("dlc pool: 0 packs", "dlc pool: 1 packs", StringComparison.Ordinal)
            }).ToArray()
        });
        VerifyWarnings(null, DiagnosticLevel.Information);
        VerifyWarnings(logs.Directory.CreateSubdirectory("information").FullName, DiagnosticLevel.Information);
        VerifyWarnings(logs.Directory.CreateSubdirectory("error").FullName, DiagnosticLevel.Error);

        void VerifyWarnings(string? directory, DiagnosticLevel minimum)
        {
            var frame = 150L;
            var console = WithWarnings(() =>
            {
                using var playback = new Playback(directory, () => frame, minimum);
                var input = playback.Input;
                var start = changed.Single(row => row.Frame == 150 && row.Kind == RecordKind.Keyframe);
                ((IReplayState)input).RestoreReplayKeyframe(start.Entries[Module]);
                Check.Equal(null, input.GetOfficialMapSource());
                foreach (var row in changed.Where(row => row.Frame > 150))
                {
                    frame = row.Frame;
                    if (row.Kind == RecordKind.Input)
                        ((IReplayInput)input).AcceptReplayInput(row.Entries[Module]);
                    else if (row.Kind == RecordKind.FrameEnd)
                    {
                        input.SynchronizeFrame();
                        CompareMapSource(frame == 200 ? null : recording.Observations[frame].Map,
                            input.GetOfficialMapSource());
                    }
                    else if (row.Kind == RecordKind.Keyframe)
                    {
                        var checkpoint = row.Entries[Module];
                        Check.Equal(false, ((IReplayState)input).CheckReplayKeyframe(checkpoint));
                        Check.Equal(null, input.GetOfficialMapSource());
                        input = playback.Reset(checkpoint);
                        CompareMapSource(recording.Observations[frame].Map, input.GetOfficialMapSource());
                    }
                }
            });
            if (minimum == DiagnosticLevel.Error)
                Check.Equal("", console);
            else
                CheckWarnings(console, archiveWarning, correctionWarning);
            if (directory is not null)
                CheckWarnings(File.ReadAllText(Directory.GetFiles(directory, "*.log").Single()), archiveWarning, correctionWarning);
        }
    }

    private static void CheckWarnings(string text, params string[] expected)
    {
        var warnings = text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Check.Sequence(expected, warnings, (message, line) =>
            line.Contains("[WRN]", StringComparison.Ordinal) &&
            line.Contains("[GameInput]", StringComparison.Ordinal) &&
            line.EndsWith(message, StringComparison.Ordinal));
    }

    private static void CompareMapSource(MapSource? expected, MapSource? actual)
    {
        if (expected is { } source)
            GameLogAcceptance.AssertSource(actual, source.MapPath, source.ExtraSectorSources, source.OfficialArchivePaths);
        else
            Check.Equal(null, actual);
    }
}
