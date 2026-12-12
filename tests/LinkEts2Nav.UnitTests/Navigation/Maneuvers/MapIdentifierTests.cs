using LinkEts2Nav.Map;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Runtime;
using System.Numerics;
using TruckLib.ScsMap;
namespace LinkEts2Nav.UnitTests;

public sealed partial class MapIdentifierTests
{
    [Trait("Group", "Maneuvers")]
    [Fact]
    public void NamedCompanyChangesOnlyExecutionWording()
    {
        Assert.Equal("到达Stórmarkaður货场附近，本次导航结束",NavigationPrompts.Execute(ManeuverKind.Destination,"到达Stórmarkaður货场附近，本次导航结束"));
        Assert.Equal("到达目的地附近，导航结束",NavigationPrompts.Execute(ManeuverKind.Destination));
        Assert.Equal("两百米后，到达目的地",NavigationPrompts.AtDistance(ManeuverKind.Destination,200));
    }

    [Trait("Group", "Maneuvers")]
    [Theory]
    [InlineData(true, "到达Stórmarkaður货场附近，本次导航结束")]
    [InlineData(false, "到达目的地附近，导航结束")]
    public void RuntimeStructurePlannerChecksTheCompanyNameBeforeTheExecutionTrigger(bool available, string wording)
    {
        var now=DateTimeOffset.Parse("2026-11-14T00:00:00Z");
        var map=new TruckLib.ScsMap.Map();var road=Road.Add(map,Vector3.Zero,new(0,0,200),default);
        var prefab=new Prefab{Uid=90,Nodes=[road.ForwardNode]};
        var route=RouteSnapshot.Parse([new(road.Node.Uid,3800,60),new(road.ForwardNode.Uid,0,0)],now);
        var nearby=new NearbyMapSnapshot(map,[],[],[]){Companies=new([new(91,90,"brand","city","Stórmarkaður")],[prefab])};
        var queries = new List<PlaceSpeechValue>();
        using var runtime = new NavigationRuntime(canSpeakName: name =>
        {
            queries.Add(name);
            return available;
        });
        GameDataSnapshot Data(double z)=>new(new(0,0,z,.5,0,380,true,false,1,now),route,RouteAvailability.Available,"s",true){NavigationRoute=NavigationRouteState.Empty.Accept(route)};
        Assert.Equal("一百五十米后，到达目的地",runtime.Process(Data(50),nearby,now).LastSpoken);
        Assert.Equal(wording,runtime.Process(Data(180),nearby,now).LastSpoken);
        Assert.NotEmpty(queries);
        Assert.All(queries, name => Assert.Equal("Stórmarkaður", Assert.IsType<SpeechValues.CompanyName>(name).Value));
    }

    [Trait("Group", "Maneuvers")]
    [Fact]
    public void ShortFinalTurnAlsoCarriesCompanyNameWhenDestinationHasNoIndependentWindow()
    {
        var turn=new NavigationManeuver("turn",ManeuverKind.TurnRight,100,"a","b"){EndDistanceMeters=150,JunctionId="junction"};
        var destination=new NavigationManeuver("destination",ManeuverKind.Destination,150,"b","c")
            {EndDistanceMeters=150,DestinationCompanyName="Stórmarkaður",ExecutionInstruction="到达Stórmarkaður货场附近，本次导航结束"};
        var plan=new NavigationEventPlanner().Build("s",DateTimeOffset.UtcNow,0,[turn,destination],true,false,false,new());
        Assert.Contains(plan.Triggers,t=>t.Kind==SpeechTriggerKind.Execution&&t.Text=="右转，然后五十米到达Stórmarkaður货场附近，本次导航结束");
    }

    [Trait("Group", "Maneuvers")]
    [Fact]
    public void ResourceRefreshRewordsAConfirmedDestinationWithoutChangingItsPublication()
    {
        var now = DateTimeOffset.UnixEpoch.AddDays(1);
        var map = new TruckLib.ScsMap.Map();
        var road = Road.Add(map, Vector3.Zero, new(0, 0, 200), default);
        var prefab = new Prefab { Uid = 90, Nodes = [road.ForwardNode] };
        var nearby = new NearbyMapSnapshot(map, [], [], [])
            { Companies = new([new(91, 90, "brand", "city", "Tree-ET")], [prefab]) };
        var route = RouteSnapshot.Parse([new(road.Node.Uid, 3800, 60), new(road.ForwardNode.Uid, 0, 0)], now);
        GameDataSnapshot Data(double z) => new(new(0, 0, z, .5, 0, 380, true, false, 1, now), route, RouteAvailability.Available, "s", true)
            { NavigationRoute = NavigationRouteState.Empty.Accept(route) };
        var guidance = new GuidanceCoordinator();
        bool available = false;
        using var runtime = new NavigationRuntime(guidance: guidance, canSpeakName: _ => available);
        SpeechTrigger Execution() => Assert.Single(guidance.Timeline.Sources.Single(source => source.Source == "navigation").Triggers,
            trigger => trigger.Kind == SpeechTriggerKind.Execution);
        runtime.Process(Data(50), nearby, now);
        var generic = Execution();
        Assert.DoesNotContain("Tree-ET", generic.Text);
        available = true;
        runtime.RefreshSpeechWording();
        var named = Execution();
        Assert.Contains("Tree-ET", named.Text);
        Assert.Equal(generic.Id, named.Id);
        Assert.Equal(generic.AlongMeters, named.AlongMeters);
        runtime.Process(Data(70), nearby, now);
        Assert.Equal(named.Text, Execution().Text);
        available = false;
        runtime.RefreshSpeechWording();
        Assert.Equal(generic.Text, Execution().Text);
    }
}
