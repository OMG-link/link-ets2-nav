using System.Numerics;
using LinkEts2Nav.Core;
namespace LinkEts2Nav.UnitTests;

public sealed partial class NativeMergeGuidanceTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "LaneManeuverSeam")]
    [Trait("Interface", "RouteManeuverPlanning")]
    [Fact]
    public void GenericReductionIsIndependentOfComponentNavigationAndDoesNotClaimASurvivor()
    {
        var navigation=new NavigationManeuver("component:42:exit",ManeuverKind.KeepRight,20,"a","b")
        {JunctionId="prefab:2A",EndDistanceMeters=100};
        var reduction=new LaneMergeObservation("physical:42",42,null,null,null,null,Vector3.Zero,null,0,600,LaneMergeKind.LaneReduction,80,"all die")
        {EndDistanceMeters=80,AllIncomingLanesDie=true,ApproachLaneCount=2};
        var actions=LaneContractionGuidance.Apply([navigation],[reduction]);
        Assert.Contains(navigation,actions);
        var environment=Assert.Single(actions.Where(a=>a.AnnouncementMode==NavigationAnnouncementMode.DistancePreview));
        Assert.Equal("车道合并，请注意观察",environment.Instruction);Assert.Equal(80,environment.EndDistanceMeters);
    }
}
