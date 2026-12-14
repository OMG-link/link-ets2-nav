using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public sealed partial class JunctionNavigationTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 7, 0, 0, 0, TimeSpan.Zero);
    private static ControlNode Control(Vector3 position, bool input, int curve) => new()
    {
        Position = position, Direction = input ? Vector3.UnitZ : -Vector3.UnitZ,
        InputLines = Enumerable.Range(0, 8).Select(i => input && i == 0 ? curve : -1).ToArray(),
        OutputLines = Enumerable.Range(0, 8).Select(i => !input && i == 0 ? curve : -1).ToArray()
    };

    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void RotatedPrefabWithChangedOriginKeepsCorrectWorldConnections()
    {
        var map = new TruckLib.ScsMap.Map();
        var a = map.AddNode(new(10,5,30), true);
        var b = map.AddNode(new(10,5,130), false);
        var c = map.AddNode(new(-90,5,30), false);
        var prefab = new Prefab { Nodes = [a,b,c] };
        prefab.ChangeOrigin(2);
        var descriptor = new PrefabDescriptor
        {
            Nodes = [Control(Vector3.Zero,true,0), Control(new(100,0,0),false,0), Control(new(0,0,100),false,-1)],
            NavCurves = [new NavCurve { StartPosition=Vector3.Zero,EndPosition=new(100,0,0),Length=100,
                StartRotation=Quaternion.CreateFromAxisAngle(Vector3.UnitY,-MathF.PI/2),
                EndRotation=Quaternion.CreateFromAxisAngle(Vector3.UnitY,-MathF.PI/2) }]
        };
        var link = Assert.Single(PrefabPathGeometry.Build(prefab,descriptor));
        Assert.Equal(a.Uid,link.StartNodeUid);
        Assert.Equal(b.Uid,link.EndNodeUid);
        Assert.InRange(Vector3.Distance(Vector3.UnitZ,link.NativeEntryTangent!.Value),0,0.00001f);
        Assert.InRange(Vector3.Distance(Vector3.UnitZ,link.NativeExitTangent!.Value),0,0.00001f);
        Assert.Equal(50,new DirectedPathMatcher().ProjectDistance(new(10,5,80),Vector3.UnitZ,[link])!.Value,2);
    }

    [Trait("Group", "RouteGeometry")]
    [Theory]
    [InlineData(-2.496f)]
    [InlineData(.519f)]
    public void PrefabSamplesRetainNativeSlopeIndependentOfMapNodeHeight(float grade)
    {
        var map = new TruckLib.ScsMap.Map();
        var a = map.AddNode(new(0, 10, 0), true);
        var b = map.AddNode(new(0, 17, 40), false);
        var descriptor = new PrefabDescriptor
        {
            Nodes = [Control(Vector3.Zero, true, 0), Control(new(0, 0, 40), false, 0)],
            NavCurves = [new NavCurve { StartPosition = Vector3.Zero, EndPosition = new(0, grade, 40),
                StartRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI),
                EndRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI), Length = 40 }]
        };
        var link = Assert.Single(PrefabPathGeometry.Build(new Prefab { Nodes = [a, b] }, descriptor));
        Assert.Equal(a.Position, link.Points[0]);
        Assert.Equal(10 + grade, link.Points[^1].Y, 4);
        Assert.InRange(link.Points[link.Points.Count / 2].Y, 10 + Math.Min(0, grade), 10 + Math.Max(0, grade));
        Assert.InRange(new DirectedPathMatcher().ProjectDistance(new(0, 10 + grade / 2, 20),
            Vector3.UnitZ, [link])!.Value, 19.9, 20.2);
    }

    [Trait("Group", "RouteGeometry")]
    [Fact]
    public void PlacementRetainsTheNativeCrestAcrossAChainOfCurves()
    {
        var map = new TruckLib.ScsMap.Map();
        var a = map.AddNode(new(0, 10, 0), true);
        var b = map.AddNode(new(0, 14, 40), false);
        var forward = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);
        var descriptor = new PrefabDescriptor
        {
            Nodes = [Control(Vector3.Zero,true,0),Control(new(0,0,40),false,1)],
            NavCurves = [
                new NavCurve { StartPosition=Vector3.Zero,EndPosition=new(0,2,20),Length=20.1f,
                    StartRotation=forward,EndRotation=forward },
                new NavCurve { StartPosition=new(0,2,20),EndPosition=new(0,0,40),Length=20.1f,
                    StartRotation=forward,EndRotation=forward }]
        };
        descriptor.NavCurves[0].NextLines.Add(1);
        var link = Assert.Single(PrefabPathGeometry.Build(new Prefab { Nodes=[a,b] },descriptor));
        var crest = link.Points.MinBy(p => Math.Abs(p.Z-20));
        Assert.Equal(12,crest.Y,3);
        Assert.Equal(10,link.Points[0].Y,3);
        Assert.Equal(10,link.Points[^1].Y,3);
    }

}
