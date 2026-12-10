using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Maneuvers")]
public sealed class TollApproachTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);
    private const string TollAsset = "/prefab2/tollgate/plaza.ppd";
    private static Vector3 P(float x, float z = 0) => new(x, 0, z);

    private static (RouteEdge Edge, TollGateMap Map) Plaza(bool bypassRejoins, bool bypassHasGate = false)
    {
        NativeLaneCurve Curve(int index, Vector3 start, Vector3 end, int[] previous, params int[] next)
            => new(index, start, end, end - start, end - start, next, previous);
        var geometry = new NativeLaneGeometry(45,
        [
            Curve(0, P(0), P(20), [], 1, 2),
            Curve(1, P(20), P(60), [0], 3),
            Curve(2, P(20), P(28, 8), [0], 4),
            Curve(3, P(60), P(100), bypassRejoins ? [1,5] : [1]),
            Curve(4, P(28, 8), P(60, 8), [2], 5),
            Curve(5, P(60, 8), bypassRejoins ? P(60) : P(100, 8), [4], bypassRejoins ? [3] : []),
            Curve(6, P(100, -5), P(0, -5), [])
        ])
        {
            Inputs = [new(1, 0, 0, 0), new(2, 0, 0, 6)],
            Outputs = bypassRejoins ? [new(2, 0, 0, 3), new(1, 0, 0, 6)]
                : [new(2, 0, 0, 3), new(3, 0, 0, 5), new(1, 0, 0, 6)]
        };
        // The representative intentionally omits the longer chain that can share its exact ports.
        var lane = new PrefabLanePath(45, 1, 2, 0, 0, 0, 0, 1, 1, [0, 1, 3], [P(0), P(20), P(60), P(100)], 100)
            { NativeGeometry = geometry };
        var edge = new RouteEdge("prefab:000000000000002D:0:1", 1, 2, lane.Points) { LanePaths = [lane] };
        var gates = new List<(ulong, TollGate)> { (45, new(1, 1, P(48, -2), TollBarrierKind.Manual)) };
        if (bypassHasGate) gates.Add((45, new(4, 9, P(49, 10), TollBarrierKind.Automatic)));
        return (edge, new(gates));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public void BothPlazaBranchesShareAnEntranceActionAndBlockTheNextTurnThroughTheExit(int laneOffset)
    {
        var (plaza, gates) = Plaza(bypassRejoins: true);
        var approach = new RouteEdge("approach", 9, 1, [P(-300), P(0)]);
        var component = new RouteComponent([approach, plaza], [(0, 1), (1, 2)], 3);
        var sdk = RouteSnapshot.Parse([new(9, 400, 50), new(1, 100, 10), new(2, 0, 0)], Now);
        var nearby = new NearbyMapSnapshot(new(), [], [], []) { PrefabPaths = [plaza], TollGates = gates };
        using var paths = new RoadPathSource(nearby);
        var structure = new NavigationStructurePlanner().Build(component, sdk, nearby, paths, null, component.SourceNodeIndices);
        var toll = Assert.Single(structure.Actions, action => action.Kind == ManeuverKind.ApproachTollGate);
        Assert.Equal(300, toll.DistanceMeters);
        Assert.Equal(400, toll.EndDistanceMeters);

        var planner = new NavigationEventPlanner();
        var scheduler = new SpeechTriggerScheduler();
        var turn = new NavigationManeuver("next", ManeuverKind.TurnRight, 425, "exit", "right") { EndDistanceMeters = 443 };
        var plan = planner.Build("test", "route", Now, 0, [toll, turn], true, false, false, scheduler,
            confirmedRouteEndAlong: 500, routeEndKnown: true);
        var tollPlan = Assert.Single(plan.ActionPlanning, action => action.Kind == ManeuverKind.ApproachTollGate);
        var turnPlan = Assert.Single(plan.ActionPlanning, action => action.Kind == ManeuverKind.TurnRight);
        Assert.Equal(tollPlan.ExitAlong, turnPlan.FirstAlong);
        Assert.True(turnPlan.RequiresCrossing);
        var reference = new RouteReferenceStructure(component);
        var samples = new[] { -50d,42,55,100,101 };
        var timeline=new GuidanceTimeline();
        timeline.Publish(plan);
        for(int i=0;i<samples.Length;i++)
        {
            double x=samples[i];
            double along=i is 1 or 2
                ? reference.Project(1,P((float)x,laneOffset))!.Along
                : 300+x;
            timeline.UpdateProgress(plan.Source,plan.SessionId,along,Now.AddSeconds(i),true);
            var due=scheduler.Update(timeline,Now.AddSeconds(i),15);
            Assert.Equal(i==4,due.Any(point=>point.Event.Id==turnPlan.EventId&&point.Disposition==TriggerDisposition.Queued));
            if(i==0)Assert.Contains(due,point=>point.Event.Id==tollPlan.EventId&&point.Disposition==TriggerDisposition.Queued);
        }
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public void AnyReachableGateQualifiesButTheReverseAndAnUngatedOutletAreSilent(bool bypassRejoins,bool bypassHasGate)
    {
        var (edge,map)=Plaza(bypassRejoins,bypassHasGate);
        Assert.True(TollRoutePassage.Build(edge,map).Value);
        Assert.False(TollRoutePassage.Build(edge,new TollGateMap([])).Value);
        Assert.False(TollRoutePassage.Build(edge with{StartNodeUid=2,EndNodeUid=1},map).Value);
        if(!bypassRejoins)
            Assert.False(TollRoutePassage.Build(edge with{EndNodeUid=3},map).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMapGapBeforeOrAtThePlazaBlocksItAndFollowingActions(bool beforePlaza)
    {
        var (plaza,gates)=Plaza(bypassRejoins:true);
        var upstream=new RouteEdge("prefab:002C:0:1",8,9,[P(-400),P(-300)]);
        var approach=new RouteEdge("approach",9,1,[P(-300),P(0)]);
        var tail=new RouteEdge("tail",2,3,[P(100),P(250)]);
        var missing=new MissingMapObjects([new(MapObjectKind.Item,92)],"Action data is loading.");
        var component=new RouteComponent([upstream,approach,plaza,tail],[(0,1),(1,2),(2,3),(3,4)],5);
        var incomplete=beforePlaza
            ?new RouteComponent([upstream with{JunctionLaneDependency=missing},approach,plaza,tail],[(0,1),(1,2),(2,3),(3,4)],5)
            :component;
        var sdk=RouteSnapshot.Parse([new(8,650,65),new(9,550,55),new(1,250,25),new(2,150,15),new(3,0,0)],Now);
        var full=new NearbyMapSnapshot(new(),[],[],[]){PrefabPaths=[upstream,plaza],TollGates=gates};
        var waiting=beforePlaza?full:full with{TollGates=new([],
            new Dictionary<ulong,MissingMapObjects>{{45,missing}})};
        using var waitingPaths=new RoadPathSource(waiting);
        var planner=new NavigationStructurePlanner();
        var partial=planner.Build(incomplete,sdk,waiting,waitingPaths,null,incomplete.SourceNodeIndices);
        Assert.Equal(beforePlaza?0:400,partial.ActionConfirmedUntil,3);
        Assert.Same(missing,Assert.Single(partial.Dependencies).Issue);
        Assert.DoesNotContain(partial.Actions,action=>action.Kind is ManeuverKind.ApproachTollGate or ManeuverKind.Destination);

        using var fullPaths=new RoadPathSource(full);
        var complete=planner.Build(component,sdk,full,fullPaths,null,component.SourceNodeIndices,previous:partial,
            firstChangedVisit:partial.FirstPendingVisit!.Value);
        Assert.Equal(400,Assert.Single(complete.Actions,action=>action.Kind==ManeuverKind.ApproachTollGate).DistanceMeters,3);
        Assert.Equal(650,Assert.Single(complete.Actions,action=>action.Kind==ManeuverKind.Destination).DistanceMeters,3);
        Assert.Empty(complete.Dependencies);
    }

    [Fact]
    public void ProfileResolutionUsesDirectedGroupsAndTheMapInstanceOverride()
    {
        var descriptor = new PrefabDescriptor
        {
            Nodes = [new() { Position = P(0) }, new() { Position = P(100) }],
            NavCurves = [new() { SemaphoreId = 1 }, new() { SemaphoreId = 11 }, new() { SemaphoreId = -1 }],
            Semaphores =
            [
                new() { Type = SemaphoreType.UseProfile, SemaphoreId = 1, Profile = "manual", Position = P(50) },
                new() { Type = SemaphoreType.UseProfile, SemaphoreId = 11, Profile = "automatic", Position = P(55, 8) },
                new() { Type = SemaphoreType.ModelOnly, SemaphoreId = 1, Profile = "manual", Position = P(50, 6) }
            ]
        };
        var prefab = new Prefab { Uid = 45, Nodes = [new Node { Position = P(0) }, new Node { Position = P(100) }] };
        var profiles = new Dictionary<string, IReadOnlyList<string?>>
        {
            ["manual"] = ["barrier_manual"], ["automatic"] = ["barrier_automatic"], ["lights"] = ["traffic_light"]
        };
        Assert.Equal(new[] { TollBarrierKind.Manual, TollBarrierKind.Automatic },
            TollGateMap.Build(prefab, TollAsset, new(descriptor, "", 0), profiles).Select(gate => gate.Kind));
        Assert.Equal(2, TollGateMap.Build(prefab, "/prefab2/toll_norway_small_sc.ppd", new(descriptor, "", 0), profiles).Count);
        Assert.Empty(TollGateMap.Build(prefab, "/prefab2/warehouse/gate.ppd", new(descriptor, "", 0), profiles));
        prefab.CustomSemaphores = true;
        Assert.Equal(11, Assert.Single(TollGateMap.Build(prefab, TollAsset, new(descriptor, "", 0), profiles,
            position => position.Z < 5)).SemaphoreId);
        prefab.SemaphoreProfile = "lights";
        Assert.Empty(TollGateMap.Build(prefab, TollAsset, new(descriptor, "", 0), profiles));
    }

    [Fact]
    public void TollDependencyRetriesWhenPublishedAndWaitsForAValidProjection()
    {
        var (edge,gates) = SingleLanePlaza();
        var map = new TruckLib.ScsMap.Map();
        const ulong missing = 22;
        var dependency = new MissingMapObjects([new(MapObjectKind.Item,missing)],"missing semaphore removal polygon");
        var incomplete = new TollGateMap([(46,new(0,0,P(500),TollBarrierKind.Manual))],
            new Dictionary<ulong,MissingMapObjects>{{45,dependency}});
        var retries = new ObservedMapRetries();
        var waiting = new NearbyMapSnapshot(map,[],[],[]) {PrefabPaths=[edge],TollGates=incomplete,Retries=retries};
        var sdk = RouteSnapshot.Parse([new(1,100,10),new(2,0,0)],Now);
        var guidance = new GuidanceCoordinator();
        using var runtime = new NavigationRuntime(guidance:guidance);
        var queued = new List<QueuedGuidanceSpeech>();
        guidance.Queued += item => {if(item.Source=="navigation")queued.Add(item);};

        retries.Owner.Adopt(waiting,1);
        Frame(waiting,true);
        Assert.Empty(queued);
        Assert.Equal(1,retries.Waits);
        Assert.Equal(0,retries.CompletedReads);

        var readyMap = new TruckLib.ScsMap.Map();
        readyMap.MapItems.Add(missing,new TruckLib.ScsMap.Road{Uid=missing});
        var ready = waiting with {Map=readyMap,TollGates=gates};
        retries.Owner.Adopt(ready,2);
        Assert.Equal(1,retries.CompletedReads);
        Frame(ready,false);
        Assert.Empty(queued);
        Frame(ready,true);
        Frame(ready,true);
        Assert.Single(queued);

        void Frame(NearbyMapSnapshot window,bool located)
        {
            var pose = new VehicleSnapshot(0,0,0,-.25,10,100,true,false,1,Now);
            var data = new GameDataSnapshot(pose,sdk with { MayBeTruncated = true },sdk.Availability,"test",located);
            guidance.Observe(data,Now,processJourney:false);
            runtime.ProcessFrame(data,window,Now);
            guidance.Tick(data,Now);
        }
    }

    private static (RouteEdge Edge,TollGateMap Gates) SingleLanePlaza()
    {
        var geometry = new NativeLaneGeometry(45, [new(0, P(0), P(100), P(100), P(100), [], [])])
        {
            InputCurveIndices = [0], OutputCurveIndices = [0], Inputs = [new(1, 0, 0, 0)], Outputs = [new(2, 0, 0, 0)]
        };
        var lane = new PrefabLanePath(45, 1, 2, 0, 0, 0, 0, 1, 1, [0], [P(0), P(100)], 100)
            { NativeGeometry = geometry, CurveStartPointIndices = [0] };
        var edge = new RouteEdge("prefab:000000000000002D:0:1", 1, 2, lane.Points) { LanePaths = [lane] };
        var gates = new TollGateMap([(45, new(0, 0, P(48), TollBarrierKind.Manual))]);
        return (edge,gates);
    }

}
