using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;
namespace LinkEts2Nav.UnitTests;
public sealed partial class NavigationRuntimeTests
{
    [Trait("Group", "SpeechAssets")]
    [Fact]
    public void DefaultPackCoversCommonFixedNavigationPhrases()
    {
        var texts=LinkEts2Nav.Speech.SpeechPack.DefaultTexts();
        Assert.Contains(NavigationPrompts.Continue() + "。",texts);
        Assert.Contains(NavigationPrompts.TollApproachText + "。",texts);
        for (int distance = 50; distance <= NavigationPrompts.MaximumPreviewDistanceMeters; distance += 50)
            Assert.Contains(NavigationPrompts.AtDistance(ManeuverKind.ApproachTollGate, distance) + "。",texts);
        // Lane instructions and numbered roundabout exits are dynamic. Generic
        // "pass exit" examples are not required entries in the fixed audio pack.
        foreach(var kind in Enum.GetValues<ManeuverKind>().Where(k=>k is not
            (ManeuverKind.ChooseLanes or ManeuverKind.PassRoundaboutExit or ManeuverKind.ApproachTollGate)))
        {
            foreach(int distance in new[]{2000,1000,500,450,400,350,300,250,200,150,100,50})
                Assert.Contains(NavigationPrompts.AtDistance(kind,distance) + "。",texts);
            Assert.Contains(NavigationPrompts.Immediate(kind) + "。",texts);
            Assert.Contains(NavigationPrompts.Execute(kind) + "。",texts);
        }
    }
}
