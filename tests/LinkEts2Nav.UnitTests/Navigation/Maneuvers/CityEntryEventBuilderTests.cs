using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Maneuvers")]
public sealed class CityEntryEventBuilderTests
{
    private static readonly RouteEdge Road=new("000000000000000A",1,2,[new(0,0,0),new(1500,0,0)]);
    private static LimitSign Sign(string id,float x,bool urban=true,bool reverse=false)
        =>new(id,new(x,0,-2),reverse?-Vector3.UnitX:Vector3.UnitX,false,new(Urban:urban));
    private static RoadTrafficRuleData Data(params LimitSign[] signs)=>new(new Dictionary<ulong,RoadSpeedContext>{{10,new(Road,"local_road")}},
        signs,[],new Dictionary<string,TruckSpeedLimit>(),null);
    private static IReadOnlyList<EnvironmentPreviewEvent> Events(RoadTrafficRuleData data,double player=0)
        =>new CityEntryEventBuilder().Build([Road],player,ProjectedSignBuilder.Build(data,[],TestContext.Current.CancellationToken), 0, null, null, out _);

    [Theory]
    [InlineData(2,false,false,false,1)]
    [InlineData(32,false,false,false,1)]
    [InlineData(2,true,false,false,1)]
    [InlineData(2,false,true,false,2)]
    [InlineData(32,false,true,false,2)]
    [InlineData(2,false,false,true,1)]
    public void FixedRouteDoesNotSwitchLegacyCityEventsWithTheObservedLane(int x,bool unloadSign,bool announceBeforeFork,bool innerCity,int expected)
    {
        var now=DateTimeOffset.UnixEpoch;
        var passage=NativeReturnPassageTests.ServiceLanes(true,detour:true,sharedSuffix:true,longitudinalScale:40);
        RouteEdge approach=new("prefab:99:0:1",5,10,[new(2,0,500),new(2,0,0)]);
        RouteEdge onward=new("prefab:98:0:1",10,20,[new(2,0,-1600),new(2,0,-1750)]);
        RouteEdge[] edges=[approach,passage,onward];
        var sdk=RouteSnapshot.Parse([new(5,3000,100),new(10,2500,80),new(10,300,10),new(20,0,0)],now);
        var sign=new LimitSign("outer-city",new(34,0,announceBeforeFork?-300:-720),-Vector3.UnitZ,false,new(Urban:true));
        var inner=new LimitSign("inner-city",new(0,0,-720),-Vector3.UnitZ,false,new(Urban:true)){CityName="内城"};
        var scene=new NearbyMapSnapshot(new TruckLib.ScsMap.Map(),[],[],[]){PrefabPaths=edges,
            RoadTrafficRules=ProjectedSignBuilder.Build(innerCity?Data(sign,inner):Data(sign),edges,TestContext.Current.CancellationToken)};
        var guidance=new GuidanceCoordinator();var runtime=new NavigationRuntime(guidance:guidance);
        var queued=new List<QueuedGuidanceSpeech>();guidance.Queued+=queued.Add;
        void Step(float px,float z)
        {
            now=now.AddSeconds(1);
            var data=new GameDataSnapshot(new(px,0,z,0,20,1000,true,false,1,now),sdk,RouteAvailability.Available,"drive",true)
                {NavigationRoute=NavigationRouteState.Empty.Accept(sdk)};
            runtime.ProcessFrame(data,scene,now);guidance.Tick(data,now);
        }

        Step(2,400);
        var plan=guidance.Timeline.Sources.Single(s=>s.Source==CityEntryEventBuilder.Kind);
        Assert.Equal(innerCity?2:1,plan.Sequences.Count);
        Assert.Equal(plan.Sequences.Count,plan.Sequences.Select(s=>s.Id).Distinct().Count());
        Assert.DoesNotContain(queued,q=>q.Source==CityEntryEventBuilder.Kind);
        if(announceBeforeFork)
        {
            Step(2,150);
            Assert.Equal("五百米后，进入城区，请注意减速慢行",Assert.Single(queued,q=>q.Source==CityEntryEventBuilder.Kind).Text);
        }
        if(unloadSign)scene=scene with{RoadTrafficRules=ProjectedSignBuilder.Build(Data(),edges,TestContext.Current.CancellationToken)};
        Step(x,-20);Step(x,announceBeforeFork?-115:-280);
        Assert.Equal(expected,queued.Count(q=>q.Source==CityEntryEventBuilder.Kind));
        if(innerCity)Assert.Contains("内城",Assert.Single(queued,q=>q.Source==CityEntryEventBuilder.Kind).Text);
    }

    [Fact]
    public void PreservesTheVisibleNameAndItsGenericWordingForPreparation()
    {
        const string name="Patreksfjörður";
        var data=Data(Sign("entry",600) with{CityName=name});
        var named=Assert.Single(new CityEntryEventBuilder().Build([Road],0,data, 0, null, null, out _));
        Assert.Equal("五百米后，进入城区，请注意减速慢行",named.Speech!(500)!.Names!.GenericText);
        Assert.Equal("五百米后，进入Patreksfjörður城区，请注意减速慢行",named.Text(500));
        Assert.Equal("即将进入Patreksfjörður城区，请注意减速慢行",named.Text(0));
    }
    [Theory]
    [InlineData(true, "NamedCityAtDistance")]
    [InlineData(false, "CityAtDistance")]
    public void SelectsTheCityTemplateAfterCheckingTheOriginalName(bool available, string templateId)
    {
        const string name = "Patreksfjörður";
        var queries = new List<PlaceSpeechValue>();
        var builder = new CityEntryEventBuilder(canSpeakName: value =>
        {
            queries.Add(value);
            return available;
        });
        var entry = Assert.Single(builder.Build([Road], 0, Data(Sign("entry", 600) with { CityName = name }), 0, null, null, out _));
        var queried = Assert.IsType<SpeechValues.CityName>(Assert.Single(queries));
        Assert.Equal(name, queried.Value);
        Assert.Equal(templateId, entry.Speech!(500)!.Template!.TemplateId);
        Assert.StartsWith("五百米后，进入", entry.Text(500));
        Assert.Equal(available, entry.Text(500).Contains(name, StringComparison.Ordinal));
    }

    [Fact]
    public void SynchronousNameFailureKeepsCityDistanceAndUsesOneDecisionForTextAndContent()
    {
        var requests = new List<SpeechUtterance>();
        var builder = new CityEntryEventBuilder
        {
            ValidateSpeech = attempt =>
            {
                requests.Add(attempt);
                throw new SpeechUnavailableException(SpeechUnavailableReason.NameUnavailable, "City name unavailable.");
            }
        };
        var entry = Assert.Single(builder.Build([Road], 0, Data(Sign("entry", 600) with { CityName = "Tree-ET" }), 0, null, null, out _));
        Assert.Equal("五百米后，进入城区，请注意减速慢行", entry.Text(500));
        Assert.Equal("CityAtDistance", entry.Speech!(500)!.Template!.TemplateId);
        Assert.Contains("Tree-ET", Assert.Single(requests).Text);
    }

    [Fact] public void SignPositionIsTheEventAndEndWithOrdinaryFiveHundredTwoHundredProfile()
    {
        var e=Assert.Single(Events(Data(Sign("entry",600))));
        Assert.Equal(600,e.AlongMeters);Assert.Equal(600,e.EndAlongMeters);Assert.Equal("city-entry",e.Kind);
        var plan=new EnvironmentPreviewPlanner().Build("city",0,[e],new SpeechTriggerScheduler(),true);
        Assert.Equal(new[]{100d,400d},plan.Triggers.Select(t=>t.AlongMeters));
        Assert.Equal(new[]{"五百米后，进入城区，请注意减速慢行","两百米后，进入城区，请注意减速慢行"},plan.Triggers.Select(t=>t.Text));
    }
    [Fact] public void OppositeEntryAndExitDoNotGenerateEntryOnTheWrongDirectedRoad()
    {
        var data=ProjectedSignBuilder.Build(Data(Sign("entry",600),Sign("exit",600,false,true)),[],TestContext.Current.CancellationToken);
        Assert.Single(new CityEntryEventBuilder().Build([Road],0,data, 0, null, null, out _));
        var reverse=Road with{StartNodeUid=2,EndNodeUid=1,Points=Road.Points.Reverse().ToArray()};
        Assert.Empty(new CityEntryEventBuilder().Build([reverse],0,data, 0, null, null, out _));
        Assert.Empty(Events(Data(Sign("exit-only",600,false))));
    }
    [Fact] public void RouteWithoutTheProjectedDirectedEdgeDoesNotSeeTheSign()
    {
        var data=ProjectedSignBuilder.Build(Data(Sign("entry",600)),[],TestContext.Current.CancellationToken);
        Assert.Empty(new CityEntryEventBuilder().Build([Road with{Id="other",StartNodeUid=3,EndNodeUid=4}],0,data, 0, null, null, out _));
    }
    [Fact] public void PolygonMembershipAloneNeverCreatesAnAnnouncement()
    {
        var urban=new LimitRegion("city",[new(400,0,-20),new(900,0,-20),new(900,0,20),new(400,0,20)],0,true);
        Assert.Empty(Events(Data() with{Regions=[urban]}));
        Assert.Empty(Events(Data() with{Regions=[urban]},500));
    }
    [Fact] public void EachDistinctSignedEntranceIsAnnouncedAndParallelBoardsShareOneAnnouncement()
    {
        var e=Events(Data(Sign("entry",600),Sign("parallel-board",600.005f),Sign("repeat",800),
            Sign("exit",900,false),Sign("new-entry",1000)));
        Assert.Equal(new[]{600d,800d,1000d},e.Select(s=>Math.Round(s.AlongMeters,3)));Assert.Equal(3,e.Select(s=>s.Id).Distinct().Count());
    }
    [Fact] public void TwoSignedEntrancesToTheSameCityRemainIndependentAcrossRoadsAndSlidingWindows()
    {
        var first=Road with{Id="48290EB806960000",Points=[new(0,0,0),new(900,0,0)]};
        var next=Road with{Id="5080B5AD1D1D0001",StartNodeUid=2,EndNodeUid=3,Points=[new(900,0,0),new(3000,0,0)]};
        var signs=new[]{Sign("5CE81E83899D0001",600),Sign("5CEC8396A01D0002",2400)}
            .Select(s=>s with{CityName="JYVÄSKYLÄ"}).ToArray();
        var data=Data(signs) with{Roads=new Dictionary<ulong,RoadSpeedContext>{
            [0x48290EB806960000]=new(first,"local_road"),[0x5080B5AD1D1D0001]=new(next,"local_road")}};
        var builder=new CityEntryEventBuilder();var full=ProjectedSignBuilder.Build(data,[],TestContext.Current.CancellationToken);
        var both=builder.Build([first,next],0,full, 0, null, null, out _);
        Assert.Equal(new[]{600d,2400d},both.Select(s=>s.AlongMeters));Assert.NotEqual(both[0].Id,both[1].Id);
        Assert.Equal(both[1].Id,Assert.Single(builder.Build([first,next],650,full, 0, null, null, out _)).Id);
        var slide=ProjectedSignBuilder.Build(data with{Signs=[signs[1]]},[],TestContext.Current.CancellationToken);
        Assert.Equal(both[1].Id,Assert.Single(builder.Build([next],1200,slide,900, null, null, out _)).Id);
    }
    [Fact] public void ReplacingAParallelBoardBeforeArrivalKeepsTheSameLandmarkIdentity()
    {
        var builder=new CityEntryEventBuilder();
        var first=Assert.Single(builder.Build([Road],0,Data(Sign("first-board",600)), 0, null, null, out _));
        var second=Assert.Single(builder.Build([Road],100,Data(Sign("parallel-board",600.005f)), 0, null, null, out _));
        Assert.Equal(first.Id,second.Id);
    }
    [Fact] public void OppositeShoulderBoardsAtOneStationStayPassedWhenRebuiltBetweenTheirPoles()
    {
        // The two Finnish signs project 0.45 m apart, on shoulders 5.78 m and 6.05 m from their road.
        var first=Sign("5CE6C771189D0000",600) with{Position=new(600,0,-6.05f)};
        var second=Sign("5CE6C711ED1D0002",600.45f) with{Position=new(600.45f,0,5.78f)};
        var data=ProjectedSignBuilder.Build(Data(first,second),[],TestContext.Current.CancellationToken);
        var builder=new CityEntryEventBuilder();
        Assert.Equal(600,Assert.Single(builder.Build([Road],0,data, 0, null, null, out _)).AlongMeters);
        Assert.Empty(builder.Build([Road],600.2,data, 0, null, null, out _));

        var next=Sign("next",601.8f) with{Position=new(601.8f,0,-6.05f)};
        var nearby=Events(Data(first,second,next));
        Assert.Equal(2,nearby.Count);Assert.Equal(601.8,nearby[1].AlongMeters,2);
    }
    [Fact] public void VisitingTheSameSignedRoadAgainProducesAnotherOccurrence()
    {
        var back=Road with{StartNodeUid=2,EndNodeUid=1,Points=Road.Points.Reverse().ToArray()};
        var data=ProjectedSignBuilder.Build(Data(Sign("entry",600)),[],TestContext.Current.CancellationToken);
        var entries=new CityEntryEventBuilder().Build([Road,back,Road],0,data, 0, null, null, out _);
        Assert.Equal(new[]{600d,3600d},entries.Select(e=>e.AlongMeters));Assert.NotEqual(entries[0].Id,entries[1].Id);
    }
    [Fact] public void FutureForecastDoesNotChangeActualUrbanState()
    {
        var builder=new CityEntryEventBuilder();
        Assert.Single(builder.Build([Road],0,Data(Sign("future",600)), 0, null, null, out _));
        Assert.Single(builder.Build([Road],100,Data(Sign("new-future",900)), 0, null, null, out _));
    }
    [Fact] public void FallbackProjectionRebuildsWhenPrefabGeometryChangesOnTheSameData()
    {
        var builder=new CityEntryEventBuilder();var data=Data(Sign("entry",600));
        IReadOnlyList<RouteEdge> empty=[];
        Assert.Single(builder.Build([Road],0,data,0,empty, null, out _));
        RouteEdge[] competing=[new("prefab:ABC:0:1",3,4,[new(0,0,.2f),new(1500,0,.2f)])];
        Assert.Empty(builder.Build([Road],0,data,0,competing, null, out _));
    }
    [Fact] public void CachedWorldPointIsReprojectedForDifferentRouteSampling()
    {
        var coarse=Road with{Points=[new(0,0,0),new(500,0,100),new(1500,0,100)]};
        var data=new RoadTrafficRuleData(new Dictionary<ulong,RoadSpeedContext>{{10,new(coarse,"local_road")}},
            [new("entry",new(500,0,102),Vector3.UnitX,false,new(Urban:true))],[],new Dictionary<string,TruckSpeedLimit>(),null);
        data=ProjectedSignBuilder.Build(data,[],TestContext.Current.CancellationToken);
        var dense=coarse with{Points=[new(0,0,0),new(250,0,90),new(500,0,100),new(1500,0,100)]};
        var e=Assert.Single(new CityEntryEventBuilder().Build([dense],0,data, 0, null, null, out _));
        double expected=(double)Vector3.Distance(dense.Points[0],dense.Points[1])+Vector3.Distance(dense.Points[1],dense.Points[2]);
        Assert.Equal(expected,e.AlongMeters,3);
        Assert.NotEqual(Assert.Single(data.SignProjections!.On(coarse)).AlongMeters,e.AlongMeters);
    }
    [Fact] public void InitialActivationAfterEntryDoesNotReplayIt()
        =>Assert.Equal(900,Assert.Single(Events(Data(Sign("passed-entry",600),Sign("next-entry",900)),650)).AlongMeters,3);

    [Fact] public void TrimmedRoutePrefixKeepsTheSameCanonicalLandmark()
    {
        var first=new RouteEdge("000000000000000B",1,2,[new(0,0,0),new(500,0,0)]);
        var second=new RouteEdge("000000000000000C",2,3,[new(500,0,0),new(1500,0,0)]);
        var data=new RoadTrafficRuleData(new Dictionary<ulong,RoadSpeedContext>{{11,new(first,"local_road")},{12,new(second,"local_road")}},
            [Sign("entry",600)],[],new Dictionary<string,TruckSpeedLimit>(),null);
        data=ProjectedSignBuilder.Build(data,[],TestContext.Current.CancellationToken);var builder=new CityEntryEventBuilder();
        var full=Assert.Single(builder.Build([first,second],350,data, 0, null, null, out _));
        // Start the supplied geometry at the second component with its aligned route origin.
        var trimmed=Assert.Single(builder.Build([second],550,data,500, null, null, out _));
        Assert.Equal(600,trimmed.AlongMeters);Assert.Equal(full.Id,trimmed.Id);
    }
    [Theory]
    [InlineData(true,false)]
    [InlineData(false,true)]
    public void TemplateAndOwnershipUncertaintyAreNotBypassedOrLoggedEveryFrame(bool template,bool ownership)
    {
        var lines=new List<string>();var builder=new CityEntryEventBuilder(lines.Add);
        var data=ProjectedSignBuilder.Build(Data(Sign("uncertain",600) with{TemplateOverride=template,OwnershipAmbiguous=ownership}),[],TestContext.Current.CancellationToken);
        Assert.Empty(builder.Build([Road],0,data, 0, null, null, out _));Assert.Empty(builder.Build([Road],0,data, 0, null, null, out _));
        Assert.Single(lines);Assert.Contains("could not be verified",lines[0]);
    }
    [Fact] public void UncertainExitDoesNotSuppressAnotherSignedEntrance()
    {
        var e=Events(Data(Sign("entry",600),Sign("uncertain-exit",800,false) with{TemplateOverride=true},Sign("next-entry",1000)));
        Assert.Equal(new[]{600d,1000d},e.Select(s=>s.AlongMeters));
    }
    [Theory]
    [InlineData(450,"四百五十米后，进入城区，请注意减速慢行")]
    [InlineData(225,"两百米后，进入城区，请注意减速慢行")]
    [InlineData(25,"即将进入城区，请注意减速慢行")]
    public void LateEntryFloorsToFiftyAndKeepsTheAssignedPreviewProfile(double distance,string text)
    {
        var e=Assert.Single(Events(Data(Sign("entry",600)),600-distance));
        var plan=new EnvironmentPreviewPlanner().Build("city",600-distance,[e],new SpeechTriggerScheduler(),true);
        Assert.Equal(text,Assert.Single(plan.Triggers,t=>t.Id.EndsWith(":first")).Text);
        Assert.Equal(distance>=350,plan.Triggers.Any(t=>t.Id.EndsWith(":200")));
    }
}
