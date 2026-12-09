using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Runtime;
namespace LinkEts2Nav.UnitTests;

public sealed partial class SpeechSequenceLifecycleTests
{
    [Trait("Group", "Maneuvers")]
    [Fact]
    public void UnknownPreviousEndDoesNotUseItsEntryAsTheNextBriefingAnchor()
    {
        var p=new NavigationEventPlanner();var s=new SpeechTriggerScheduler();
        var unknown=p.Build("s","r",Now,0,[Turn("first",100,null),Turn("next",600,650)],true,false,false,s);
        Assert.DoesNotContain(unknown.Triggers,t=>t.Id.StartsWith("next@")&&t.Kind==SpeechTriggerKind.Overview);
        var known=p.Build("s","r",Now,10,[Turn("first",90,140),Turn("next",590,640)],true,false,false,s);
        Assert.Equal(150,Assert.Single(known.Triggers,t=>t.Id.StartsWith("next@")&&t.Kind==SpeechTriggerKind.Overview).AlongMeters);
    }
}
