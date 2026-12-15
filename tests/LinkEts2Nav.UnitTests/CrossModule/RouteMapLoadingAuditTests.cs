using System.Numerics;
using System.Text.Json;
using LinkEts2Nav.Map;
using LinkEts2Nav.Probe;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "CrossModule")]
public sealed class RouteMapLoadingAuditTests
{
    [Fact]
    public void AFixedRoadMatchesAcrossLoadModesAndRepeatsWithFreshDatasets()
    {
        using var fixture = new Fixture();
        using var first = fixture.Run("first", 0);
        using var second = fixture.Run("second", 0);

        var original = first.RootElement;
        var repeated = second.RootElement;
        Assert.Equal(original.GetProperty("inputSha256").GetString(), repeated.GetProperty("inputSha256").GetString());
        Assert.Null(original.GetProperty("firstDifference").GetString());
        var route = original.GetProperty("routes")[0];
        var duplicate = repeated.GetProperty("routes")[0];
        foreach (string side in new[] { "fullMap", "perRoute" })
        {
            var result = route.GetProperty(side);
            Assert.Equal(0, result.GetProperty("initialLoadedSectors").GetInt32());
            Assert.Equal(2, result.GetProperty("completedFrames").GetInt32());
            Assert.Equal(result.GetProperty("frameDigest").GetString(), duplicate.GetProperty(side).GetProperty("frameDigest").GetString());
        }
        Assert.Equal(4, Assert.Single(route.GetProperty("sectorsAvoided").EnumerateArray()).GetProperty("x").GetInt32());
        Assert.Contains(original.GetProperty("indexPreparation").EnumerateArray(), item =>
            item.GetProperty("phase").GetString() == "uidIndex");
        Assert.Empty(repeated.GetProperty("indexPreparation").EnumerateArray().Where(item =>
            item.GetProperty("phase").GetString() == "uidIndex"));
        Assert.Equal(fixture.OriginalCache, File.ReadAllBytes(fixture.CachePath));
    }

    [Fact]
    public void AReadFailureBeforeTheFirstFrameStillWritesTheAttemptAndReturnsFailure()
    {
        using var fixture = new Fixture(corrupt: true);
        using var report = fixture.Run("failed", 1);
        var result = report.RootElement;
        Assert.False(result.GetProperty("passed").GetBoolean());
        Assert.Equal("associationIndex", result.GetProperty("indexPreparationFailure").GetProperty("phase").GetString());
        Assert.Contains(result.GetProperty("indexPreparation").EnumerateArray(), item =>
            item.GetProperty("observation").GetProperty("failure").ValueKind == JsonValueKind.String);
        Assert.Empty(result.GetProperty("routes").EnumerateArray());
    }

    [Fact]
    public void ReplayLoadsNavigationRequestedObjectsBetweenInputFrames()
    {
        using var fixture = new Fixture();
        using var data = fixture.CreateDataset();
        var scanner = new MapWindowScanner(data);
        var token = TestContext.Current.CancellationToken;
        var position = new Vector3(120, 0, 100);
        NearbyMapSnapshot ReadSector(int x) => scanner.ReadNearby(position, cancellationToken: token,
            coverage: MapScanCoverage.FromRecordedSectors(position, [new(x, 0)]));
        var starting = ReadSector(1);
        var estimator = new RouteJourneyEstimator(data.Map, data.RoadCategoryLimit);
        var observations = new List<RandomRouteAudit.FrameEvidence>();
        int loads = 0;
        var diagnostics = new RandomRouteAudit.ReplayDiagnostics(observations.Add, (map, keys) =>
        {
            loads++;
            Assert.Single(observations);
            Assert.Same(starting.Map, map.Map);
            Assert.Contains(keys, key => key.Uid == fixture.Input.Nodes[0].Uid && key.Kind == MapObjectKind.Node);
            return ReadSector(0);
        });

        var completed = RandomRouteAudit.Replay(fixture.Input, starting, estimator, 1, [], [], [],
            sampleStates: false, observeFrame: _ => { }, token, diagnostics: diagnostics).ToArray();

        Assert.Equal(1, loads);
        Assert.Equal(2, completed.Length);
        Assert.Null(observations[0].Projection);
        Assert.NotNull(observations[1].Projection);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "route-loading-comparison-" + Guid.NewGuid().ToString("N"));
        private readonly CancellationToken token = TestContext.Current.CancellationToken;
        private readonly GameDatasetIdentity.StrictIdentity identity = new("fixture", "/map/europe.mbd", [], []);
        internal string CachePath => Path.Combine(root, "route-cache.json");
        internal byte[] OriginalCache { get; }
        internal RandomRouteInput Input { get; }
        internal GameDataManager CreateDataset() => new(new FixtureMapFiles(root));

        internal Fixture(bool corrupt = false)
        {
            var map = new TruckLib.ScsMap.Map();
            var road = Road.Add(map, new(100, 0, 100), new(200, 0, 100), default);
            var unrelated = Road.Add(map, new(16100, 0, 100), new(16200, 0, 100), default);
            road.RoadType = unrelated.RoadType = "test";
            map.Save(Path.Combine(root, "map"), "europe");
            Directory.CreateDirectory(Path.Combine(root, "def", "world"));
            File.WriteAllText(Path.Combine(root, "def", "world", "road_look.sii"),
                "SiiNunit { road_look : road.test { lanes_left[]: traffic_lane.local lanes_right[]: traffic_lane.local } }");
            File.WriteAllText(Path.Combine(root, "def", "world", "traffic_lane.sii"),
                "SiiNunit { traffic_lane_data : traffic_lane.local { speed_class: local_road } }");
            if (corrupt)
            {
                var files = Directory.GetFiles(Path.Combine(root, "map", "europe"), "*.base");
                File.WriteAllBytes(files[0], []);
            }

            ulong from = road.Node.Uid, to = road.ForwardNode.Uid;
            Input = new RandomRouteInput(1, 1, false, false, [new(from, 100, 10), new(to, 0, 0)],
                [new(road.Uid, from, to, "road", 0, 0, 1, 1, 100, null, true, 0, 0, null)],
                [new(0, .2, 0, 2, 0, 120, 0, 100, -.25, 12, 80),
                    new(0, .8, 0, 2, TimeSpan.FromSeconds(5).Ticks, 180, 0, 100, -.25, 12, 20)]);
            RandomRouteCache.Write(CachePath, identity, 1, [Input], token);
            OriginalCache = File.ReadAllBytes(CachePath);
        }

        internal JsonDocument Run(string name, int expectedCode)
        {
            string report = Path.Combine(root, name + ".json");
            int code = RouteMapLoadingAudit.Run(CreateDataset, CreateDataset, new(CachePath, identity, true), 1, report, token,
                data => NavigationSectorIndex.OpenOrBuild(data.SequentialMapReads(), data.MapPath, Path.Combine(root, "uid.bin"), token, data));
            byte[] bytes = File.ReadAllBytes(report);
            Assert.True(expectedCode == code, System.Text.Encoding.UTF8.GetString(bytes));
            return JsonDocument.Parse(bytes);
        }

        public void Dispose() => Directory.Delete(root, recursive: true);
    }
}
