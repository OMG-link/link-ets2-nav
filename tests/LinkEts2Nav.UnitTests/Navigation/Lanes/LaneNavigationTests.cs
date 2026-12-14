using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;
namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Lanes")]
public sealed class LaneNavigationTests
{
    [Fact]
    public void BuildsAllLaneChainsWithExactNativeCurveIndices()
    {
        var map=new TruckLib.ScsMap.Map();var a=map.AddNode(Vector3.Zero,true);var b=map.AddNode(new(0,0,-40),false);
        var prefab=new Prefab{Uid=123,Nodes=[a,b]};
        var descriptor=new PrefabDescriptor {Nodes=[new ControlNode{Position=Vector3.Zero,InputLines=[0,1],OutputLines=[]},
            new ControlNode{Position=new(0,0,-40),InputLines=[],OutputLines=[2,3]}],NavCurves=[
            Curve(-2,0,-20,2),Curve(2,0,-20,3),Curve(-2,-20,-40),Curve(2,-20,-40)]};
        descriptor.NavCurves[0].Blinker=TruckLib.Models.Ppd.BlinkerType.RightBlinker;
        descriptor.NavCurves[2].Blinker=TruckLib.Models.Ppd.BlinkerType.NoBlinkerForced;
        var path=Assert.Single(PrefabPathGeometry.Build(prefab,descriptor));
        Assert.Equal(2,path.LanePaths.Count);
        Assert.Equal(-Vector3.UnitZ,path.NativeEntryTangent);
        Assert.Equal(-Vector3.UnitZ,path.NativeExitTangent);
        Assert.Contains(path.LanePaths,p=>p.CurveIndices.SequenceEqual(new[]{0,2})&&p.EntryLane==0&&p.ExitLane==0);
        Assert.Contains(path.LanePaths,p=>p.CurveIndices.SequenceEqual(new[]{1,3})&&p.EntryLane==1&&p.ExitLane==1);
        Assert.Equal(new[]{LaneBlinker.Right,LaneBlinker.NoBlinkerForced},path.LanePaths.Single(p=>p.EntryLane==0).CurveBlinkers);
        Assert.All(path.LanePaths,p=>{Assert.Equal(40,p.LengthMeters,2);Assert.Equal(a.Uid,p.EntryNodeUid);Assert.Equal(b.Uid,p.ExitNodeUid);});
        prefab.ChangeOrigin(1);
        var rotated=Assert.Single(PrefabPathGeometry.Build(prefab,descriptor));
        Assert.Equal(2,rotated.LanePaths.Count);
        Assert.All(rotated.LanePaths,p=>{Assert.Equal(a.Uid,p.EntryNodeUid);Assert.Equal(b.Uid,p.ExitNodeUid);});
        Assert.Equal(new[]{LaneBlinker.Right,LaneBlinker.NoBlinkerForced},rotated.LanePaths.Single(p=>p.EntryLane==0).CurveBlinkers);
    }

    [Fact]
    public void NativeInterfaceOrdersKeepPhysicalSlotsThatPlayerAccessRemoves()
    {
        var map = new TruckLib.ScsMap.Map();
        var a = map.AddNode(Vector3.Zero, true);
        var b = map.AddNode(new(0, 0, -40), false);
        var prefab = new Prefab { Uid = 123, Nodes = [a, b] };
        var descriptor = new PrefabDescriptor
        {
            Nodes = [new ControlNode { Position = a.Position, InputLines = [1, -1, 0], OutputLines = [] },
                new ControlNode { Position = b.Position, InputLines = [], OutputLines = [3, -1, 2] }],
            NavCurves = [Curve(-2, 0, -20, 2), Curve(2, 0, -20, 3), Curve(-2, -20, -40), Curve(2, -20, -40)]
        };
        var ports = Assert.IsType<PrefabInterfaceLanes>(PrefabPathGeometry.ReadInterfaceLanes(prefab, descriptor));
        var original = Assert.Single(PrefabPathGeometry.Build(prefab, descriptor));
        Assert.False(ports.Inputs.ContainsKey((a.Uid, 1)));
        Assert.False(ports.Outputs.ContainsKey((b.Uid, 1)));
        Assert.All(original.LanePaths, lane =>
        {
            Assert.Equal((lane.EntryOrder, lane.EntryLaneCount), ports.Inputs[(a.Uid, lane.EntryLane)]);
            Assert.Equal((lane.ExitOrder, lane.ExitLaneCount), ports.Outputs[(b.Uid, lane.ExitLane)]);
        });
        Assert.NotEqual(0, ports.Inputs[(a.Uid, 0)].Order);

        var projected = PrefabPlayerAccess.Project(descriptor, [false, true, false, true]);
        var permitted = Assert.Single(Assert.Single(PrefabPathGeometry.Build(prefab, projected.Descriptor)).LanePaths);
        Assert.Equal((0, 0, 1, 1), (permitted.EntryLane, permitted.ExitLane, permitted.EntryLaneCount, permitted.ExitLaneCount));
        Assert.Equal((1, 2), ports.Inputs[(a.Uid, permitted.EntryLane)]);
        Assert.Equal((1, 2), ports.Outputs[(b.Uid, permitted.ExitLane)]);
    }

    private static NavCurve Curve(float x,float start,float end,int? next=null)
    {
        var c=new NavCurve{StartPosition=new(x,0,start),EndPosition=new(x,0,end),Length=Math.Abs(end-start),
            StartRotation=Quaternion.Identity,EndRotation=Quaternion.Identity};
        if(next.HasValue)c.NextLines.Add(next.Value);return c;
    }
}
