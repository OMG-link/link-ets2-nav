using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;
using Blinker = TruckLib.Models.Ppd.BlinkerType;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Maneuvers")]
public sealed class RoadForkTests
{
    private static RoadForkInfo Topology(Blinker delayed,bool extraConflictingPath=false)
    {
        // 0 is a shared approach. Both immediate outgoing curves are unlit.
        // The selected branch's command arrives later, followed by a clearing curve.
        var curves=new List<NavCurve>{new(){NextLines={1,2}},new(){NextLines={3}},new(){NextLines={4}},
            new(){NextLines={5},Blinker=delayed},new(),new()};
        if(extraConflictingPath){curves[2].NextLines.Add(6);curves.Add(new(){NextLines={5},Blinker=Blinker.LeftBlinker});}
        var d=new PrefabDescriptor{Nodes=[new(){Position=Vector3.Zero,InputLines=[0],OutputLines=[]},
            new(){Position=new(0,0,100),InputLines=[],OutputLines=[4]},
            new(){Position=new(100,0,100),InputLines=[],OutputLines=[5]}],NavCurves=curves};
        var p=new Prefab{Nodes=[new Node{Uid=10,Position=Vector3.Zero},new Node{Uid=20,Position=new(0,0,100)},new Node{Uid=30,Position=new(100,0,100)}]};
        Assert.True(PrefabPlacement.TryCreate(p,d,out var placement));
        return PrefabForkTopology.Build(p,d,placement,_=>new Dictionary<int,int>{{0,0}})[10];
    }
    [Fact]
    public void ReadsLaterBranchLampAndIgnoresTerminalClearing()
    {
        var info=Topology(Blinker.RightBlinker);
        Assert.Equal(ForkSignal.None,info.Branches.Single(b=>b.ExitNode==20).Signal);
        Assert.Equal(ForkSignal.Right,info.Branches.Single(b=>b.ExitNode==30).Signal);
        Assert.Contains(info.Branches.Single(b=>b.ExitNode==30).Decisions,p=>p.FromCurve==0&&p.ToCurve==1);
    }
    [Fact]
    public void FullNativeAlternativesExposeConflictMissingFromShortestRepresentative()
        =>Assert.Null(Topology(Blinker.RightBlinker,true).Branches.Single(b=>b.ExitNode==30).Signal);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SingleExitLaneBirthReadsWholeNativeDivergenceAndExcludesEarlierLamp(bool conflicting)
    {
        var curves=new List<NavCurve>{new(),new(){Blinker=Blinker.LeftBlinker,NextLines={2}},new(){NextLines={3,4}},
            new(),new(){Blinker=Blinker.RightBlinker,NextLines={5}},new()};
        if(conflicting){curves[2].NextLines.Add(6);curves.Add(new(){Blinker=Blinker.LeftBlinker,NextLines={5}});}
        var d=new PrefabDescriptor{Nodes=[new(){Position=Vector3.Zero,InputLines=[0,1],OutputLines=[]},
            new(){Position=new(0,0,100),InputLines=[],OutputLines=[0,3,5]}],NavCurves=curves};
        var p=new Prefab{Nodes=[new Node{Uid=10,Position=Vector3.Zero},new Node{Uid=20,Position=new(0,0,100)}]};
        Assert.True(PrefabPlacement.TryCreate(p,d,out var placement));
        var signals=PrefabForkTopology.LaneSignals(p,d,placement,_=>new Dictionary<int,int>{{0,0},{1,1}});
        Assert.Equal(ForkSignal.None,signals[(10,1,20,1)]);
        if(conflicting)Assert.Null(signals[(10,1,20,2)]);else Assert.Equal(ForkSignal.Right,signals[(10,1,20,2)]);
    }

    // Minimal real PPD topology fixtures: indices, connectivity and lamp commands
    // only. No model meshes, textures or full game assets are embedded.

}
