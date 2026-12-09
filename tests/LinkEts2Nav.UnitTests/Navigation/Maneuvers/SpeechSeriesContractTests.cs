using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
namespace LinkEts2Nav.UnitTests;

public sealed partial class SpeechSeriesContractTests
{
    [Trait("Group", "Maneuvers")]
    [Fact]
    public void ContinuationRequiresTheActualConfirmedCorridorEnd()
    {
        var p=new NavigationEventPlanner();var s=new SpeechTriggerScheduler();
        Assert.Empty(p.Build("s","r",Now,40,[],true,false,true,s).Sequences);
        var plan=p.Build("s","r",Now,40,[],true,false,true,s,confirmedContinuationEndAlong:2040);
        var series=Assert.Single(plan.Sequences);Assert.Equal(2040,series.EndAlongMeters);
        Assert.Equal(40,Assert.Single(series.Triggers).AlongMeters);
    }
}
