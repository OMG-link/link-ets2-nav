using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;
namespace LinkEts2Nav.UnitTests;
// Exercises the production runtime with constructed inputs. Recorded SDK route snapshots are checked separately.
public sealed partial class WrapperRoundaboutProgressTests
{
    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void IngressSdkIndicesDirectlyIdentifyParsedRoadVisits()
    {
        RouteNode[] nodes=[new(10,200,20),new(10,200,20),new(12,100,10),new(13,0,0)];
        var sdk=RouteSnapshot.Parse(nodes,DateTimeOffset.UtcNow);
        var a=new RouteEdge("prefab:1:0:1",10,12,[Vector3.Zero,new(100,0,0)]);
        var b=new RouteEdge("prefab:2:0:1",12,13,[new(100,0,0),new(200,0,0)]);
        var source=new RoadPathSource(new TruckLib.ScsMap.Map(),[a,b]);
        var component=Assert.Single(source.GetRouteComponents(sdk, 0));
        Assert.Equal(new[]{0,1},component.SourceNodeIndices);
        Assert.Equal(new ulong[]{10,12,13},RouteStructureIdentity.Nodes(sdk));
    }
    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void ConsumedSdkVisitsKeepTheirMileageButCannotMatchAgain()
    {
        var map=new TruckLib.ScsMap.Map();
        var pass=new RouteEdge("prefab:1:0:1",10,12,[Vector3.Zero,new(100,0,0)]);
        var back=new RouteEdge("prefab:2:0:1",12,10,[new(100,0,0),Vector3.Zero]);
        var source=new RoadPathSource(map,[pass,back]);
        var full=RouteSnapshot.Parse([new(10,300,30),new(12,200,20),new(10,100,10),new(12,0,0)],DateTimeOffset.UtcNow);
        var chunk=Assert.Single(source.GetRouteComponents(full, 0));var matcher=new DirectedPathMatcher();
        Assert.Equal(50,matcher.ProjectDistance(new(50,0,0),Vector3.UnitX,chunk));
        int first=source.FirstLiveVisit(chunk,2);Assert.Equal(1,first);
        Assert.Equal(250,matcher.ProjectDistance(new(50,0,0),Vector3.UnitX,chunk,first));
        Assert.Equal(300,chunk.Sum(RouteGeometry.Length));
    }
    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void RepeatedDirectedRoadMatchesItsFirstQualifiedLiveVisit()
    {
        var pass=new RouteEdge("pass",10,12,[Vector3.Zero,new(100,0,0)]);
        var back=new RouteEdge("back",12,10,[new(100,0,0),Vector3.Zero]);
        var matcher=new DirectedPathMatcher();
        Assert.Equal(50,matcher.ProjectDistance(new(50,0,0),Vector3.UnitX,[pass,back,pass],0));
        Assert.Equal(250,matcher.ProjectDistance(new(50,0,0),Vector3.UnitX,[pass,back,pass],1));
    }
    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void AnotherDirectedRoadWithTheSameGeometryIsStillAmbiguous()
    {
        var pass=new RouteEdge("pass",10,12,[Vector3.Zero,new(100,0,0)]);
        var back=new RouteEdge("back",12,10,[new(100,0,0),Vector3.Zero]);
        var other=pass with{Id="different-road"};
        Assert.Null(new DirectedPathMatcher().ProjectDistance(new(50,0,0),Vector3.UnitX,[pass,back,other]));
    }
    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void ReverseTravelRemainsADifferentDirectedRoad()
    {
        var pass=new RouteEdge("road",10,12,[Vector3.Zero,new(100,0,0)]);
        var reverse=pass with{StartNodeUid=12,EndNodeUid=10,Points=pass.Points.Reverse().ToArray()};
        var matcher=new DirectedPathMatcher();
        Assert.Equal(50,matcher.ProjectDistance(new(50,0,0),Vector3.UnitX,[pass,reverse,pass]));
        Assert.Equal(150,matcher.ProjectDistance(new(50,0,0),-Vector3.UnitX,[pass,reverse,pass]));
    }

    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void IngressDedupGivesWrapperAndGeometryTheSameProgressIndices()
    {
        RouteNode[] nodes=[new(10,200,20),new(10,200,20),new(12,100,10),new(13,0,0)];
        var sdk=RouteSnapshot.Parse(nodes,DateTimeOffset.UtcNow);
        var a=new RouteEdge("prefab:1:0:1",10,12,[Vector3.Zero,new(100,0,0)]);
        var b=new RouteEdge("prefab:2:0:1",12,13,[new(100,0,0),new(200,0,0)]);
        var source=new RoadPathSource(new TruckLib.ScsMap.Map(),[a,b]);
        var component=Assert.Single(source.GetRouteComponents(sdk, 0));
        Assert.Equal(3,sdk.Nodes.Count);
        Assert.Equal(0,source.FirstLiveVisit(component,1));
        int first=source.FirstLiveVisit(component,2);Assert.Equal(1,first);
        Assert.Equal(150,new DirectedPathMatcher().ProjectDistance(new(150,0,0),Vector3.UnitX,component,first));
    }

    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void IngressNodeBoundsDirectlyFilterParsedRoadVisits()
    {
        RouteNode[] nodes=[new(10,200,20),new(10,200,20),new(12,100,10),new(13,0,0)];
        var sdk=RouteSnapshot.Parse(nodes,DateTimeOffset.UtcNow);
        var a=new RouteEdge("prefab:1:0:1",10,12,[Vector3.Zero,new(100,0,0)]);
        var b=new RouteEdge("prefab:2:0:1",12,13,[new(100,0,0),new(200,0,0)]);
        var source=new RoadPathSource(new TruckLib.ScsMap.Map(),[a,b]);
        var component=Assert.Single(source.GetRouteComponents(sdk, 0));
        var expected=new[]{0,0,1};
        for(int raw=0;raw<sdk.Nodes.Count;raw++)Assert.Equal(expected[raw],source.FirstLiveVisit(component,raw));
    }
    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void RepeatedIngressCopiesDoNotChangeGeometryCacheOrProgressMapping()
    {
        var a=new RouteEdge("prefab:1:0:1",10,12,[Vector3.Zero,new(100,0,0)]);
        var source=new RoadPathSource(new TruckLib.ScsMap.Map(),[a]);
        var nodes=new RouteNode[]{new(10,100,10),new(12,0,0),new(12,0,0)};
        var original=Assert.Single(source.GetRouteComponents(RouteSnapshot.Parse(nodes,DateTimeOffset.UtcNow), 0));
        var component=Assert.Single(source.GetRouteComponents(RouteSnapshot.Parse([..nodes,nodes[^1]],DateTimeOffset.UtcNow), 0));
        Assert.Same(original,component);
        Assert.Equal(1,source.RouteStructureBuildCount);Assert.Equal(0,source.FirstLiveVisit(component,1));
    }

}
