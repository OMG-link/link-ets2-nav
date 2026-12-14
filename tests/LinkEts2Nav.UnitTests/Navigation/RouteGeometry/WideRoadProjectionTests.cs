using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "RouteGeometry")]
public sealed class WideRoadProjectionTests
{
    [Fact]
    public void DeclaredHalfWidthAdmitsARecordedOuterLaneWithoutRelaxingHeadingOrHeight()
    {
        var road=new RouteEdge("road",1,2,[Vector3.Zero,new(100,0,0)]){ReferenceHalfWidthMeters=13.5};
        var matcher=new DirectedPathMatcher();
        Assert.Equal(50,matcher.ProjectDistance(new(50,0,13.38f),Vector3.UnitX,[road]));
        Assert.Null(matcher.ProjectDistance(new(50,0,13.51f),Vector3.UnitX,[road]));
        Assert.Null(matcher.ProjectDistance(new(50,3.1f,13.38f),Vector3.UnitX,[road]));
        Assert.Null(matcher.ProjectDistance(new(50,0,13.38f),-Vector3.UnitX,[road]));
        Assert.Null(matcher.ProjectDistance(new(50,0,13.38f),Vector3.UnitX,[road with{ReferenceHalfWidthMeters=null}]));
    }

    [Theory]
    [InlineData(double.NaN)] [InlineData(double.PositiveInfinity)] [InlineData(-1)]
    public void InvalidWidthsNeverExtendTheDefaultTolerance(double width)
    {
        var road=new RouteEdge("road",1,2,[Vector3.Zero,new(100,0,0)]){ReferenceHalfWidthMeters=width};
        Assert.Null(new DirectedPathMatcher().ProjectDistance(new(50,0,13),Vector3.UnitX,[road]));
    }


}
