using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Runtime;
namespace LinkEts2Nav.UnitTests;

public sealed partial class SpeechSequenceLifecycleTests
{
    [Trait("Group", "TrafficRules")]
    [Fact]
    public void CameraVicinityIsNotPassageAndNoRouteSignedPassageFinishesOnlyTheCurrentEncounter()
    {
        var e=new CameraWarningEngine();
        WarningSnapshot Sample(CameraApproach a,double distance,double? along)=>new("s","r",false,true,Now,[new("c",a,distance,along)]);
        e.GetPlans(Sample(CameraApproach.UnavoidableAhead,10,10),Now);Assert.Empty(e.PassedEncounters);
        e.GetPlans(Sample(CameraApproach.Unknown,3,null),Now);Assert.Empty(e.PassedEncounters);
        e.GetPlans(Sample(CameraApproach.Behind,0,0),Now);Assert.Empty(e.PassedEncounters);
        e.GetPlans(Sample(CameraApproach.Behind,2,-2),Now);Assert.Equal(0,Assert.Single(e.PassedEncounters).EncounterRevision);
        e.GetPlans(Sample(CameraApproach.Behind,60,-60),Now);
        var plans=e.GetPlans(Sample(CameraApproach.UnavoidableAhead,40,40),Now);
        Assert.Equal(1,Assert.Single(plans).EncounterRevision);
    }
}
