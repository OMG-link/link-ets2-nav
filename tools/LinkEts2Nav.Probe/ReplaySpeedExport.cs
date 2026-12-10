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
        string mountedSignature = plan.Signature;
        if (plan.ArchivePaths.Count == 0 || mountedSignature != first.ResourceId)
            throw new MissingReplayInput("The game log does not reproduce the recorded map resource signature.",
                new { expected = first.ResourceId, actual = mountedSignature, gameLog });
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
        var scanner = new MapWindowScanner(data);
        var paths = new List<SpeedReplayPath>();
        var pathIndices = new Dictionary<string, int>(StringComparer.Ordinal);
        var samples = new List<SpeedReplaySample>();
        using var navigation = new NavigationRuntime();
        var matcher = new DirectedPathMatcher();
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
            if (observation is not { DirectionVerified: true })
                throw Missing(frame, "The selected calibrated camera is absent, unverified or non-enforcing.", new { cameraId });
            var camera = new MonitoredCamera(cameraId, observation.MonitoredPosition, observation.TravelDirection);
            var position = new Vector3((float)vehicle.X, (float)vehicle.Y, (float)vehicle.Z);
            var coverage = MapScanCoverage.FromRecordedSectors(position, sectors);
            var map = scanner.ReadNearby(position, coverage: coverage);
            var route = new RouteSnapshot(frame.Nodes!, row.Route.Revision, row.Route.Availability,
                row.Route.ReceivedAt, row.Route.MayBeTruncated);
            var game = new GameDataSnapshot(vehicle, route, row.RouteAvailability, row.SessionId, true);
            navigation.ProcessFrame(game, map, row.UpdatedAt);
            CameraSpeedStations? stations = null;
            IReadOnlyList<RouteEdge> localPath;
            if (observation.TriggerDistanceMeters > 0 && map.CameraProjections is not null && map.RoadTrafficRules.SignProjections is { } signs)
            {
                var query = navigation.CameraQuery;
                var target = query?.Events.FirstOrDefault(candidate =>
                    candidate.Camera.Id == cameraId && candidate.Along >= query.Along);
                if (query is null || target is null)
                    throw Missing(frame, "No camera event is ready on the recorded route.", new { cameraId });
                stations = SpeedLimitResolver.ReferenceStations(signs, query.Player, target)
                    ?? throw Missing(frame, "The route camera entry is missing sign reference mileage.", new { cameraId });
                camera = new(cameraId, target.ActionPoint.Position, target.Camera.TravelDirection);
                localPath = query.Path;
            }
            else
            {
                if (navigation.ReferenceProjection is not { } placed)
                    throw Missing(frame, "No continuous road path could be restored at the recorded pose.",
                        new { nodeUids = route.Nodes.Take(8).Select(node => node.Uid), sectors });
                localPath = placed.Structure.Route;
                if (matcher.LocateVisit(camera.MonitoringPosition, camera.TravelDirection, localPath) is not { } visit
                    || placed.Structure.Project(visit, camera.MonitoringPosition) is not { } action || action.Along < placed.Along)
                    throw Missing(frame, "The recorded camera did not match the confirmed forward path.", new { cameraId });
                stations = new(placed.Visit, placed.Along, action.Visit, action.Along);
            }
            var speedPath = Capture(frame, map.RoadTrafficRules, localPath, position, camera, stations.Value);
            string signature = JsonSerializer.Serialize(speedPath, ReplayFixture.Json);
            if (pathIndices.TryAdd(signature, paths.Count)) paths.Add(speedPath);
            samples.Add(new(row.Sequence, position, vehicle.ForwardDirection, vehicle.CurrentSpeedLimitKph, camera, pathIndices[signature], stations));
        }
        return new(ReplayFixture.Schema, ReplayFixture.Speed, first.ResourceId, version + "+" + revision, paths.ToArray(), samples.ToArray());
    }

    private static SpeedReplayPath Capture(ReplayFrame frame, RoadTrafficRuleData limits, IReadOnlyList<RouteEdge> path,
        Vector3 position, MonitoredCamera camera, CameraSpeedStations stations)
    {
        if (limits.SignProjections is not { } signs || limits.RegionIndex is null || limits.Error is not null)
            throw Missing(frame, "The map does not provide speed-limit inputs.", new { limits.Error });

        var edges = new List<SpeedReplayEdge>();
        for (int visit = 0; visit < path.Count; visit++)
        {
            var edge = path[visit];
            bool fixedStation = signs.TryReference(edge, out _);
            bool relevant = visit >= stations.FirstVisit && visit <= stations.LastVisit;
            var metadata = relevant ? signs.Context(edge) : null;
            var country = metadata?.QueryCountry();
            bool contains = relevant && signs.Contains(edge);
            if (relevant && (!contains || metadata is null || country?.Issue is {} issue && issue is not UndeterminedRoadCountry))
                throw Missing(frame, "The restored path is missing speed-limit map data.",
                    new { edge.Id, edge.StartNodeUid, edge.EndNodeUid, issue = country?.Issue?.Reason });
            edges.Add(new(edge.Id, edge.StartNodeUid, edge.EndNodeUid, SampledGeometry.Expand(edge.Points), edge.SegmentStarts, edge.ReferenceHalfWidthMeters,
                edge.ObservedLane is { } observed ? ReplayLane.Capture(observed) : null,
                edge.LanePaths.Select(lane => new ReplayProjectionLane(ReplayLane.Capture(lane), null)).ToArray(),
                contains, contains ? signs.OnReference(edge) : [], country?.Value, country?.Issue is UndeterminedRoadCountry,
                metadata?.ClassFor(edge), fixedStation, fixedStation ? new(SampledGeometry.Expand(edge.Points), edge.SegmentStarts) : null));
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
