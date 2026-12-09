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

    [Fact]
    public void DiscontinuousNativeSamplesDoNotCreateMileageProjectionsOrEvents()
    {
        var first = new UniformCurveGeometry(2, index => new(0, 12, -5 * index));
        var second = new UniformCurveGeometry(2, index => new(0, 12, -20 - 5 * index));
        var geometry = new CurveChainGeometry([first, second]);
        var lane = new PrefabLanePath(42, 10, 11, 0, 0, 0, 0, 1, 1, [0, 1], geometry, geometry.Length)
            { CurveStartPointIndices = geometry.CurveStarts };
        var edge = new RouteEdge("prefab:2A:0:1", 10, 11, geometry)
            { LanePaths = [lane], SegmentStarts = geometry.SegmentStarts };

        Assert.Equal(20, RouteGeometry.Length(edge));
        Assert.Equal(new Vector3(0, 12, 0), geometry.PositionAtProgress(0));
        Assert.Equal(new Vector3(0, 12, -5), geometry.PositionAtProgress(.25f));
        Assert.Equal(new Vector3(0, 12, -20), geometry.PositionAtProgress(.5f));
        Assert.Equal(new Vector3(0, 12, -25), geometry.PositionAtProgress(.75f));
        Assert.Equal(new Vector3(0, 12, -30), geometry.PositionAtProgress(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => geometry.PositionAtProgress(float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => geometry.PositionAtProgress(1.01f));
        Assert.NotSame(geometry.ToArray(), geometry.ToArray());
        var line = new LanePolyline(geometry);
        Assert.Equal(geometry.PositionAtProgress(.5f), line.At(10));
        Assert.Equal(-Vector3.UnitZ, line.Heading(10));

        var gap = new Vector3(0, 12, -15);
        var after = new Vector3(0, 12, -25);
        var projected = RouteGeometry.ProjectOnEdge(edge, gap)!.Value;
        Assert.Equal(10, projected.Along);
        Assert.DoesNotContain(projected.Segment + 1, geometry.SegmentStarts);
        Assert.Equal(15, RouteGeometry.ProjectStation([edge], 0, after));
        var nextEdge = new RouteEdge("next", 11, 12, [new(0, 12, -40), new(0, 12, -50)]);
        Assert.Equal(25, RouteGeometry.ProjectStation([edge, nextEdge], 1, new(0, 12, -45)));

        CameraObservation Camera(Vector3 center) => new("camera", center, center, -Vector3.UnitZ, true, "", "")
            { TriggerDistanceMeters = 2 };
        var cameraLane = Assert.Single(CameraCoverage.PrefabLanes([edge]));
        Assert.Null(CameraCoverage.FirstEntry(Camera(gap), cameraLane));
        Assert.Equal(13, CameraCoverage.FirstEntry(Camera(after), cameraLane)!.Value.Along);
        Assert.Equal(20, cameraLane.Length);

        LimitSign Sign(Vector3 at) => new("sign", at, -Vector3.UnitZ, false, new(SetKph: 40));
        SignReference Reference(Vector3 at) => new(true, 9, 0, 0, at, -Vector3.UnitZ, 0);
        var signs = OwnedSignProjector.Build(edge, true, [(Sign(gap), Reference(gap))]);
        Assert.Empty(signs.On(null));
        signs = OwnedSignProjector.Build(edge, true, [(Sign(after), Reference(after))]);
        Assert.Equal(15, Assert.Single(signs.On(null)).AlongMeters);
    }
}
