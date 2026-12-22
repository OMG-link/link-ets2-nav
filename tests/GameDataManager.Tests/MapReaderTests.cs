using System.Numerics;
using System.Reflection;
using LinkEts2Nav.Map;
using TruckLib;
using TruckLib.HashFs;
using PrefabDescriptor = TruckLib.Models.Ppd.PrefabDescriptor;
using NativeMap = TruckLib.ScsMap.Map;
using NativePrefab = TruckLib.ScsMap.Prefab;
using NativeRoad = TruckLib.ScsMap.Road;

namespace GameDataManager.Tests;

public sealed class MapReaderTests
{
    private static readonly SectorCoordinate First = new(0, 0);
    private static readonly SectorCoordinate Second = new(1, 0);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequestedSectorsHaveIndependentNodesAndShareDescriptionsInMountOrder(bool reverse)
    {
        using var fixture = new MapFixture();
        var cleanup = new Stack<Action>();
        var reader = new ReplaySectorReadDriver(cleanup.Push);
        reader.SetMapSource(fixture.Source(fixture.CreateMap("base"), fixture.CreateMap("override", alternate: true)));
        try
        {
            var coordinates = new[] { First, Second };
            if (reverse) Array.Reverse(coordinates);
            var results = reader.ReadSectors(coordinates);
            Assert.Equal(coordinates, results.Select(result => result.Coordinate));
            var first = Assert.Single(results[0].Prefabs);
            var second = Assert.Single(results[1].Prefabs);
            Assert.NotEqual(first.Uid, second.Uid);
            Assert.Same(first.Description, second.Description);
            Assert.NotSame(first.Interfaces, second.Interfaces);

            foreach (var result in results)
            {
                var road = Assert.Single(result.Roads);
                var prefab = Assert.Single(result.Prefabs);
                Assert.Equal(90, road.StartNode.Position.Z);
                Assert.Equal(road.Uid, road.StartNode.ForwardItemUid);
                Assert.Equal(0UL, road.StartNode.BackwardItemUid);
                Assert.Equal(road.Uid, road.EndNode.BackwardItemUid);
                Assert.Equal(prefab.Uid, road.EndNode.ForwardItemUid);
                Assert.Same(road.EndNode, prefab.Interfaces[road.EndNode.Uid].Node);
                Assert.Equal(road.EndNode.Position, road.Geometry.EndPosition);
                Assert.Equal(road.EndNode.Position, road.Geometry.Reversed().StartPosition);
                Assert.Equal(road.Geometry.Length, road.Length());
                Assert.Equal(prefab.Interfaces.Keys.Append(road.StartNode.Uid).Order(),
                    result.Nodes.Select(node => node.Uid).Order());
                Assert.All(result.Nodes, node =>
                {
                    var referenced = node.Uid == road.StartNode.Uid ? road.StartNode : prefab.Interfaces[node.Uid].Node;
                    Assert.Same(node, referenced);
                });
            }

            foreach (var empty in reader.ReadSectors([new(-50, 99), new(2, 0)]))
            {
                Assert.Empty(empty.Nodes);
                Assert.Empty(empty.Roads);
                Assert.Empty(empty.Prefabs);
            }
        }
        finally { cleanup.Pop()(); }
    }

    [Fact]
    public void DuplicateCoordinatesReportBothSources()
    {
        using var fixture = new MapFixture();
        var cleanup = new Stack<Action>();
        var reader = new ReplaySectorReadDriver(cleanup.Push);
        reader.SetMapSource(fixture.Source(fixture.CreateMap("duplicate", duplicate: true)));
        try
        {
            var cause = Assert.IsType<MapContractException>(
                Assert.Throws<InvalidDataException>(() => reader.ReadSectors([First])).InnerException);
            Assert.Contains("/map/extra/sec+0000+0000.base", cause.Message);
            Assert.Contains("/map/test/sec+0000+0000.base", cause.Message);
        }
        finally { cleanup.Pop()(); }
    }

    [Fact]
    public void ParsedGeometryMatchesNativeRoadAndPrefab()
    {
        using var fixture = new MapFixture();
        var archive = fixture.CreateMap("geometry");
        using var files = HashFsReader.Open(archive);
        var nativeMap = NativeMap.Open(MapFixture.MapPath, files, [new(First.X, First.Z)]);
        var nativeRoad = Assert.Single(nativeMap.MapItems.Values.OfType<NativeRoad>());
        var nativePrefab = Assert.Single(nativeMap.MapItems.Values.OfType<NativePrefab>());
        var nativePpd = PrefabDescriptor.Open(MapFixture.PpdPath, files);
        Assert.Contains(nativePpd.Nodes, node => !node.InputLines.SequenceEqual(node.OutputLines));
        Assert.Contains(nativePpd.NavCurves, curve => curve.PreviousLines.Count > 0 && curve.NextLines.Count > 0);

        var cleanup = new Stack<Action>();
        var reader = new ReplaySectorReadDriver(cleanup.Push);
        reader.SetMapSource(fixture.Source(archive));
        try
        {
            var result = Assert.Single(reader.ReadSectors([First]));
            var road = Assert.Single(result.Roads);
            Assert.Equal(nativeRoad.Uid, road.Uid);
            Assert.Equal(nativeRoad.Node.Uid, road.StartNode.Uid);
            Assert.Equal(nativeRoad.ForwardNode.Uid, road.EndNode.Uid);
            Assert.NotEqual(nativeRoad.Node.Position.Y, nativeRoad.ForwardNode.Position.Y);
            CheckCurve(road.Geometry, nativeRoad.Node.Position, nativeRoad.ForwardNode.Position,
                nativeRoad.Node.Rotation, nativeRoad.ForwardNode.Rotation, nativeRoad.Length);

            var prefab = Assert.Single(result.Prefabs);
            Assert.Equal(nativePrefab.Uid, prefab.Uid);
            Assert.Equal(nativePpd.Nodes.Count, prefab.Description.ControlNodes.Count);
            Assert.Equal(nativePrefab.Nodes.Count, prefab.Interfaces.Count);
            for (var i = 0; i < nativePrefab.Nodes.Count; i++)
            {
                var index = (i + nativePrefab.Origin) % nativePpd.Nodes.Count;
                var expected = nativePpd.Nodes[index];
                var control = prefab.Description.ControlNodes[index];
                var port = prefab.Interfaces[nativePrefab.Nodes[i].Uid];
                Assert.Same(control, port.ControlNode);
                Assert.Equal(expected.Position, control.Position);
                Assert.Equal(expected.Direction, control.Direction);
                Assert.Equal(expected.InputLines, port.Inputs);
                Assert.Equal(expected.OutputLines, port.Outputs);
            }

            var curves = prefab.Description.NavCurves;
            Assert.Equal(nativePpd.NavCurves.Count, curves.Count);
            for (var i = 0; i < curves.Count; i++)
            {
                var expected = nativePpd.NavCurves[i];
                var actual = curves[i];
                Assert.Equal(expected.PreviousLines, actual.PreviousLines);
                Assert.Equal(expected.NextLines, actual.NextLines);
                CheckCurve(actual.Geometry, expected.StartPosition, expected.EndPosition,
                    expected.StartRotation, expected.EndRotation, expected.Length);
            }
        }
        finally { cleanup.Pop()(); }

        static void CheckCurve(Curve actual, Vector3 start, Vector3 end,
            Quaternion startRotation, Quaternion endRotation, float nativeLength)
        {
            var startTangent = Vector3.Transform(-Vector3.UnitZ, startRotation) * nativeLength;
            var endTangent = Vector3.Transform(-Vector3.UnitZ, endRotation) * nativeLength;
            Assert.Equal(start, actual.StartPosition);
            Assert.Equal(end, actual.EndPosition);
            foreach (var t in new[] { 0f, 0.2f, 0.5f, 0.8f, 1f })
            {
                var position = HermiteSpline.Interpolate(start, end, startTangent, endTangent, t);
                var tangent = HermiteSpline.Derivative(start, end, startTangent, endTangent, t);
                Assert.InRange(Vector3.Distance(position, actual.PositionAt(t)), 0, 0.0001f);
                Assert.InRange(Vector3.Distance(tangent, actual.TangentAt(t)), 0, 0.0001f);
            }
        }
    }

    [Fact]
    public void PlacementUsesOriginalSlotsAndAppliesFullRotation()
    {
        var controls = new List<ControlNode>
        {
            new(new(1, 0, 5), -Vector3.UnitZ, [-1, 0, -1, 1, -1], [1, -1, 0]),
            new(new(2, 0, 8), -Vector3.UnitZ, [-1, -1], [-1, -1])
        };
        var geometry = new Curve(new(2, 0, 3), new(7, 0, 1), Vector3.UnitX, Vector3.UnitZ);
        var description = new PrefabDescription("/test", controls,
            [new(geometry, [], [1]), new(geometry.Reversed(), [0], [])]);
        var rotation = Quaternion.CreateFromYawPitchRoll(0.4f, -0.3f, 0.6f);
        var translation = new Vector3(20, 15, -40);
        var anchorPosition = Vector3.Transform(controls[1].Position, rotation) + translation;
        var anchor = new Node(2, anchorPosition, rotation, 0, 3);
        var other = new Node(1, new(25, 20, -30), rotation, 0, 3);

        var prefab = MapReader.PlacePrefab(3, 1, [anchor, other], description);
        var elevated = MapReader.PlacePrefab(4, 1, [anchor, other with { Position = other.Position + Vector3.UnitY * 0.5f }], description);
        var moved = MapReader.PlacePrefab(5, 0, [other, anchor], description);

        Assert.Equal(prefab.Placement, elevated.Placement);
        Assert.Same(description, moved.Description);
        Assert.Same(controls[1], prefab.Interfaces[2].ControlNode);
        Assert.Same(controls[0], moved.Interfaces[1].ControlNode);
        Assert.Same(controls[0].Inputs, prefab.Interfaces[1].Inputs);
        Assert.Same(controls[0].Outputs, prefab.Interfaces[1].Outputs);
        Assert.Equal([-1, 0, -1, 1, -1], prefab.Interfaces[1].Inputs);
        Assert.Equal([-1, -1], prefab.Interfaces[2].Inputs);
        Assert.Equal(geometry.StartPosition, description.NavCurves[prefab.Interfaces[1].Inputs[1]].Geometry.StartPosition);
        Assert.Equal(geometry.EndPosition, description.NavCurves[prefab.Interfaces[1].Outputs[2]].Geometry.EndPosition);
        Assert.Equal(0, Assert.Single(description.NavCurves[Assert.Single(description.NavCurves[0].NextLines)].PreviousLines));
        Assert.InRange(Vector3.Distance(anchorPosition, prefab.ToWorldPosition(controls[1].Position)), 0, 0.00001f);
        Assert.InRange(Vector3.Distance(Vector3.Transform(geometry.StartPosition, rotation) + translation,
            prefab.ToWorldPosition(geometry.StartPosition)), 0, 0.00001f);
        var offset = other.Position - prefab.ToWorldPosition(controls[0].Position);
        var liftedOffset = elevated.Interfaces[1].Node.Position - elevated.ToWorldPosition(controls[0].Position);
        Assert.Equal(Vector3.UnitY * 0.5f, liftedOffset - offset);
        Assert.True(typeof(PrefabDescription).GetField("Path", BindingFlags.Instance | BindingFlags.NonPublic)!.IsPrivate);
        Assert.Null(typeof(ControlNode).GetMember("Index").SingleOrDefault());
        Assert.Null(typeof(NavCurve).GetMember("Index").SingleOrDefault());
    }
}
