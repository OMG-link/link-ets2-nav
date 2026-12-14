using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
namespace LinkEts2Nav.UnitTests;
[Trait("Group", "Maneuvers")]
public sealed class NavigationSequenceWordingTests
{
    private static readonly DateTimeOffset Now=DateTimeOffset.UtcNow;
    // Constructed junctions in this wording fixture have known thirty-metre physical intervals.
    private static NavigationManeuver M(string id,ManeuverKind kind,double distance)=>new(id,kind,distance,"in","out"){JunctionId=id,EndDistanceMeters=distance+30};
    [Theory]
    [InlineData(0, "左转，然后立即右转", "左转，然后到达目的地附近，导航结束")]
    [InlineData(10, "左转，然后立即右转", "左转，然后到达目的地附近，导航结束")]
    [InlineData(20, "左转，然后立即右转", "左转，然后到达目的地附近，导航结束")]
    [InlineData(20.1, "左转，然后立即右转", "左转，然后到达目的地附近，导航结束")]
    [InlineData(29.9, "左转，然后立即右转", "左转，然后到达目的地附近，导航结束")]
    [InlineData(30, "左转，然后三十米右转", "左转，然后三十米到达目的地附近，导航结束")]
    public void ThenUsesTheRoundedSpokenDistance(double gap,string turn,string destination)
    {
        Assert.Equal(turn,NavigationPrompts.Then("左转",ManeuverKind.TurnRight,gap));
        Assert.Equal(destination,NavigationPrompts.Then("左转",ManeuverKind.Destination,gap));
    }

    [Fact]
    public void CombinedExecutionRetainsDynamicLanesAndWarningsFromBothActions()
    {
        var first = M("first", ManeuverKind.TurnRight, 100) with
        {
            ExecutionInstruction = "右转，走右侧两车道，请注意观察"
        };
        var second = M("second", ManeuverKind.TurnLeft, 140) with
        {
            ExecutionInstruction = "左转，走左侧三车道，请注意观察"
        };
        var plan = new NavigationEventPlanner().Build("s", Now, 0, [first, second], true, false, false, new());
        var execution = Assert.Single(plan.Triggers, trigger => trigger.Id.StartsWith("first@", StringComparison.Ordinal)
            && trigger.Kind == SpeechTriggerKind.Execution);
        var template = execution.Content!.Template!;
        Assert.Equal("Transition", template.TemplateId);
        Assert.Equal(new[] { NavigationSpeechStages.Execution(first).Content!.Template!, NavigationSpeechStages.Execution(second).Content!.Template! },
            template.Resolve().OfType<NestedSpeech>().Select(part => part.Use));
        Assert.Contains(template.Descendants(), part => part is MoreSpeechValues.LaneCountRight { Value: "两" });
        Assert.Contains(template.Descendants(), part => part is MoreSpeechValues.LaneCountLeft { Value: "三" });
        Assert.Equal(2, template.Descendants().OfType<Spoken.LookAround>().Count());
    }

    [Fact]
    public void ResourceRefreshPreservesTheFirstActionAndDistanceInACombinedArrival()
    {
        var first = M("first", ManeuverKind.TurnRight, 100) with { ExecutionInstruction = "右转，走右侧车道" };
        var second = M("second", ManeuverKind.Destination, 140) with
            { DestinationCompanyCandidate = "Tree-ET", EndDistanceMeters = 140 };
        var initial = NavigationPrompts.Then(NavigationSpeechStages.Execution(first), second.Kind, 40,
            NavigationSpeechStages.Execution(second));
        var refreshed = PlaceNameSpeech.Refresh(initial, _ => true);
        Assert.Equal("右转，走右侧车道，然后四十米到达Tree-ET货场附近，本次导航结束", refreshed.Text);
        Assert.Equal(initial.Content!.Template!.Resolve()[0].Text, refreshed.Content!.Template!.Resolve()[0].Text);
        Assert.Equal(initial, PlaceNameSpeech.Refresh(refreshed, _ => false));
    }
    [Theory]
    [InlineData(16, "左转，然后立即右转", "左转，然后到达目的地附近，导航结束")]
    [InlineData(20, "左转，然后立即右转", "左转，然后到达目的地附近，导航结束")]
    [InlineData(20.1, "左转，然后立即右转", "左转，然后到达目的地附近，导航结束")]
    [InlineData(29.9, "左转，然后立即右转", "左转，然后到达目的地附近，导航结束")]
    [InlineData(30, "左转，然后三十米右转", "左转，然后三十米到达目的地附近，导航结束")]
    public void PlannerPreservesTheRealGapUntilWording(double gap,string turn,string destination)
    {
        string Execute(ManeuverKind next)
        {
            var plan=new LinkEts2Nav.Core.Guidance.NavigationEventPlanner().Build("s",Now,0,
                [M("first",ManeuverKind.TurnLeft,100) with{EndDistanceMeters=100+gap/2},M("second",next,100+gap)],true,false,false,new());
            return Assert.Single(plan.Triggers,t=>t.Id.StartsWith("first@")&&t.Kind==LinkEts2Nav.Core.Guidance.SpeechTriggerKind.Execution).Text;
        }
        Assert.Equal(turn,Execute(ManeuverKind.TurnRight));
        Assert.Equal(destination,Execute(ManeuverKind.Destination));
    }
    [Theory]
    [InlineData(500,2,"五百米后，在第二个路口左转")]
    [InlineData(200,2,"两百米后，在第二个路口左转")]
    [InlineData(100,0,"一百米后，左转")]
    public void SharedPromptHonorsOnlyTheOrdinalProvidedByThePlannedPoint(int distance,int ordinal,string expected)
        =>Assert.Equal(expected,NavigationPrompts.AtDistance(ManeuverKind.TurnLeft,distance,ordinal));
}
