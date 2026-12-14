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
        Assert.Equal(new[]{approach,returning,onward},Assert.Single(source.GetRouteComponents(sdk, 0)));
        var unplanned=source.FindLocalPassages(new(0,0,5), -Vector3.UnitZ);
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
