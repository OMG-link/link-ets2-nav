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
        foreach (var sample in fixture.Samples)
        {
            var (resolver, path) = paths[sample.Path];
            yield return (sample.Frame, sample.Stations is { } stations
                ? resolver.ResolveOnStations(sample.Position, sample.SdkKph, sample.Camera, path, stations)
                : resolver.ResolveOnPath(sample.Position, sample.Heading, sample.SdkKph, sample.Camera, path));
        }
    }

    private static (SpeedLimitResolver Resolver, RouteEdge[] Path) RestorePath(SpeedReplayPath path, RoadPathSource map)
    {
        var geometry = path.Edges.Select(edge => new RouteEdge(edge.Id, edge.Start, edge.End, edge.Points)
        {
            SegmentStarts = edge.SegmentStarts,
            ReferenceHalfWidthMeters = edge.HalfWidth,
            ObservedLane = edge.ObservedLane?.Restore(),
            ProjectionLanes = edge.ProjectionLanes.Select(lane => (lane.Lane.Restore(), lane.Stations)).ToArray()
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
                    ? road with { Points = reference.Points, SegmentStarts = reference.SegmentStarts, ProjectionLanes = [] }
                    : road);
            events.Sort();
            projections.Add(group.Key, events);
        }
        var data = new SpeedLimitData(new Dictionary<ulong, RoadSpeedContext>(), [], path.Regions, path.Limits, null)
        {
            SignProjections = new(projections, metadata),
            RegionIndex = new(path.Regions)
        };
        return (new(data, map), geometry);
    }
}
