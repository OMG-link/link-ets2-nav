using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public sealed partial class NativeReturnPassageTests
{
    [Trait("Group", "Maneuvers")]
    [Fact]
    public void OptionalReturnDoesNotChangeOrdinaryForkOrAuxiliaryRecognition()
    {
        var returning=Return();
        var fork=SelectedStraightPassageTests.Fork();var main=fork[0];var side=fork[1];
        var detector=new NavigationManeuverDetector();
        var baseline=Assert.Single(detector.FindSequence([main],0,[main,side]));
        Assert.Equivalent(baseline,Assert.Single(detector.FindSequence([main],0,[main,side,returning])));
        var graph=new NativeLaneGraph([main,side,returning]);var index=AuxiliaryLaneIndex.Build(graph,TestContext.Current.CancellationToken);
        Assert.Empty(index.Corridors);Assert.Same(graph,index.Graph);Assert.Contains(returning,index.Graph.Edges);
    }

    [Trait("Group", "Maneuvers")]
    [Fact]
    public void KnownRoundaboutReturnKeepsItsExistingExitNumberInsteadOfBecomingUTurn()
    {
        var returning=Return();double end=RouteGeometry.Length(returning);
        var range=new RoundaboutRouteRange("known",0,1,0,end,
        [new("enter",ManeuverKind.EnterRoundabout,0,returning.Id,returning.Id)
            {EndDistanceMeters=end,SpeechSequenceStartDistanceMeters=0,NearInstruction="进入环岛，请从第四出口驶出"},
         new("exit",ManeuverKind.ExitRoundabout,20,returning.Id,returning.Id)
            {EndDistanceMeters=end,SpeechSequenceStartDistanceMeters=0,ExecutionOnly=true}]);
        var actions=new NavigationManeuverDetector().FindSequence([returning],0,[returning],out _,out _,out _,roundaboutRanges:[range]);
        Assert.Equal(ManeuverKind.EnterRoundabout,actions[0].Kind);
        Assert.Contains("第四出口",actions[0].NearInstruction);
        Assert.DoesNotContain(actions,a=>a.Kind==ManeuverKind.UTurn);
    }
}
