using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public sealed partial class NavigationStructurePlanTests
{
    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void RoadPathComponentsSurvivePositionAndDistanceRefreshButNotTopologyChanges()
    {
        var scene=Scene();var source=new RoadPathSource(scene.Scene.Map,scene.Scene.PrefabPaths);
        var before=source.GetRouteComponents(scene.Route);
        var changedDistances=scene.Route with{Nodes=scene.Route.Nodes.Select(n=>n with{DistanceToEndMeters=n.DistanceToEndMeters*2}).ToArray()};
        Assert.Same(before,source.GetRouteComponents(changedDistances));
        Assert.Same(before[0],source.GetPath(new(0,0,25),Vector3.UnitZ,changedDistances,RouteAvailability.Available));
        Assert.Equal(1,source.RouteStructureBuildCount);
        var trimmed=scene.Route with{Nodes=scene.Route.Nodes.Skip(1).ToArray()};
        Assert.NotSame(before,source.GetRouteComponents(trimmed));Assert.Equal(2,source.RouteStructureBuildCount);
    }

    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void ExplicitSegmentBreakPreservesMileageAndPositionProjection()
    {
        RouteEdge collapsed=new("ring",1,3,[new(0,0,0),new(0,0,10),new(0,0,15),new(0,0,25)]){SegmentStarts=[2]};
        Assert.Equal(20,RouteGeometry.Length(collapsed));
        Assert.Equal(15,new DirectedPathMatcher().ProjectDistance(new(0,0,20),Vector3.UnitZ,[collapsed]));
    }
}
