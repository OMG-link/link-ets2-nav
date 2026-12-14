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
    private static (Prefab Prefab,PrefabDescriptor Descriptor) NativeReturn(bool connected=true)
    {
        Quaternion back=Quaternion.CreateFromAxisAngle(Vector3.UnitY,MathF.PI);
        var first=new NavCurve{StartPosition=new(-2,0,0),EndPosition=new(-2,0,-10),Length=10,
            StartRotation=Quaternion.Identity,EndRotation=Quaternion.Identity};
        if(connected)first.NextLines.Add(1);
        var middle=new NavCurve{StartPosition=new(-2,0,-10),EndPosition=new(2,0,-10),Length=MathF.PI*2,
            StartRotation=Quaternion.Identity,EndRotation=back,NextLines={2}};
        var last=new NavCurve{StartPosition=new(2,0,-10),EndPosition=new(2,0,0),Length=10,
            StartRotation=back,EndRotation=back};
        return(new Prefab{Uid=42,Nodes=[new Node{Uid=10,Position=Vector3.Zero,Rotation=Quaternion.Identity}]},
            new PrefabDescriptor{Nodes=[new(){Position=Vector3.Zero,Direction=-Vector3.UnitZ,InputLines=[0],OutputLines=[2]}],
                NavCurves=[first,middle,last]});
    }
    private static RouteEdge Return()
    {
        var (prefab,descriptor)=NativeReturn();return Assert.Single(PrefabPathGeometry.Build(prefab,descriptor));
    }

    internal static RouteEdge ServiceLanes(bool sameInterface,bool detour=false,bool sharedSuffix=false,int longitudinalScale=1)
    {
        var entry=new Node{Uid=10,Position=Vector3.Zero,Rotation=Quaternion.Identity};
        var exit=new Node{Uid=11,Position=new(0,0,-40*longitudinalScale),Rotation=Quaternion.Identity};
        var prefab=new Prefab{Uid=42,Nodes=sameInterface?[entry]:[entry,exit]};
        var descriptor=new PrefabDescriptor();
        NavCurve Straight(Vector3 a,Vector3 b,params int[] next)
        {
            a.Z*=longitudinalScale;b.Z*=longitudinalScale;
            var delta=b-a;
            var rotation=Quaternion.CreateFromAxisAngle(Vector3.UnitY,MathF.Atan2(-delta.X,-delta.Z));
            var curve=new NavCurve{StartPosition=a,EndPosition=b,Length=delta.Length(),StartRotation=rotation,EndRotation=rotation};
            foreach(int index in next)curve.NextLines.Add(index);
            return curve;
        }
        descriptor.NavCurves=[sharedSuffix?Straight(new(2,0,0),new(2,0,-20),3):Straight(new(2,0,0),new(2,0,-40))];
        if(detour)
        {
            descriptor.NavCurves.Add(Straight(new(32,0,0),new(32,0,-20),2));
            descriptor.NavCurves.Add(Straight(new(32,0,-20),new(2,0,-20),3));
            descriptor.NavCurves.Add(Straight(new(2,0,-20),new(2,0,-40)));
        }
        else descriptor.NavCurves.Add(Straight(new(32,0,0),new(32,0,-40)));
        int[] outputs=sharedSuffix?[3]:[0,descriptor.NavCurves.Count-1];
        descriptor.Nodes=[new(){Position=Vector3.Zero,Direction=-Vector3.UnitZ,InputLines=[0,1],OutputLines=sameInterface?outputs:[]}];
        if(!sameInterface)descriptor.Nodes.Add(new(){Position=exit.Position,InputLines=[],OutputLines=outputs});
        return Assert.Single(PrefabPathGeometry.Build(prefab,descriptor));
    }

    [Trait("Group", "Lanes")]
    [Fact]
    public void NavigationLanePlanStaysFixedAcrossPhysicalLaneChangesAndSessionReset()
    {
        var passage=ServiceLanes(true,detour:true,sharedSuffix:true);
        var window=new NearbyMapSnapshot(new TruckLib.ScsMap.Map(),[],[],[]){PrefabPaths=[passage]};
        var now=DateTimeOffset.UnixEpoch;
        var sdk=RouteSnapshot.Parse([new(10,120,20),new(10,0,0)],now);
        var navigation=NavigationRouteState.Empty.Accept(sdk);var runtime=new NavigationRuntime();
        NavigationDiagnostic Drive(Vector3 point,string session,RouteAvailability availability=RouteAvailability.Available)
        {
            now=now.AddSeconds(1);
            var truck=new VehicleSnapshot(point.X,point.Y,point.Z,0,10,120,true,false,1,now);
            var input=new GameDataSnapshot(truck,sdk,availability,session,true){NavigationRoute=navigation};
            return runtime.ProcessFrame(input,window,now).Navigation!;
        }
        static int Lane(NavigationDiagnostic result)=>Assert.Single(result.ReferenceLanes!).Path.EntryLane;
        Assert.Equal(0,Lane(Drive(new(32,0,-5),"first")));
        Assert.Equal(0,Lane(Drive(new(2,0,-30),"first")));
        Assert.Equal(0,Lane(Drive(new(2,0,-30),"second")));
        Assert.Equal(0,Lane(Drive(new(32,0,-5),"second")));
        Drive(new(2,0,-30),"second",RouteAvailability.None);
        Assert.Equal(0,Lane(Drive(new(2,0,-30),"second")));
    }

    [Trait("Group", "Lanes")]
    [Fact]
    public void OrdinaryGraphViewExcludesReturnsWithoutDiscardingRouteGeometry()
    {
        var straight=new RouteEdge("prefab:1:0:1",10,20,[Vector3.Zero,Vector3.UnitX]);
        var returning=new RouteEdge("prefab:1:0:0",10,10,[Vector3.Zero,Vector3.UnitX,Vector3.Zero]);
        var graph=new NativeLaneGraph([straight,returning]);
        Assert.Equal(2,graph.Edges.Count);Assert.Same(straight,Assert.Single(graph.ThroughTraffic.Edges));
        Assert.Same(graph.ThroughTraffic,graph.ThroughTraffic);Assert.Same(graph.ThroughTraffic,graph.ThroughTraffic.ThroughTraffic);
        var ordinary=new NativeLaneGraph([straight]);Assert.Same(ordinary,ordinary.ThroughTraffic);
        Assert.False((returning with{Id="roundabout:known"}).ReturnsToEntry);
    }

    [Trait("Group", "Lanes")]
    [Fact]
    public void OneControlInterfaceUsesPositiveNativeCurveGeometry()
    {
        var (prefab,descriptor)=NativeReturn();
        var edge=Assert.Single(PrefabPathGeometry.Build(prefab,descriptor));Assert.True(edge.ReturnsToEntry);
        Assert.True(PrefabLaneTopology.Reaches(prefab,descriptor,10,10));
        Assert.Equal(10UL,edge.StartNodeUid);Assert.Equal(10UL,edge.EndNodeUid);
        Assert.Equal(new[]{0,1,2},Assert.Single(edge.LanePaths).CurveIndices);
        Assert.True(RouteGeometry.Length(edge)>25);Assert.True(edge.LanePaths[0].LengthMeters>20);
        Assert.NotEqual(edge.Points[1],edge.Points[^2]);
    }

    [Trait("Group", "Lanes")]
    [Fact]
    public void MissingNativeChainDoesNotCreateAnEdge()
    {
        var (prefab,descriptor)=NativeReturn(false);Assert.Empty(PrefabPathGeometry.Build(prefab,descriptor));
        Assert.False(PrefabLaneTopology.Reaches(prefab,descriptor,10,10));
    }

    [Trait("Group", "Lanes")]
    [Fact]
    public void ReturnUsesTheExistingPlayerAccessProjection()
    {
        var (prefab,descriptor)=NativeReturn();descriptor.NavCurves[1].TrafficRule="closed";
        var projected=PrefabPlayerAccess.Build(descriptor,[true],[true],rule=>rule=="closed"?false:null);
        Assert.Empty(PrefabPathGeometry.Build(prefab,projected.Descriptor));
        Assert.Single(PrefabPathGeometry.Build(prefab,descriptor));
    }

    private sealed class NeverPlayer:IGuidanceAudioPlayer
    {public Task PlayAsync(string file,CancellationToken token)=>throw new InvalidOperationException("No real audio in this test.");}
}
