using System.Globalization;
using System.Text.Json;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.Probe;

internal static class ReplayCommand
{
    private const string Help = """
        Usage:
          replay inspect --input <replay directory or trace.jsonl> [--game-log <recorded log>] [--camera-id <recorded id>]
          replay guidance --input <replay directory or trace.jsonl> [--recording <number>]
            (--frame <sequence> | --from-frame <sequence> --to-frame <sequence> |
              --from-time <ISO-8601 with offset> --to-time <ISO-8601 with offset>)
          replay fixture --input <replay directory or trace.jsonl> --component <route-ingress|speed-limit>
            --output <fixture.json> [--recording <number>]
            (--frame <sequence> | --from-frame <sequence> --to-frame <sequence> |
              --from-time <ISO-8601 with offset> --to-time <ISO-8601 with offset>)
            [--camera-id <recorded calibrated id> --game-path <installation> --game-log <recorded log>]

        Ranges are inclusive. Recordings are numbered in file order from 1.
        speed-limit requires --camera-id and matching ETS2 Windows archives and build.
        It defaults to the recorded installation and game-log.txt beside the trace.
        Successful commands write JSON to stdout. Errors are JSON on stderr.
        Exit codes: 0 success, 2 usage, 3 missing replay inputs/resources, 4 malformed data or I/O.
        """;

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length == 0 || args.Contains("--help", StringComparer.Ordinal))
        {
            output.WriteLine(Help);
            return 0;
        }

        try
        {
            string command = args[0];
            string[] keys = command switch
            {
                "inspect" => ["--input", "--game-log", "--camera-id"],
                "guidance" => ["--input", "--recording", "--frame", "--from-frame", "--to-frame", "--from-time", "--to-time"],
                "fixture" => ["--input", "--component", "--output", "--recording", "--frame",
                    "--from-frame", "--to-frame", "--from-time", "--to-time", "--camera-id", "--game-path", "--game-log"],
                _ => throw new ArgumentException("Expected inspect, guidance or fixture. See replay --help.")
            };
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 1; i < args.Length; i += 2)
            {
                if (!keys.Contains(args[i], StringComparer.Ordinal) || i + 1 == args.Length
                    || args[i + 1].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(args[i], args[i + 1]))
                    throw new ArgumentException($"Unexpected, repeated or missing-value option: {args[i]}.");
            }
            string Required(string key) => options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
                ? value : throw new ArgumentException($"Missing {key}.");
            string input = Required("--input");
            if (command == "inspect")
            {
                var trace = new ReplayReader(input);
                Write(output, Inspect(trace, options.GetValueOrDefault("--game-log"), options.GetValueOrDefault("--camera-id")));
                return 0;
            }

            if (command == "guidance")
            {
                var range = ReadSelection(options);
                var trace = new ReplayReader(input, includeGuidance: true);
                var frames = Select(trace.Frames, range);
                Write(output, new
                {
                    schema = 1, frames[0].Recording,
                    frames = frames.Select(frame => new
                    {
                        frame.Row.Sequence, frame.Row.UpdatedAt, frame.Row.SessionId, frame.Row.Route.Revision,
                        frame.Row.IsVehicleUsable, speedKph = frame.Row.Vehicle?.SpeedMetersPerSecond * 3.6,
                        frame.Guidance
                    })
                });
                return 0;
            }

            string component = Required("--component");
            if (component is not (ReplayFixture.Ingress or ReplayFixture.Speed))
                throw new ArgumentException($"Unsupported component: {component}.");
            string destination = Required("--output");
            if (component == ReplayFixture.Ingress && new[] { "--camera-id", "--game-path", "--game-log" }.Any(options.ContainsKey))
                throw new ArgumentException("--camera-id, --game-path and --game-log apply to speed-limit fixtures.");
            string? cameraId = component == ReplayFixture.Speed ? Required("--camera-id") : null;
            var selection = ReadSelection(options);
            var replay = new ReplayReader(input);
            var selected = Select(replay.Frames, selection);
            var missing = selected.Where(frame => frame.Nodes is null)
                .Select(frame => new { frame.Recording, frame.Row.Sequence, frame.File, frame.Line }).ToArray();
            if (missing.Length != 0)
                throw new MissingReplayInput("Route nodes were omitted and the preceding full node list is missing from the same trace file.", missing);

            object fixture;
            if (component == ReplayFixture.Ingress) fixture = IngressFixture(selected);
            else
            {
                var gamePath = options.GetValueOrDefault("--game-path", selected[0].Row.GamePath);
                if (string.IsNullOrWhiteSpace(gamePath)) throw new MissingReplayInput("Pass --game-path for the recorded ETS2 build.");
                var gameLog = options.GetValueOrDefault("--game-log", Path.Combine(replay.DirectoryPath, "game-log.txt"));
                var original = Console.Out;
                try
                {
                    // The archive reader can emit text diagnostics directly to the console.
                    Console.SetOut(TextWriter.Null);
                    fixture = ReplaySpeedExport.Build(selected, cameraId!, gamePath, gameLog);
                }
                finally { Console.SetOut(original); }
            }
            Save(destination, fixture);
            Write(output, new
            {
                schema = ReplayFixture.Schema, component, output = destination, selected[0].Recording,
                fromFrame = selected[0].Row.Sequence, toFrame = selected[^1].Row.Sequence, frameCount = selected.Length
            });
            return 0;
        }
        catch (ArgumentException ex) { return Fail(2, "usage", ex.Message); }
        catch (MissingReplayInput ex) { return Fail(3, "missingInput", ex.Message, ex.Details); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException or FormatException)
        { return Fail(4, "dataOrIo", ex.Message); }

        int Fail(int status, string code, string message, object? details = null)
        {
            Write(error, new { error = code, message, details });
            return status;
        }
    }

    private sealed record Selection(int? Recording, long? FirstFrame, long? LastFrame,
        DateTimeOffset? FirstTime, DateTimeOffset? LastTime);

    private static Selection ReadSelection(IReadOnlyDictionary<string, string> options)
    {
        long Integer(string key) => options.TryGetValue(key, out var value)
            && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long number) && number > 0
            ? number : throw new ArgumentException($"{key} requires a positive integer.");
        DateTimeOffset Time(string key) => options.TryGetValue(key, out var value) && value.Contains('T')
            && (value.EndsWith('Z') || value.Length >= 6 && value[^6] is '+' or '-')
            && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : throw new ArgumentException($"{key} requires an ISO-8601 timestamp with an offset.");
        long? selectedRecording = options.ContainsKey("--recording") ? Integer("--recording") : null;
        if (selectedRecording > int.MaxValue) throw new ArgumentException("--recording is out of range.");
        int? recording = (int?)selectedRecording;
        bool single = options.ContainsKey("--frame");
        bool frameRange = options.ContainsKey("--from-frame") || options.ContainsKey("--to-frame");
        bool timeRange = options.ContainsKey("--from-time") || options.ContainsKey("--to-time");
        if ((single ? 1 : 0) + (frameRange ? 1 : 0) + (timeRange ? 1 : 0) != 1)
            throw new ArgumentException("Use --frame, a frame range or a time range.");
        if (single) return new(recording, Integer("--frame"), Integer("--frame"), null, null);
        if (frameRange)
        {
            long from = Integer("--from-frame"), to = Integer("--to-frame");
            if (from > to) throw new ArgumentException("--from-frame must precede or equal --to-frame.");
            return new(recording, from, to, null, null);
        }
        var start = Time("--from-time");
        var end = Time("--to-time");
        if (start > end) throw new ArgumentException("--from-time must precede or equal --to-time.");
        return new(recording, null, null, start, end);
    }

    private static ReplayFrame[] Select(IEnumerable<ReplayFrame> frames, Selection range)
    {
        var recordings = frames.GroupBy(frame => frame.Recording).Where(group => range.Recording is null || range.Recording == group.Key);
        var matches = recordings.Where(group => range.FirstFrame is not null
                ? group.First().Row.Sequence <= range.LastFrame && group.Last().Row.Sequence >= range.FirstFrame
                : group.First().Row.UpdatedAt <= range.LastTime && group.Last().Row.UpdatedAt >= range.FirstTime)
            .ToArray();
        if (matches.Length > 1)
            throw new MissingReplayInput("The requested range intersects multiple recordings. Select --recording.", matches.Select(group => group.Key));
        if (matches.Length == 0)
            throw new MissingReplayInput("The requested range is absent from the replay.", range);
        var recording = matches[0];
        var selected = recording.Where(frame => range.FirstFrame is not null
            ? frame.Row.Sequence >= range.FirstFrame && frame.Row.Sequence <= range.LastFrame
            : frame.Row.UpdatedAt >= range.FirstTime && frame.Row.UpdatedAt <= range.LastTime).ToArray();
        var gaps = ReplayReader.Gaps(recording).Where(gap => range.FirstFrame is not null
            ? gap.FromFrame <= range.LastFrame && gap.ToFrame >= range.FirstFrame
            : gap.AfterTime < range.LastTime && gap.BeforeTime > range.FirstTime).ToArray();
        bool incomplete = selected.Length == 0 || gaps.Length != 0 || (range.FirstFrame is not null
            ? selected[0].Row.Sequence != range.FirstFrame || selected[^1].Row.Sequence != range.LastFrame
            : recording.First().Row.UpdatedAt > range.FirstTime || recording.Last().Row.UpdatedAt < range.LastTime);
        if (incomplete) throw new MissingReplayInput("The requested range has missing frames or extends beyond the recording.",
            new { range, dropped = gaps });
        return selected;
    }

    private static object Inspect(ReplayReader replay, string? gameLog, string? cameraId)
    {
        gameLog ??= Path.Combine(replay.DirectoryPath, "game-log.txt");
        string[]? log = File.Exists(gameLog) ? File.ReadAllLines(gameLog) : null;
        var build = log is null ? null : ReplaySpeedExport.ReadBuild(log);
        var recordings = replay.Frames.GroupBy(frame => frame.Recording).Select(group => new
        {
            recording = group.Key, frameCount = group.Count(), fromFrame = group.First().Row.Sequence,
            toFrame = group.Last().Row.Sequence, fromTime = group.First().Row.UpdatedAt, toTime = group.Last().Row.UpdatedAt,
            changes = DescribeChanges(group), dropped = ReplayReader.Gaps(group),
            missingRouteNodes = group.Where(frame => frame.Nodes is null).Select(frame => frame.Row.Sequence),
            cameraFrames = cameraId is null ? null : group
                .Where(frame => frame.Row.Cameras?.Any(camera => camera.Id == cameraId) == true)
                .Select(frame => new
                {
                    frame = frame.Row.Sequence, time = frame.Row.UpdatedAt, sdkKph = frame.Row.Vehicle?.CurrentSpeedLimitKph,
                    frame.Row.IsVehicleUsable, decision = frame.Row.Decisions?.FirstOrDefault(decision => decision.Id == cameraId)
                }),
            resources = group.GroupBy(frame => (frame.Row.ResourceId, frame.Row.GamePath)).Select(resource =>
            {
                var plan = log is not null && !string.IsNullOrWhiteSpace(resource.Key.GamePath)
                    ? OfficialArchiveMount.ResolveGameLog(resource.Key.GamePath, log) : null;
                return new
                {
                    resource.Key.ResourceId, resource.Key.GamePath, gameBuild = build?.Groups["version"].Value,
                    gameRevision = build?.Groups["revision"].Value, recordedLog = log is null ? null : gameLog,
                    signatureMatches = plan is null ? (bool?)null : plan.Signature == resource.Key.ResourceId,
                    archives = plan?.ArchivePaths.Select(Path.GetFileName), mods = plan?.ModPaths.Select(Path.GetFileName),
                    sectors = resource.SelectMany(frame => frame.Row.Sectors ?? []).Distinct().OrderBy(sector => sector.X).ThenBy(sector => sector.Z),
                    cameras = resource.SelectMany(frame => frame.Row.Cameras ?? []).GroupBy(camera => camera.Id)
                        .Select(group => new { id = group.Key, calibrated = group.Any(camera => camera.DirectionVerified && !camera.NonEnforcing) })
                        .OrderBy(camera => camera.id, StringComparer.Ordinal)
                };
            })
        });
        return new { schema = 1, components = new[] { ReplayFixture.Ingress, ReplayFixture.Speed }, recordings };
    }

    private static IEnumerable<object> DescribeChanges(IEnumerable<ReplayFrame> frames)
    {
        ReplayFrame? previous = null;
        int? previousDuplicates = null;
        foreach (var frame in frames)
        {
            int? duplicates = ReferenceEquals(previous?.Nodes, frame.Nodes)
                ? previousDuplicates : frame.Nodes?.Zip(frame.Nodes.Skip(1)).Count(pair => pair.First == pair.Second);
            var row = frame.Row;
            if (previous is null || previous.Row.SessionId != row.SessionId || previous.Row.ResourceId != row.ResourceId
                || previous.Row.Route.Revision != row.Route.Revision || previous.Row.RouteAvailability != row.RouteAvailability
                || previous.Nodes?.Length != frame.Nodes?.Length || previousDuplicates != duplicates)
                yield return new { frame = row.Sequence, time = row.UpdatedAt, row.SessionId, row.ResourceId,
                    row.Route.Revision, availability = row.RouteAvailability.ToString(), routeNodes = frame.Nodes?.Length, duplicateAdjacentNodes = duplicates };
            previous = frame;
            previousDuplicates = duplicates;
        }
    }

    private static IngressReplayFixture IngressFixture(IEnumerable<ReplayFrame> frames)
    {
        var nodeLists = new List<RouteNode[]>();
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        var samples = new List<IngressReplaySample>();
        foreach (var frame in frames)
        {
            string key = JsonSerializer.Serialize(frame.Nodes);
            if (indices.TryAdd(key, nodeLists.Count)) nodeLists.Add(frame.Nodes!);
            samples.Add(new(frame.Row.Sequence, frame.Row.Route.ReceivedAt, indices[key]));
        }
        return new(ReplayFixture.Schema, ReplayFixture.Ingress, nodeLists.ToArray(), samples.ToArray());
    }

    private static void Save(string path, object fixture)
    {
        string full = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $".replay-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write))
                JsonSerializer.Serialize(stream, fixture, ReplayFixture.Json);
            File.Move(temporary, full);
        }
        finally { File.Delete(temporary); }
    }

    private static void Write(TextWriter writer, object value) => writer.WriteLine(JsonSerializer.Serialize(value, ReplayFixture.Json));
}
