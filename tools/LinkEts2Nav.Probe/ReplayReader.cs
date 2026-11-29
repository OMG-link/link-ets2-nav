using System.Text.Json;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Probe;

internal sealed record ReplayRoute(string Revision, RouteAvailability Availability, DateTimeOffset ReceivedAt,
    bool MayBeTruncated, RouteNode[]? Nodes);

internal sealed record ReplayRow(int Schema, long Sequence, DateTimeOffset UpdatedAt, string SessionId,
    string ResourceId, string GamePath, VehicleSnapshot? Vehicle, bool IsVehicleUsable,
    RouteAvailability RouteAvailability, ReplayRoute Route, SectorCoordinate[]? Sectors, CameraObservation[]? Cameras,
    CameraDiagnostic[]? Decisions);

internal sealed record ReplayFrame(int Recording, string File, int Line, ReplayRow Row, RouteNode[]? Nodes, JsonElement? Guidance);
internal sealed record ReplayGap(int Recording, long FromFrame, long ToFrame, DateTimeOffset AfterTime, DateTimeOffset BeforeTime);

internal sealed class MissingReplayInput(string message, object? details = null) : Exception(message)
{
    public object? Details { get; } = details;
}

internal sealed class ReplayReader
{
    private static readonly JsonSerializerOptions TraceJson = new() { IncludeFields = true };
    public string DirectoryPath { get; }
    public List<ReplayFrame> Frames { get; } = [];

    public ReplayReader(string input, bool includeGuidance = false)
    {
        var path = Path.GetFullPath(input);
        bool directory = Directory.Exists(path);
        DirectoryPath = directory ? path : Path.GetDirectoryName(path)!;
        string[] files = directory
            ? new[] { "motion.previous.jsonl", "motion.jsonl" }.Select(file => Path.Combine(path, file)).Where(File.Exists).ToArray()
            : File.Exists(path) ? [path] : [];
        if (files.Length == 0) throw new MissingReplayInput("No replay trace files found.", new { input });

        ReplayRow? previous = null;
        int recording = 1;
        foreach (var file in files)
        {
            RouteNode[]? nodes = null;
            int lineNumber = 0;
            foreach (var line in File.ReadLines(file))
            {
                lineNumber++;
                string location = $"{Path.GetFileName(file)}:{lineNumber}";
                ReplayRow row;
                try
                {
                    row = JsonSerializer.Deserialize<ReplayRow>(line, TraceJson)
                        ?? throw new InvalidDataException("Frame is empty.");
                }
                catch (JsonException ex)
                {
                    throw new InvalidDataException($"{location}: {ex.Message}", ex);
                }
                if (row.Schema != 1 || row.Sequence <= 0 || row.UpdatedAt == default || row.Route is null
                    || row.SessionId is null || row.Route.Revision is null || row.ResourceId is null
                    || row.Route.Nodes?.Any(node => node is null) == true)
                    throw new InvalidDataException($"{location}: invalid schema 1 frame metadata.");
                if (previous is not null && (row.Sequence <= previous.Sequence || row.UpdatedAt < previous.UpdatedAt))
                {
                    if (lineNumber != 1) throw new InvalidDataException($"{location}: frame order moved backwards within a trace file.");
                    recording++;
                }
                // Rotation writes a self-contained first line. A prefix removed from a
                // file must not inherit route nodes from another rotation or recorder run.
                nodes = row.Route.Nodes ?? nodes;
                JsonElement? guidance = null;
                if (includeGuidance)
                {
                    using var document = JsonDocument.Parse(line);
                    if (document.RootElement.TryGetProperty("Guidance", out var recorded) && recorded.ValueKind != JsonValueKind.Null)
                        guidance = recorded.Clone();
                }
                Frames.Add(new(recording, Path.GetFileName(file), lineNumber, row, nodes, guidance));
                previous = row;
            }
        }
        if (Frames.Count == 0) throw new MissingReplayInput("The replay contains no frames.", new { input });
    }

    public static IEnumerable<ReplayGap> Gaps(IEnumerable<ReplayFrame> frames)
    {
        ReplayFrame? previous = null;
        foreach (var frame in frames)
        {
            if (previous is not null && previous.Recording == frame.Recording && frame.Row.Sequence - previous.Row.Sequence > 1)
                yield return new(frame.Recording, previous.Row.Sequence + 1, frame.Row.Sequence - 1,
                    previous.Row.UpdatedAt, frame.Row.UpdatedAt);
            previous = frame;
        }
    }
}
