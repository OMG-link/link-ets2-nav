using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.Probe;

internal static class ReplaySpeedExport
{
    private static readonly Regex GameBuild = new(@"Euro Truck Simulator 2 init ver\.(?<version>[\d.]+)\w* \(rev\. (?<revision>[0-9a-f]+)\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static Match? ReadBuild(IEnumerable<string> lines)
        => lines.Select(line => GameBuild.Match(line)).LastOrDefault(match => match.Success);

    public static SpeedReplayFixture Build(ReplayFrame[] frames, string cameraId, string gamePath, string gameLog)
    {
        var first = frames[0].Row;
        if (string.IsNullOrWhiteSpace(first.ResourceId) || string.IsNullOrWhiteSpace(first.GamePath))
            throw new MissingReplayInput("The saved frame is missing its map signature or original game path.");
        if (frames.Any(frame => frame.Row.ResourceId != first.ResourceId || frame.Row.GamePath != first.GamePath))
            throw new MissingReplayInput("Select frames from one map resource.", new { resources = frames.Select(f => f.Row.ResourceId).Distinct() });
        if (!File.Exists(gameLog))
            throw new MissingReplayInput("The recorded game log is needed to reproduce the mounted archives.", new { gameLog });
        string[] log = File.ReadAllLines(gameLog);
        var build = ReadBuild(log) ?? throw new MissingReplayInput("Recorded ETS2 build and revision are missing from the game log.");
        string version = build.Groups["version"].Value;
        string revision = build.Groups["revision"].Value;
        var executable = Path.Combine(gamePath, "bin", "win_x64", "eurotrucks2.exe");
        if (!File.Exists(executable))
            throw new MissingReplayInput("The matching ETS2 executable is needed to verify the installed archive build.", new { executable, version, revision });
        var installed = FileVersionInfo.GetVersionInfo(executable);
        if (installed.ProductVersion != version || installed.FileVersion?.Contains(revision, StringComparison.OrdinalIgnoreCase) != true)
            throw new MissingReplayInput("Installed ETS2 build differs from the replay.", new { expectedVersion = version, expectedRevision = revision, installed.ProductVersion, installed.FileVersion });

        var plan = OfficialArchiveMount.ResolveGameLog(first.GamePath, log);
        if (plan.ArchivePaths.Count == 0 || plan.Signature != first.ResourceId)
            throw new MissingReplayInput("The game log does not reproduce the recorded map resource signature.",
                new { expected = first.ResourceId, actual = plan.Signature, gameLog });
        string installedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gamePath));
        string recordingRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(first.GamePath));
        string[] archives = plan.ArchivePaths.Select(path => Path.Combine(installedRoot, Path.GetFileName(path))).ToArray();
        string[] missing = archives.Where(path => !File.Exists(path)).Concat(plan.ModPaths.Where(path => !File.Exists(path) && !Directory.Exists(path))).ToArray();
        if (missing.Length != 0) throw new MissingReplayInput("Recorded map archives or mods are missing.", new { missing });
        if (!string.Equals(installedRoot, recordingRoot, StringComparison.Ordinal))
            log = log.Select(line => line.Replace(recordingRoot + Path.DirectorySeparatorChar,
                installedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                .Replace(recordingRoot.Replace('\\', '/') + "/", installedRoot.Replace('\\', '/') + "/", StringComparison.OrdinalIgnoreCase)).ToArray();

        using var data = GameDataManager.OpenNavigationOnly(installedRoot, log, default);
        var scanner = new NearbyCameraScanner(data);
        var paths = new List<SpeedReplayPath>();
        var pathIndices = new Dictionary<string, int>(StringComparer.Ordinal);
        var samples = new List<SpeedReplaySample>();
        foreach (var frame in frames)
        {
            var row = frame.Row;
            if (row.Vehicle is not { IsFinite: true } vehicle || !row.IsVehicleUsable)
                throw Missing(frame, "Usable vehicle pose is required.");
            if (row.RouteAvailability is not (RouteAvailability.None or RouteAvailability.Available))
                throw Missing(frame, "A resolved SDK route or a confirmed no-route frame is required.");
            if (row.Sectors is not { Length: > 0 } sectors)
                throw Missing(frame, "Recorded map sector coverage is missing.");
            var observations = row.Cameras?.Where(camera => camera.Id == cameraId).Take(2).ToArray() ?? [];
            if (observations.Length > 1)
                throw new InvalidDataException($"{frame.File}:{frame.Line}: camera {cameraId} appears more than once.");
            var observation = observations.SingleOrDefault();
            if (observation is not { DirectionVerified: true, NonEnforcing: false })
                throw Missing(frame, "The selected calibrated camera is absent, unverified or non-enforcing.", new { cameraId });
            var camera = new MonitoredCamera(cameraId, observation.MonitoredPosition, observation.TravelDirection);
            var position = new Vector3((float)vehicle.X, (float)vehicle.Y, (float)vehicle.Z);
            var coverage = MapScanCoverage.FromRecordedSectors(position, sectors);
            var map = scanner.ReadNearby(position, coverage: coverage);
            using var source = new RoadPathSource(map, retry: false);
            var route = new RouteSnapshot(frame.Nodes!, row.Route.Revision, row.Route.Availability,
                row.Route.ReceivedAt, row.Route.MayBeTruncated);
            CameraSpeedStations? stations = null;
            IReadOnlyList<RouteEdge> localPath;
            if (observation.TriggerDistanceMeters > 0 && map.CameraProjections is { } index && map.SpeedLimits.SignProjections is { } signs)
            {
                var game = new GameDataSnapshot(vehicle, route, row.RouteAvailability, "replay", true);
                var query = CameraRouteQuery.Build(index, source, game);
                var target = query?.Events.FirstOrDefault(candidate =>
                    candidate.Camera.Id == cameraId && candidate.Along >= query.Along);
                if (query is null || target is null)
                    throw Missing(frame, "No camera event is ready on the recorded route.", new { cameraId });
                stations = SpeedLimitResolver.ReferenceStations(signs, query, target)
                    ?? throw Missing(frame, "The route camera entry is missing sign reference mileage.", new { cameraId });
                camera = new(cameraId, target.ActionPoint.Position, target.Camera.TravelDirection);
                localPath = query.Path;
            }
            else
            {
                var path = source.GetPath(position, vehicle.ForwardDirection, route, row.RouteAvailability);
                if (path.Count == 0)
                    throw Missing(frame, "No continuous road path could be restored at the recorded pose.",
                        new { nodeUids = route.Nodes.Take(8).Select(node => node.Uid), sectors, mapIssues = source.MapIssues.Take(4).Select(issue => issue.Reason) });
                localPath = LocalPath(path, position, camera.MonitoringPosition);
            }
            var speedPath = Capture(frame, map.SpeedLimits, localPath, position, vehicle.ForwardDirection, camera, stations);
            string signature = JsonSerializer.Serialize(speedPath, ReplayFixture.Json);
            if (pathIndices.TryAdd(signature, paths.Count)) paths.Add(speedPath);
            samples.Add(new(row.Sequence, position, vehicle.ForwardDirection, vehicle.CurrentSpeedLimitKph, camera, pathIndices[signature], stations));
        }
        return new(ReplayFixture.Schema, ReplayFixture.Speed, first.ResourceId, version + "+" + revision, paths.ToArray(), samples.ToArray());
    }

    private static IReadOnlyList<RouteEdge> LocalPath(IReadOnlyList<RouteEdge> path, Vector3 player, Vector3 monitor)
    {
        int first = path.Count, last = -1;
        for (int i = 0; i < path.Count; i++)
        {
            var edge = path[i];
            var points = edge.Points.Concat(edge.LanePaths.SelectMany(lane => lane.Points)).ToArray();
            var min = points.Aggregate(Vector3.Min);
            var max = points.Aggregate(Vector3.Max);
            double width = edge.ReferenceHalfWidthMeters is { } halfWidth && double.IsFinite(halfWidth)
                ? Math.Max(DirectedPathMatcher.DefaultHorizontalTolerance, halfWidth) : DirectedPathMatcher.DefaultHorizontalTolerance;
            bool MayProject(Vector3 point) => point.X >= min.X - width && point.X <= max.X + width
                && point.Z >= min.Z - width && point.Z <= max.Z + width;
            if (!MayProject(player) && !MayProject(monitor)) continue;
            first = Math.Min(first, i);
            last = i;
        }
        // Include neighbouring edges for the matcher's joint projection at a seam.
        int begin = Math.Max(0, first - 1);
        return last < 0 ? path : path.Skip(begin).Take(last + 2 - begin).ToArray();
    }

    private static SpeedReplayPath Capture(ReplayFrame frame, SpeedLimitData limits, IReadOnlyList<RouteEdge> path,
        Vector3 position, Vector3 heading, MonitoredCamera camera, CameraSpeedStations? stations)
    {
        if (limits.SignProjections is not { } signs || limits.RegionIndex is null || limits.Error is not null)
            throw Missing(frame, "The map does not provide speed-limit inputs.", new { limits.Error });

        var matcher = new DirectedPathMatcher();
        var start = stations is { } fixedStart ? (Visit: fixedStart.FirstVisit, Along: fixedStart.Start) : matcher.MatchVisit(position, heading, path);
        var end = stations is { } fixedEnd ? (Visit: fixedEnd.LastVisit, Along: fixedEnd.Goal) : matcher.MatchVisit(camera.MonitoringPosition, camera.TravelDirection, path);
        if (start is null || end is null)
            throw Missing(frame, "The recorded vehicle and monitor could not both be projected onto a restored path.", new { camera.Id });

        var edges = new List<SpeedReplayEdge>();
        double offset = 0;
        for (int visit = 0; visit < path.Count; visit++)
        {
            var edge = path[visit];
            bool fixedStation = signs.TryReference(edge, out var reference);
            double length = RouteGeometry.Length(edge);
            bool relevant = signs.FixedStations ? visit >= start.Value.Visit && visit <= end.Value.Visit
                : offset <= end.Value.Along + .01 && offset + length >= start.Value.Along - .01;
            offset += length;
            var metadata = relevant ? signs.Context(edge) : null;
            var country = metadata?.QueryCountry();
            bool contains = relevant && signs.Contains(edge);
            if (relevant && (!contains || metadata is null || country?.Issue is {} issue && issue is not UndeterminedRoadCountry))
                throw Missing(frame, "The restored path is missing speed-limit map data.",
                    new { edge.Id, edge.StartNodeUid, edge.EndNodeUid, issue = country?.Issue?.Reason });
            edges.Add(new(edge.Id, edge.StartNodeUid, edge.EndNodeUid, SampledGeometry.Expand(edge.Points), edge.SegmentStarts, edge.ReferenceHalfWidthMeters,
                edge.ObservedLane is { } observed ? ReplayLane.Capture(observed) : null,
                edge.LanePaths.Select(lane => new ReplayProjectionLane(ReplayLane.Capture(lane), null)).ToArray(),
                contains, contains ? signs.On(edge) : [], country?.Value, country?.Issue is UndeterminedRoadCountry,
                metadata?.ClassFor(edge), fixedStation, fixedStation ? new(SampledGeometry.Expand(reference.Points), reference.SegmentStarts) : null));
        }
        var keys = edges.Where(edge => edge.Country is not null)
            .SelectMany(edge => new[] { edge.Country + "/" + edge.SpeedClass, edge.Country + "/motorway" }).ToHashSet(StringComparer.Ordinal);
        var rules = limits.Limits.Where(pair => keys.Contains(pair.Key)).OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var points = edges.SelectMany(edge => edge.Points).Append(position).Append(camera.MonitoringPosition).ToArray();
        var min = points.Aggregate(Vector3.Min);
        var max = points.Aggregate(Vector3.Max);
        var regions = limits.Regions.Where(region => region.Points.Count > 0
            && region.Points.Min(point => point.X) <= max.X && region.Points.Max(point => point.X) >= min.X
            && region.Points.Min(point => point.Z) <= max.Z && region.Points.Max(point => point.Z) >= min.Z).ToArray();
        return new(edges.ToArray(), regions, rules);
    }

    private static MissingReplayInput Missing(ReplayFrame frame, string message, object? dependency = null)
        => new(message, new { frame.Recording, frame.Row.Sequence, frame.File, frame.Line, dependency });
}
