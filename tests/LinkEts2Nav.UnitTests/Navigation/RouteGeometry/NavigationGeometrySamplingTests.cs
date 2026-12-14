using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "RouteGeometry")]
public sealed class NavigationGeometrySamplingTests
{
    [Fact]
    public void SharedPrefabCurveHasOneNativeHeightAtBothExits()
    {
        var prefab = new Prefab
        {
            Uid = 42,
            Nodes =
            [
                new Node { Uid = 10, Position = new(0, 10, 0) },
                new Node { Uid = 11, Position = new(0, 28, -30) },
                new Node { Uid = 12, Position = new(10, 2, -30) }
            ]
        };
        var descriptor = new PrefabDescriptor
        {
            Nodes =
            [
                new() { Position = Vector3.Zero, InputLines = [0], OutputLines = [] },
                new() { Position = new(0, 0, -30), InputLines = [], OutputLines = [1] },
                new() { Position = new(10, 0, -30), InputLines = [], OutputLines = [2] }
            ],
            NavCurves =
            [
                new() { StartPosition = Vector3.Zero, EndPosition = new(0, 2, -10), Length = 10,
                    StartRotation = Quaternion.Identity, EndRotation = Quaternion.Identity, NextLines = { 1, 2 } },
                new() { StartPosition = new(0, 2, -20), EndPosition = new(0, 2, -30), Length = 10,
                    StartRotation = Quaternion.Identity, EndRotation = Quaternion.Identity },
                new() { StartPosition = new(0, 2, -20), EndPosition = new(10, 2, -30), Length = 14,
                    StartRotation = Quaternion.Identity, EndRotation = Quaternion.Identity }
            ]
        };
        var passages = PrefabPathGeometry.Build(prefab, descriptor);
        Assert.Equal(2, passages.Count);
        var first = Assert.IsType<CurveChainGeometry>(passages[0].Geometry);
        var second = Assert.IsType<CurveChainGeometry>(passages[1].Geometry);
        Assert.Same(first.Curve(0), second.Curve(0));
        Assert.Equal(first.Curve(0).ToArray(), second.Curve(0).ToArray());
        Assert.Equal(12, first.Curve(0)[^1].Y);
        Assert.All(passages, passage => Assert.Equal(12, passage.Points[^1].Y));
    }


}
