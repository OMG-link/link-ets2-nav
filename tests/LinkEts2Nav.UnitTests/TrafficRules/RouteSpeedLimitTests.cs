using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
namespace LinkEts2Nav.UnitTests;

[Trait("Group", "TrafficRules")]
public sealed class RouteSpeedLimitTests
{
    private static Vector3 P(float x,float z=0)=>new(x,0,z);
    private static RouteEdge R(ulong id,ulong start,ulong end,params Vector3[] ps)=>new(id.ToString("X16"),start,end,ps);
    private static LimitSign Sign(string id,float x,LimitAction action)=>new(id,P(x,5),Vector3.UnitX,false,action);
    private static RoadTrafficRuleData Source(RouteEdge[] roads,params LimitSign[] signs)=>new(
        roads.ToDictionary(r=>Convert.ToUInt64(r.Id,16),r=>new RoadSpeedContext(r,"local_road"){Country="test"}),signs,[],
        new Dictionary<string,TruckSpeedLimit>{{"test/local_road",new(80,50,120)}},"test");
    private static RoadTrafficRuleData Build(RoadTrafficRuleData data,params RouteEdge[] prefabs)
        =>ProjectedSignBuilder.Build(data,prefabs,TestContext.Current.CancellationToken);
    [Theory]
    [InlineData(32)] // Both branches are within the sign installation radius.
    [InlineData(60)]
    public void ObservedBranchKeepsItsSignStationAndTheSharedEntrySign(int farZ)
    {
        var edge=ReturnBranches(farZ);
        var far=edge.LanePaths[1];var near=edge.LanePaths[0];
        var farVisit=edge with{Points=far.Points,ObservedLane=far};
        var nearVisit=edge with{Points=near.Points,ObservedLane=near};
        var data=Build(Source([],new("shared",P(10,2),Vector3.UnitX,false,new(Reset:true)),
            new("far-entry",P(68,farZ+3),Vector3.UnitX,false,new(Urban:true)),
            new("unconfirmed-template",P(90,farZ+3),Vector3.UnitX,false,new(SetKph:50),TemplateOverride:true),
            new("faces-away",P(100,farZ+3),-Vector3.UnitX,false,new(SetKph:30)),
            new("overhead",new(110,6,farZ),Vector3.UnitX,false,new(SetKph:30))),edge);

        var index=data.SignProjections!;
        Assert.Equal(["shared"],index.On(nearVisit).Select(s=>s.SignId));
        Assert.Equal(["shared","far-entry","unconfirmed-template"],index.On(farVisit).Select(s=>s.SignId));
        var entry=index.On(farVisit)[1];
        Assert.Equal(P(68,farZ),entry.Position);
        Assert.Equal(farZ+68,entry.AlongMeters);
        Assert.True(index.On(farVisit)[2].Action.Unsupported);
        Assert.Empty(new CityEntryEventBuilder().Build([nearVisit],0,data, 0, null, null, out _));
        Assert.Equal(farZ+68,Assert.Single(new CityEntryEventBuilder().Build([farVisit],0,data, 0, null, null, out _)).AlongMeters);

        // An independently rebuilt map may reuse every numeric ID and native curve number.
        var otherSnapshot=farVisit with{ObservedLane=far with{}};
        Assert.False(index.Contains(otherSnapshot));
        Assert.Empty(index.On(otherSnapshot));
    }

    private static RouteEdge ReturnBranches(int farZ)
    {
        static PrefabLanePath Lane(int slot,int z)
        {
            Vector3[] points=[P(0),P(20),P(20,z),P(140,z),P(140,-20),P(0,-20),P(0,-3)];
            return new(0xABC,10,10,slot,slot,slot,slot,2,2,[slot],points,
                points.Zip(points.Skip(1)).Sum(p=>(double)Vector3.Distance(p.First,p.Second)));
        }
        var near=Lane(0,20);var far=Lane(1,farZ);
        return new("prefab:ABC:0:0",10,10,near.Points){LanePaths=[near,far],ControlPositions=(P(0),P(0))};
    }
    [Fact]
    public void RuntimeDoesNotProduceCurrentPositionSpeedComparisons()
    {
        var now=DateTimeOffset.UtcNow;var map=new TruckLib.ScsMap.Map();
        TruckLib.ScsMap.Road.Add(map,P(0),P(1000),default);
        var pose=new VehicleSnapshot(10,0,0,.75,20,1000,true,false,1,now){CurrentSpeedLimitKph=50};
        var game=new GameDataSnapshot(pose,RouteSnapshot.Parse([],now),RouteAvailability.None,"s",true);
        var snapshot=new NavigationRuntime().ProcessFrame(game,new(map,[],[],[]),now);
        Assert.Null(snapshot.CurrentSpeedLimit);
    }
    [Fact]
    public void WarningPipelineAttachesSimulatedLimitOnUniqueRoadWithoutNavigation()
    {
        var now=DateTimeOffset.UtcNow;var map=new TruckLib.ScsMap.Map();
        var road=TruckLib.ScsMap.Road.Add(map,P(0),P(1000),default);
        var geometry=R(road.Uid,road.Node.Uid,road.ForwardNode.Uid,P(0),P(1000));
        var limits=Build(Source([geometry],Sign("60",200,new(SetKph:60))));
        CameraObservation camera=new("camera",P(350),P(350),Vector3.UnitX,true,"test.pmd","speedcam.test");
        var nearby=new NearbyMapSnapshot(map,[camera],[],[]){RoadTrafficRules=limits};
        var pose=new VehicleSnapshot(50,0,0,.75,20,1000,true,false,1,now){CurrentSpeedLimitKph=50};
        var game=new GameDataSnapshot(pose,RouteSnapshot.Parse([],now),RouteAvailability.None,"s",true);
        var recorder=new RecordedWarningPipeline();var snapshot=recorder.Process(game,nearby,now);
        Assert.Equal(60,Assert.Single(snapshot.Cameras).SpeedLimitKph);
        Assert.Contains("限速六十",Assert.Single(recorder.Queued).Text);
        Assert.Null(snapshot.CurrentSpeedLimit);
    }

}
