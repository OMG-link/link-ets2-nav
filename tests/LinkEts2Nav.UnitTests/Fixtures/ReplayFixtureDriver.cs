using System.Text.Json;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Probe;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

internal static class ReplayFixtureDriver
{
    private static T Read<T>(string file, string component, Func<T, int> schema, Func<T, string> target)
    {
        using var stream = typeof(ReplayFixtureDriver).Assembly.GetManifestResourceStream("ReplayFixtures/" + file)
            ?? throw new InvalidDataException($"Replay fixture not embedded: {file}.");
        var fixture = JsonSerializer.Deserialize<T>(stream, ReplayFixture.Json);
        if (fixture is null || schema(fixture) != ReplayFixture.Schema || target(fixture) != component)
            throw new InvalidDataException($"Unexpected replay fixture schema or component: {file}.");
        return fixture;
    }

    public static IEnumerable<(long Frame, RouteSnapshot Route)> ParseRoutes(string file)
    {
        var fixture = Read<IngressReplayFixture>(file, ReplayFixture.Ingress, f => f.Schema, f => f.Component);
        foreach (var sample in fixture.Samples)
            yield return (sample.Frame, RouteSnapshot.Parse(fixture.NodeLists[sample.Nodes], sample.ReceivedAt));
    }

    public static IEnumerable<(long Frame, SpeedLimitResult Limit)> ResolveSpeedLimits(string file, Action<MapQueryIssue>? reportIssue = null)
    {
        var fixture = Read<SpeedReplayFixture>(file, ReplayFixture.Speed, f => f.Schema, f => f.Component);
        using var map = new RoadPathSource(new TruckLib.ScsMap.Map(), reportMapIssue: reportIssue);
        var paths = fixture.Paths.Select(path => RestorePath(path, map)).ToArray();
        var matcher = new DirectedPathMatcher();
        foreach (var sample in fixture.Samples)
        {
            var (resolver, path, reference) = paths[sample.Path];
            int? playerVisit = sample.Stations?.FirstVisit ?? matcher.LocateVisit(sample.Position, sample.Heading, path);
            int? cameraVisit = sample.Stations?.LastVisit ??
                matcher.LocateVisit(sample.Camera.MonitoringPosition, sample.Camera.TravelDirection, path);
            var player = reference.Project(playerVisit, sample.Position);
            var monitor = reference.Project(cameraVisit, sample.Camera.MonitoringPosition);
            if (player is null || monitor is null)
                throw new InvalidDataException($"Frame {sample.Frame} has no directed player or camera reference.");

            double goal = monitor.Along;
            if (sample.Stations is { } stations)
            {
                player = player with { SegmentAlong = stations.Start - reference.Starts[player.Visit] };
                goal = stations.Goal;
            }
            var entry = new CameraCrossing(sample.Camera.MonitoringPosition, goal - reference.Starts[monitor.Visit],
                monitor.Segment, monitor.Fraction);
            var camera = new CameraObservation(sample.Camera.Id, entry.Position, entry.Position, sample.Camera.TravelDirection,
                true, "", "");
            var target = new CameraRouteEvent(monitor.Visit, reference.Route[monitor.Visit], camera,
                entry, CameraActionPoint.AtEntry(entry), goal);
            var vehicle = new VehicleSnapshot(sample.Position.X, sample.Position.Y, sample.Position.Z, 0, 0, 0,
                true, false, 0, default) { CurrentSpeedLimitKph = sample.SdkKph };
            var snapshot = new GameDataSnapshot(vehicle, RouteSnapshot.Parse([], default), RouteAvailability.Available, "replay", true);
            yield return (sample.Frame, resolver.ResolveCameraEvent(snapshot, player, target));
        }
    }

    private static (SpeedLimitResolver Resolver, RouteEdge[] Path, RouteReferenceStructure Reference) RestorePath(SpeedReplayPath path, RoadPathSource map)
    {
        var geometry = path.Edges.Select(edge => new RouteEdge(edge.Id, edge.Start, edge.End, edge.Points)
        {
            SegmentStarts = edge.SegmentStarts,
            ReferenceHalfWidthMeters = edge.HalfWidth,
            ObservedLane = edge.ObservedLane?.Restore(),
            LanePaths = edge.ProjectionLanes.Select(lane => lane.Lane.Restore()).ToArray()
        }).ToArray();
        var projections = new Dictionary<LimitEdgeKey, DirectedSignEvents>();
        var metadata = new Dictionary<LimitEdgeKey, RoadSpeedContext?>();
        foreach (var group in geometry.Zip(path.Edges)
            .Where(pair => pair.Second.HasSignProjection).GroupBy(pair => LimitEdgeKey.Of(pair.First)))
        {
            var (road, input) = group.First();
            metadata.Add(group.Key, new(road, input.SpeedClass) { Country = input.Country, CountryUncertain = input.CountryUncertain });
            var events = new DirectedSignEvents(group.Select(pair => pair.First.ObservedLane).OfType<PrefabLanePath>().ToArray());
            foreach (var (sign, lane) in group.SelectMany(pair => pair.Second.Signs.Select(sign => (sign, pair.First.ObservedLane))).Distinct())
                events.Add(sign, lane);
            if (input.FixedSignStations)
                events.UseRouteReference(input.Reference is { } reference
                    ? road with { Points = reference.Points, SegmentStarts = reference.SegmentStarts }
                    : road);
            events.Sort();
            projections.Add(group.Key, events);
        }
        var data = new RoadTrafficRuleData(new Dictionary<ulong, RoadSpeedContext>(), [], path.Regions, path.Limits, null)
        {
            SignProjections = new(projections, metadata),
            RegionIndex = new(path.Regions)
        };
        var routeReference = new RouteReferenceStructure(geometry.Select(data.SignProjections.ReferenceOrOriginal).ToArray());
        return (new(data, map), geometry, routeReference);
    }
}
