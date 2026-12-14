using System.Numerics;
using LinkEts2Nav.Core;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "RouteGeometry")]
public sealed class DirectedPathMatcherTests
{
    private static readonly Vector3 Forward = Vector3.UnitX;
    private static Vector3 Point(float x, float z = 0, float y = 0) => new(x, y, z);
    private static RouteEdge Road(params Vector3[] points) => new("road", 1, 2, points);
    [Theory]
    [InlineData(-1)]
    [InlineData(11)]
    public void InternalEndpointCannotExtendWholeMultisegmentPath(float x)
    {
        var road = Road(Point(0), Point(5), Point(10));
        Assert.Null(new DirectedPathMatcher().ProjectDistance(Point(x), Forward, [road]));
    }

    [Fact]
    public void BendVertexStillRequiresLocalDirectionAndHeight()
    {
        var road = Road(Point(0), Point(100), Point(100, 100));
        var matcher = new DirectedPathMatcher();
        Assert.Null(matcher.ProjectDistance(Point(103, -3), -Vector3.UnitX, [road]));
        Assert.Null(matcher.ProjectDistance(Point(103, -3, 4), Vector3.UnitX, [road]));
    }

    [Fact]
    public void RouteGeometryUsesCurrentMatcherSettingsAndChecksReplacedVisits()
    {
        List<RouteEdge> route=[Road(Point(0),Point(50))];
        Assert.Null(new DirectedPathMatcher(3).ProjectDistance(Point(20,4),Forward,route));
        Assert.Equal(20,new DirectedPathMatcher(5).ProjectDistance(Point(20,4),Forward,route)!.Value,4);
        route[0]=Road(Point(0,30),Point(50,30));
        Assert.Null(new DirectedPathMatcher().ProjectDistance(Point(20),Forward,route));
        Assert.Equal(20,new DirectedPathMatcher().ProjectDistance(Point(20,30),Forward,route)!.Value,4);
    }
}
