using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public sealed partial class NativeReturnPassageTests
{
    [Trait("Group", "RouteGeometry")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ParallelServiceLanesLocateTheSameVisitAndUseFixedMileage(bool sameInterface)
    {
        var passage = ServiceLanes(sameInterface);
        var approach = new RouteEdge("approach", 5, 10, [new(32, 0, 10), new(32, 0, 0)]);
        var onward = new RouteEdge("onward", passage.EndNodeUid, 20, [new(32, 0, -40), new(32, 0, -70)]);
        RouteEdge[] route = [approach, passage, onward];
        var matcher = new DirectedPathMatcher();
        Assert.Equal(40, RouteGeometry.Length(passage), 4);
        Assert.Equal(0, passage.NativeCurveSpans[0].PointIndex);
        foreach (var lane in passage.LanePaths)
        foreach (float meters in new[] { 8f, 20f, 32f })
        {
            var vehicle = new Vector3(lane.Points[0].X, 0, -meters);
            Assert.Equal(1, matcher.LocateVisit(vehicle, -Vector3.UnitZ, route));
            Assert.Equal(10 + meters, RouteGeometry.ProjectStation(route, 1, vehicle)!.Value, 3);
        }
        Assert.Null(matcher.LocateVisit(new(32, 0, -20), Vector3.UnitZ, route));
        Assert.Null(matcher.LocateVisit(new(32, 5, -20), -Vector3.UnitZ, route));
        Assert.Null(matcher.LocateVisit(new(32, 0, -41), -Vector3.UnitZ, [passage]));
        var actions = new NavigationManeuverDetector().FindSequence([passage], 0, [passage], out double confirmed);
        Assert.DoesNotContain(actions, action => action.Kind == ManeuverKind.UTurn);
        Assert.Equal(40, confirmed, 3);
    }

    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void LongerReturnUsesTheSameReferenceAndExitMileage()
    {
        var passage = ServiceLanes(true, detour: true, sharedSuffix: true);
        var onward = new RouteEdge("prefab:99:0:1", 10, 20, [new(2, 0, -40), new(42, 0, -40)]);
        using var source = new RoadPathSource(new TruckLib.ScsMap.Map(), [passage, onward]);
        var sdk = RouteSnapshot.Parse([new(10, 1000, 50), new(10, 400, 20), new(20, 0, 0)], DateTimeOffset.UnixEpoch);
        var baseline = Assert.Single(source.GetRouteComponents(sdk));
        var outer = source.MatchRouteVisit(new(32, 0, -5), -Vector3.UnitZ, sdk);
        Assert.Same(baseline, outer.Path);
        Assert.Equal(0, outer.Visit);
        Assert.Equal(5, outer.AlongMeters!.Value, 3);
        Assert.Equal(40, RouteGeometry.Length(outer.Path[0]), 3);
        Assert.Equal(new[] { 0, 3 }, outer.Path[0].NativeCurveSpans.Select(span => span.CurveIndex));
        var camera = source.MatchCamera(new(32, 0, -5), -Vector3.UnitZ,
            new("after-exit", new(17, 0, -40), Vector3.UnitX), sdk, RouteAvailability.Available);
        Assert.Equal(CameraApproach.RouteAhead, camera.Approach);
        Assert.Equal(50, camera.RoadDistanceMeters!.Value, 3);
        var tail = source.MatchRouteVisit(new(2, 0, -30), -Vector3.UnitZ, sdk);
        Assert.Same(baseline, tail.Path);
        Assert.Equal(30, tail.AlongMeters!.Value, 3);
        var after = source.MatchRouteVisit(new(17, 0, -40), Vector3.UnitX, sdk, 1);
        Assert.Same(baseline, after.Path);
        Assert.Equal(1, after.Visit);
        Assert.Equal(55, after.AlongMeters!.Value, 3);
        Assert.Equal(40, source.GetRouteEntry(sdk, 1)!.AlongMeters, 3);
    }

    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void ConsecutiveVisitsUseSdkProgressAndTheSameReference()
    {
        var passage = ServiceLanes(true, detour: true, sharedSuffix: true);
        using var source = new RoadPathSource(new TruckLib.ScsMap.Map(), [passage]);
        var sdk = RouteSnapshot.Parse([new(10, 1000, 50), new(10, 400, 20), new(10, 0, 0)], DateTimeOffset.UnixEpoch);
        var first = source.MatchRouteVisit(new(32, 0, -8), -Vector3.UnitZ, sdk);
        Assert.Equal(0, first.Visit);
        Assert.Equal(8, first.AlongMeters!.Value, 3);
        var repeated = source.MatchRouteVisit(new(2, 0, -8), -Vector3.UnitZ, sdk, 1);
        Assert.Equal(1, repeated.Visit);
        Assert.Same(first.Path, repeated.Path);
        Assert.Equal(new[] { 0, 1 }, source.SourceNodeIndices(repeated.Path));
        Assert.Equal(48, repeated.AlongMeters!.Value, 3);
    }

    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void AnAmbiguousComponentRemainsPendingUntilSdkProgressIdentifiesTheVisit()
    {
        var passage=ServiceLanes(true,detour:true,sharedSuffix:true);
        var distant=new RouteEdge("prefab:99:0:1",90,91,[new(200,0,0),new(200,0,-50)]);
        using var source=new RoadPathSource(new TruckLib.ScsMap.Map(),[passage,distant]);
        var sdk=RouteSnapshot.Parse([new(10,600,60),new(10,500,50),new(90,400,40),
            new(91,300,30),new(10,200,20),new(10,0,0)],DateTimeOffset.UnixEpoch);
        var components=source.GetRouteComponents(sdk);
        Assert.Equal(3,components.Count);Assert.False(source.IsSameSdkComponent(components[0],components[2]));
        Assert.Null(source.MatchRoutePosition(new(32,0,-5),-Vector3.UnitZ,sdk).AlongMeters);
        Assert.Null(source.GetRouteEntry(sdk,0)!.Route[0].ObservedLane);
        Assert.Null(source.GetRouteEntry(sdk,4)!.Route[0].ObservedLane);
        var last=source.MatchRoutePosition(new(2,0,-30),-Vector3.UnitZ,sdk,4);
        Assert.Null(last.Path.Single().ObservedLane);
        Assert.Equal(10,RouteGeometry.Length(last.Path[0])-last.AlongMeters!.Value,3);
    }

    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void ACollinearApproachCannotSelectAFuturePassageBeforeTheTruckReachesIt()
    {
        var passage=ServiceLanes(true,detour:true,sharedSuffix:true);
        var approach=new RouteEdge("prefab:99:0:1",90,10,[new(32,0,10),new(32,0,-10)]);
        using var source=new RoadPathSource(new TruckLib.ScsMap.Map(),[approach,passage]);
        var sdk=RouteSnapshot.Parse([new(90,200,20),new(10,100,10),new(10,0,0)],DateTimeOffset.UnixEpoch);
        var approachMatch = source.MatchRouteVisit(new(32, 0, -5), -Vector3.UnitZ, sdk);
        Assert.Equal(0, approachMatch.Visit);
        var inside = source.MatchRouteVisit(new(32, 0, -17), -Vector3.UnitZ, sdk, 1);
        Assert.Same(approachMatch.Path, inside.Path);
        Assert.Equal(1, inside.Visit);
        Assert.Equal(37,inside.AlongMeters!.Value,3);
    }

    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void LaneChangesShareTheSameVisitRangesUntilSdkGeometryChanges()
    {
        var passage=ServiceLanes(true,detour:true,sharedSuffix:true);
        var onward=new RouteEdge("prefab:99:0:1",10,20,[new(2,0,-40),new(42,0,-40)]);
        using var source=new RoadPathSource(new TruckLib.ScsMap.Map(),[passage,onward]);
        var sdk=RouteSnapshot.Parse([new(10,1000,50),new(10,400,20),new(20,0,0)],DateTimeOffset.UnixEpoch);
        var baseline=Assert.Single(source.GetRouteComponents(sdk));
        var outer=source.MatchRoutePosition(new(32,0,-5),-Vector3.UnitZ,sdk).Path;
        var inner=source.MatchRoutePosition(new(2,0,-5),-Vector3.UnitZ,sdk).Path;
        Assert.Same(outer,inner);
        Assert.Same(baseline.SourceNodeRanges,outer.SourceNodeRanges);
        Assert.Same(baseline.SourceNodeRanges,inner.SourceNodeRanges);
        Assert.Same(inner,source.GetRouteEntry(sdk,0)!.Route);

        var shorter=RouteSnapshot.Parse([new(10,400,20),new(20,0,0)],DateTimeOffset.UnixEpoch);
        Assert.NotSame(baseline.SourceNodeRanges,Assert.Single(source.GetRouteComponents(shorter)).SourceNodeRanges);
        Assert.Equal(new[]{(0,1),(1,2)},outer.SourceNodeRanges);
        Assert.Equal(1,outer.FirstLiveVisit(2));
        Assert.Equal(1,inner.FirstLiveVisit(2));
    }

    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void OrdinaryPrefabAndRoundaboutBothLocateNonReferenceLanes()
    {
        var passage=ServiceLanes(false,detour:true);
        var ring=new RoundaboutStructure("mapped",[42],[],[],1,[]);
        var window=new NearbyMapSnapshot(new TruckLib.ScsMap.Map(),[],[],[]){PrefabPaths=[passage]};
        var sdk=RouteSnapshot.Parse([new(10,100,10),new(11,0,0)],DateTimeOffset.UnixEpoch);
        var vehicle=new Vector3(32,0,-5);
        using var ordinary=new RoadPathSource(window);
        Assert.Same(ordinary.GetRouteComponents(sdk)[0],ordinary.GetRouteEntry(sdk,0)!.Route);
        Assert.Equal(5,ordinary.MatchRoutePosition(vehicle,-Vector3.UnitZ,sdk).AlongMeters!.Value,3);
        using var mapped=new RoadPathSource(window with{RoadStructures=new Dictionary<ulong,RoundaboutStructure>{{42,ring}}});
        var projected=mapped.MatchRoutePosition(vehicle,-Vector3.UnitZ,sdk);
        Assert.Equal(5,projected.AlongMeters!.Value,3);
        Assert.Equal(40,RouteGeometry.Length(projected.Path[0]),3);
    }

    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void UnroutedApproachAndExitStillMeetTheMapInterfacesOfAnOffsetNativeLane()
    {
        var map=new TruckLib.ScsMap.Map();
        var approach=Road.Add(map,new(0,0,50),Vector3.Zero,default);
        var onward=Road.Add(map,new(0,0,-40),new(0,0,-90),default);
        var prefab=new Prefab{Uid=42,Nodes=[approach.ForwardNode,onward.Node]};
        var descriptor=new PrefabDescriptor
        {
            Nodes=[new(){Position=Vector3.Zero,InputLines=[0],OutputLines=[]},
                   new(){Position=new(0,0,-40),InputLines=[],OutputLines=[0]}],
            NavCurves=[new(){StartPosition=new(15,0,0),EndPosition=new(15,0,-40),Length=40,
                StartRotation=Quaternion.Identity,EndRotation=Quaternion.Identity}]
        };
        var passage=Assert.Single(PrefabPathGeometry.Build(prefab,descriptor));
        Assert.Equal(15,Vector3.Distance(passage.Points[0],passage.EntryInterface));
        Assert.Equal(15,Vector3.Distance(passage.Points[^1],passage.ExitInterface));
        using var paths=new RoadPathSource(map,[passage]);
        var noRoute=RouteSnapshot.Parse([],DateTimeOffset.UnixEpoch);
        var route=paths.GetPath(new(0,0,25),-Vector3.UnitZ,noRoute,RouteAvailability.None);
        Assert.Equal(new[]{approach.Uid.ToString("X16"),passage.Id,onward.Uid.ToString("X16")},route.Select(e=>e.Id));
        var match=new DirectedPathMatcher().Match(new(0,0,25),-Vector3.UnitZ,new("exit",new(0,0,-50),-Vector3.UnitZ),route,false);
        Assert.Equal(75,match.RoadDistanceMeters!.Value,3);
    }

    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void OwnershipErrorSharesTheDirectedFiniteSegmentAndBendRules()
    {
        Vector3[] points=[Vector3.Zero,new(20,0,0),new(20,0,0),new(20,0,20)];
        var matcher=new DirectedPathMatcher();
        Assert.Equal(0,matcher.ProjectionError(new(5,0,0),Vector3.UnitX,points));
        Assert.Equal(5,matcher.ProjectionError(new(23,0,-4),new(1,0,1),points));
        Assert.Null(matcher.ProjectionError(new(-1,0,0),Vector3.UnitX,points));
        Assert.Null(matcher.ProjectionError(new(5,4,0),Vector3.UnitX,points));
        Assert.Null(matcher.ProjectionError(new(5,0,0),-Vector3.UnitX,points));
        Assert.Equal(14,matcher.ProjectionError(new(5,0,-14),Vector3.UnitX,points,referenceHalfWidthMeters:15));
    }

    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void ExplicitRepeatedUidConnectsThroughReturnWhileUnroutedContinuationIgnoresIt()
    {
        var returning=Return();
        var approach=new RouteEdge("prefab:11:0:1",9,10,[new(0,0,10),Vector3.Zero]);
        var onward=new RouteEdge("prefab:12:0:1",10,11,[Vector3.Zero,new(0,0,-20)]);
        var source=new RoadPathSource(new TruckLib.ScsMap.Map(),[approach,returning,onward]);
        var sdk=RouteSnapshot.Parse([new(9,100,10),new(10,80,8),new(10,40,4),new(11,0,0)],DateTimeOffset.UtcNow);
        Assert.Equal(new[]{approach,returning,onward},Assert.Single(source.GetRouteComponents(sdk)));
        var unplanned=source.GetPath(new(0,0,5),-Vector3.UnitZ,sdk,RouteAvailability.None);
        Assert.Equal(new[]{approach,onward},unplanned);
    }

    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void OppositeHeadingsDistinguishApproachingFromReturningAlongTheSameRoad()
    {
        var returning=Return();var approach=new RouteEdge("road",9,10,[new(0,0,10),Vector3.Zero]);
        var reverse=approach with{StartNodeUid=10,EndNodeUid=9,Points=approach.Points.Reverse().ToArray()};
        var matcher=new DirectedPathMatcher();RouteEdge[] route=[approach,returning,reverse];
        Assert.Equal(5,matcher.ProjectDistance(new(0,0,5),-Vector3.UnitZ,route)!.Value,3);
        Assert.Equal(10+RouteGeometry.Length(returning)+5,matcher.ProjectDistance(new(0,0,5),Vector3.UnitZ,route)!.Value,3);
    }
}
