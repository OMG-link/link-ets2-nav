using LinkEts2Nav.Map;
using System.Numerics;
using TruckLib.ScsMap;
using NativeMap = TruckLib.ScsMap.Map;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "RouteGeometry")]
public sealed class RandomRouteSamplerTests
{
    private static Node Candidate(NativeMap map, ulong uid, Prefab? yard = null)
    {
        var node = new Node { Uid = uid };
        var first = yard ?? new Prefab { Uid = uid * 10, ShowInUiMap = true };
        var second = new Prefab { Uid = uid * 10 + 1, ShowInUiMap = true };
        first.Nodes.Add(node);
        second.Nodes.Add(node);
        node.BackwardItem = first;
        node.ForwardItem = second;
        map.Nodes.Add(uid, node);
        map.MapItems.TryAdd(first.Uid, first);
        map.MapItems.Add(second.Uid, second);
        return node;
    }

    private static CompanyPlaceIndex Companies(NativeMap map, ulong yard, string? name = null) =>
        new([new(1000, yard, "company", "", name)], map.MapItems.Values.OfType<Prefab>());

    private static RandomRouteStep Edge(ulong owner, ulong from, ulong to, double length = 1, int entry = 0, int exit = 0) =>
        new(owner, from, to, entry, exit, 2, 2, length, null, null);

    [Fact]
    public void EndpointRequiresTwoDistinctResolvedVisibleNativeItemsAndOwnershipDoesNotRequireAName()
    {
        var map = new NativeMap();
        var yard = new Prefab { Uid = 990, ShowInUiMap = true };
        Candidate(map, 1, yard);
        Candidate(map, 2);
        var hidden = Candidate(map, 3);
        ((Prefab)hidden.ForwardItem).ShowInUiMap = false;
        var missing = Candidate(map, 4);
        map.MapItems.Remove(missing.BackwardItem.Uid);
        var duplicate = Candidate(map, 5);
        duplicate.ForwardItem = duplicate.BackwardItem;
        Candidate(map, 6).BackwardItem = null;

        var unnamed = Companies(map, yard.Uid);
        var sampler = new RandomRouteSampler(map, unnamed, [Edge(20, 1, 2)]);
        Assert.Equal(1, sampler.CompanyNodes);
        Assert.Equal(1, sampler.OrdinaryNodes);
        Assert.True(sampler.IsCompany(1));
        Assert.Null(unnamed.AtTerminal(1));
        Assert.Equal("Yard", Companies(map, yard.Uid, "Yard").AtTerminal(1)?.DisplayName);

        var withoutCompanies = new RandomRouteSampler(map, CompanyPlaceIndex.Empty, []);
        Assert.Throws<InvalidOperationException>(() => withoutCompanies.Next(new Random(1), TestContext.Current.CancellationToken));
        var disconnected = new RandomRouteSampler(map, unnamed, []);
        Assert.Throws<InvalidOperationException>(() => disconnected.Next(new Random(1), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void RetriesTheEntirePairAndReturnsTheStableShortestLaneCompatibleDirectedRoute()
    {
        var map = new NativeMap();
        var yard = new Prefab { Uid = 990, ShowInUiMap = true };
        Candidate(map, 1, yard);
        Candidate(map, 2);
        Candidate(map, 3, yard);
        var edges = new[] {
            Edge(101, 1, 4, 1, exit: 0) with
            {
                Lane = new(101, 1, 4, 0, 0, 0, 0, 2, 2, [0], [new(0, 0, -1), Vector3.Zero], 1)
            },
            Edge(102, 4, 2, 1, entry: 1) with
            {
                Lane = new(102, 4, 2, 1, 0, 1, 0, 2, 2, [0], [new(4, 0, 0), new(4, 0, 1)], 1)
            },
            Edge(103, 1, 5, 3), Edge(104, 5, 2, 4),
            Edge(105, 1, 6, 3), Edge(106, 6, 2, 4), Edge(107, 1, 2, 8)
        };
        var sampler = new RandomRouteSampler(map, Companies(map, yard.Uid), edges.Reverse());
        // 1 -> 1 is rejected, 2 -> 1 is unreachable, and the final fresh draw is 1 -> 2.
        var random = new DrawSequence(0, 0, 0, 0, 9, 0, 0, 0, 0, 0, 9, 0);
        var route = sampler.Next(random, TestContext.Current.CancellationToken);
        Assert.Equal(1UL, route.Start);
        Assert.Equal(2UL, route.Goal);
        Assert.Equal(7, route.Meters);
        Assert.Equal(new ulong[] { 103, 104 }, route.Steps.Select(step => step.Owner));
        Assert.Equal(new RandomRouteDraws(2, 1, 2, 1, 1, 1), sampler.Draws);
        Assert.Null(sampler.Find(2, 1, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void OrdinaryRoadConnectionsIgnoreLaneCountsAndOrdersAtSharedNodes()
    {
        var map = new NativeMap();
        var road = Road.Add(map, Vector3.Zero, new(100, 0, 0), default);
        var next = road.Append(new(200, 0, 0));
        var start = road.Node.Uid;
        var seam = road.ForwardNode.Uid;
        var goal = next.ForwardNode.Uid;
        const ulong destination = 3000;
        var steps = new[]
        {
            new RandomRouteStep(road.Uid, start, seam, 2, 2, 3, 3, 100, road, null),
            new RandomRouteStep(next.Uid, seam, goal, 0, 0, 2, 2, 100, next, null),
            Edge(3001, goal, destination, entry: 1) with
            {
                Inputs = 4,
                Lane = new(3001, goal, destination, 1, 0, 1, 0, 4, 1, [0], [new(200, 0, 0), new(201, 0, 0)], 1)
            }
        };
        var sampler = new RandomRouteSampler(map, CompanyPlaceIndex.Empty, steps);
        var token = TestContext.Current.CancellationToken;
        var route = Assert.IsType<RandomRoute>(sampler.Find(start, destination, token));
        Assert.Equal(steps, route.Steps);
        Assert.Null(sampler.Find(goal, start, token));
    }

    [Fact]
    public void SeedReplaysTheSameRoutePrefixAndBothEndpointDrawsHaveTheSameDistribution()
    {
        var map = new NativeMap();
        var yard = new Prefab { Uid = 990, ShowInUiMap = true };
        for (ulong uid = 1; uid <= 6; uid++) Candidate(map, uid, uid <= 3 ? yard : null);
        var edges = from a in map.Nodes.Keys from b in map.Nodes.Keys
                    where a != b select Edge(a * 10 + b, a, b);
        var places = Companies(map, yard.Uid);
        var first = new RandomRouteSampler(map, places, edges);
        var second = new RandomRouteSampler(map, places, edges.Reverse());
        var aRandom = new Random(6681);
        var bRandom = new Random(6681);
        int[] startCounts = new int[7];
        var token = TestContext.Current.CancellationToken;
        for (int i = 0; i < 10_000; i++)
        {
            var a = first.Next(aRandom, token);
            if (i < 100)
            {
                var b = second.Next(bRandom, token);
                Assert.Equal((a.Start, a.Goal), (b.Start, b.Goal));
                Assert.Equal(a.Steps, b.Steps);
            }
            startCounts[a.Start]++;
        }
        var draws = first.Draws;
        Assert.InRange((double)draws.CompanyStarts / draws.Draws, .89, .91);
        Assert.InRange((double)draws.CompanyGoals / draws.Draws, .89, .91);
        Assert.InRange((double)startCounts[1] / startCounts[2], .9, 1.1);
        Assert.InRange((double)startCounts[4] / startCounts[5], .8, 1.2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectedTransferKeepsBothStationsAndCompetesWithLegalLandRoutes(bool train)
    {
        var map = new NativeMap();
        var before = Road.Add(map, Vector3.Zero, new(0, 0, 1200), default);
        var after = Road.Add(map, new(10000, 0, 100), new(10000, 0, 1200), default);
        var source = FerryMapFixture.AddPort(map, before.ForwardNode, new(0, 0, 1250), "port_a");
        var target = FerryMapFixture.AddPort(map, after.Node, new(10000, 0, 0), "port_b");
        source.TrainTransport = target.TrainTransport = train;
        var index = new FerryJourneyIndex(map, [("port_a", "port_b")]);
        ulong start = before.Node.Uid, entry = before.ForwardNode.Uid, exit = after.Node.Uid, goal = after.ForwardNode.Uid;
        RandomRouteStep[] land =
        [
            Edge(before.Uid, start, entry, before.Length), Edge(before.Uid, entry, start, before.Length),
            Edge(after.Uid, exit, goal, after.Length), Edge(after.Uid, goal, exit, after.Length)
        ];
        var token = TestContext.Current.CancellationToken;
        var sampler = new RandomRouteSampler(map, CompanyPlaceIndex.Empty, land, token, index);
        var route = Assert.IsType<RandomRoute>(sampler.Find(start, goal, token));
        Assert.Equal(new[] { start, entry, source.Node.Uid, target.Node.Uid, exit, goal },
            route.Steps.Select(step => step.From).Append(route.Goal));
        Assert.Equal(train, Assert.Single(route.Steps, step => step.Transport is not null).Transport!.Source.Train);
        Assert.Null(sampler.Find(goal, start, token));
        Assert.Null(new RandomRouteSampler(map, CompanyPlaceIndex.Empty, land, token).Find(start, goal, token));

        var shorter = Edge(900, start, goal, route.Meters - 1);
        sampler = new(map, CompanyPlaceIndex.Empty, land.Append(shorter), token, index);
        Assert.Same(shorter, Assert.Single(sampler.Find(start, goal, token)!.Steps));
    }

    private sealed class DrawSequence(params int[] choices) : Random
    {
        private int next;
        public override int Next(int maxValue)
        {
            int value = choices[next++];
            Assert.InRange(value, 0, maxValue - 1);
            return value;
        }
    }
}
