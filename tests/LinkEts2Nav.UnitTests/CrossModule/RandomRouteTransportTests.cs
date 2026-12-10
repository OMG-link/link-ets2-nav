using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "CrossModule")]
[Trait("Interface", "ReplayNavigation")]
[Trait("Interface", "RuntimeSpeechPlayback")]
public sealed class RandomRouteTransportTests
{
    private static readonly CancellationToken Token = TestContext.Current.CancellationToken;

    private sealed record Scene(NearbyMapSnapshot Map, RandomRouteStep[] Roads, ulong Start, ulong Goal);

    private static Scene MakeScene(bool train)
    {
        var map = new TruckLib.ScsMap.Map();
        var before = Road.Add(map, Vector3.Zero, new(0, 0, 1200), default);
        var after = Road.Add(map, new(10000, 0, 100), new(10000, 0, 1200), default);
        var a = FerryMapFixture.AddPort(map, before.ForwardNode, new(0, train ? -11 : 0, 1250), "port_a");
        var b = FerryMapFixture.AddPort(map, after.Node, new(10000, 0, 0), "port_b");
        a.TrainTransport = b.TrainTransport = train;
        var index = new FerryJourneyIndex(map, [("port_a", "port_b")]);
        FreeNavigationArea[] areas =
        [
            new(a.Prefab.Uid.ToString("X16"), [new(-50,0,1200),new(50,0,1200),new(50,0,1300),new(-50,0,1300)], [before.ForwardNode.Uid]),
            new(b.Prefab.Uid.ToString("X16"), [new(9950,0,-50),new(10050,0,-50),new(10050,0,120),new(9950,0,120)], [after.Node.Uid])
        ];
        return new(new(map, [], [], []) { Ferries = index, FreeNavigationAreas = train ? [] : areas },
            [Land(before, false), Land(after, false), Land(before, true), Land(after, true)],
            before.Node.Uid, after.ForwardNode.Uid);
    }

    private static RandomRouteStep Land(Road road, bool reverse)
    {
        var from = reverse ? road.ForwardNode : road.Node;
        var to = reverse ? road.Node : road.ForwardNode;
        double length = Vector3.Distance(from.Position, to.Position);
        // A simple native polyline keeps this fixture independent of road-look data.
        return new(road.Uid, from.Uid, to.Uid, 0, 0, 1, 1, length, null,
            new(road.Uid, from.Uid, to.Uid, 0, 0, 0, 0, 1, 1, [0], [from.Position, to.Position], length));
    }

    private static RandomRoute Route(Scene scene) => Assert.IsType<RandomRoute>(new RandomRouteSampler(scene.Map.Map,
        CompanyPlaceIndex.Empty, scene.Roads, Token, scene.Map.Ferries).Find(scene.Start, scene.Goal, Token));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplayUsesStationPositionsAndRestoresTheSameJourney(bool train)
    {
        var scene = MakeScene(train);
        var input = RandomRouteAudit.BuildInput(Route(scene), 1, 1, false, false, scene.Map, 1, Token);
        var result = Replay(input, scene.Map);
        Assert.Single(result.Arrivals);
        Assert.Equal(input.Frames, result.Seen);
        Assert.Equal(1, result.Spoken.Count(text => text.StartsWith("\u51c6\u5907\u51fa\u53d1", StringComparison.Ordinal)));
        Assert.DoesNotContain(result.Spoken, text => text.StartsWith("\u91cd\u65b0\u89c4\u5212", StringComparison.Ordinal));
        Assert.Equal(!train, result.Spoken.Any(text => text.Contains("\u7801\u5934", StringComparison.Ordinal)));
        Assert.Contains(result.Spoken, text => text.Contains("\u5230\u8fbe", StringComparison.Ordinal));

        var wrongChannel = input.Frames.Select(frame => frame.Signal is {} signal ? frame with
        {
            Signal = signal with { Kind = train ? TransportKind.Ferry : TransportKind.Train }
        } : frame).ToArray();
        Assert.Equal(result.Arrivals, Replay(input with { Frames = wrongChannel }, scene.Map).Arrivals);
        var wrongStation = input.Frames.Select(frame => frame.Signal is {} signal ? frame with
        {
            Signal = signal with { Source = signal.Target, Target = signal.Source }
        } : frame).ToArray();
        Assert.Equal(result.Arrivals, Replay(input with { Frames = wrongStation }, scene.Map).Arrivals);
        var stationStart = Replay(RandomRouteAudit.FromFirstStation(input), scene.Map);
        Assert.Equal(result.Arrivals, stationStart.Arrivals);
        Assert.Contains(stationStart.Spoken, text => text.EndsWith("导航结束。", StringComparison.Ordinal));
    }

    [Fact]
    public void ReplayContinuesTheJourneyThroughSuccessiveFerryAndTrainConnections()
    {
        var native = new TruckLib.ScsMap.Map();
        var start = Road.Add(native, Vector3.Zero, new(0, 0, 1200), default);
        var bridge = Road.Add(native, new(10000, 0, 100), new(10000, 0, 1200), default);
        var finish = Road.Add(native, new(20000, 0, 100), new(20000, 0, 1200), default);
        FerryMapFixture.AddPort(native, start.ForwardNode, new(0, 0, 1250), "a");
        FerryMapFixture.AddPort(native, bridge.Node, new(10000, 0, 0), "b");
        FerryMapFixture.AddPort(native, bridge.ForwardNode, new(10000, 0, 1250), "c").TrainTransport = true;
        FerryMapFixture.AddPort(native, finish.Node, new(20000, 0, 0), "d").TrainTransport = true;
        var index = new FerryJourneyIndex(native, [("a", "b"), ("c", "d")]);
        var sampler = new RandomRouteSampler(native, CompanyPlaceIndex.Empty,
            [Land(start, false), Land(bridge, false), Land(finish, false)], Token, index);
        var route = Assert.IsType<RandomRoute>(sampler.Find(start.Node.Uid, finish.ForwardNode.Uid, Token));
        Assert.Equal(new[] { ("a", "b"), ("c", "d") },
            route.Steps.Select(step => step.Transport).OfType<FerryRouteLeg>().Select(leg => (leg.Source.Id, leg.Target.Id)));
        var map = new NearbyMapSnapshot(native, [], [], []) { Ferries = index };
        var input = RandomRouteAudit.BuildInput(route, 1, 1, false, false, map, 1, Token);
        var result = Replay(input, map);
        Assert.Equal(2, result.Arrivals.Count);
        Assert.Single(result.Spoken, text => text.StartsWith("\u51c6\u5907\u51fa\u53d1", StringComparison.Ordinal));
    }

    [Fact]
    public void CachedBatchDeliversTransportFramesToNavigationInOriginalOrder()
    {
        var ferry = MakeScene(false);
        var train = MakeScene(true);
        var land = new RandomRoute(ferry.Start, ferry.Roads[0].To, [ferry.Roads[0]]);
        RandomRouteInput Input(Scene scene, RandomRoute route, int index) =>
            RandomRouteAudit.BuildInput(route, index, index, false, false, scene.Map, 1, Token);
        var bad = Input(train, Route(train), 4);
        bad = bad with { Frames = bad.Frames.Select(frame => frame.Arrival ? frame with { X = frame.X + 1000 } : frame).ToArray() };
        RandomRouteInput[] batch = [Input(ferry, land, 1), Input(ferry, Route(ferry), 2), Input(train, Route(train), 3), bad,
            Input(ferry, land, 5)];
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(directory.FullName, "routes.json");
            var mount = new GameDatasetIdentity.StrictIdentity("1.62.3.3", GameDatasetIdentity.DefaultMap, [new("base.scs", "A"), new("dlc.scs", "B")], []);
            RandomRouteCache.Write(path, mount, 17001, batch, Token);
            var (seed, read) = RandomRouteCache.Read(path, mount, batch.Length, Token);
            Assert.Equal(17001, seed);
            Assert.Equal(batch.Length, read.Length);
            for (int i = 0; i < read.Length; i++)
            {
                var map = i is 2 or 3 ? train.Map : ferry.Map;
                if (i == 3)
                {
                    Assert.Equal(batch[i].Frames, read[i].Frames);
                    var failure = Assert.Throws<InvalidDataException>(() => Replay(read[i], map));
                    Assert.Contains("arrival was not confirmed", failure.Message);
                    continue;
                }

                var original = Replay(batch[i], map);
                var cached = Replay(read[i], map);
                Assert.Equal(original.Seen, cached.Seen);
                Assert.Equal(original.Spoken, cached.Spoken);
                Assert.Equal(i is 1 or 2 ? 1 : 0, cached.Arrivals.Count);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static (List<RouteReplayFrame> Seen, List<object> Arrivals, string[] Spoken) Replay(RandomRouteInput input, NearbyMapSnapshot map)
    {
        var estimator = new RouteJourneyEstimator(map.Map, (_, _) => new(80, "fixture"), 1, map.Ferries);
        var played = new List<object>();
        var cues = new List<SpeechUtterance>();
        var arrivals = new List<object>();
        var seen = new List<RouteReplayFrame>();
        foreach (var _ in RandomRouteAudit.Replay(input, map, estimator, 1, played, cues, arrivals, false, seen.Add, Token)) { }
        return (seen, arrivals, cues.Select(cue => cue.Text).ToArray());
    }
}
