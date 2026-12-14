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
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "RouteManeuverPlanning")]
    [Trait("Interface", "ManeuverPlayback")]
    [Fact]
    public void RepeatedSdkVisitsKeepTheirSpeechFrameAndRoundaboutDistancesWhenTheTruckChangesLanes()
    {
        var passage=ServiceLanes(true,detour:true,sharedSuffix:true);
        var ring=new RoundaboutStructure("test-ring",[42],[],[],1,[])
        {
            RingLength=40,EntryPorts=[new(10,Vector3.Zero)],
            ExitPorts=[new(30,new(2,0,-15)){Bearing=1,DepartureBranches=[new(new(42,90),new(2,0,-15))]},
                       new(10,new(2,0,-35)){Bearing=2,DepartureBranches=[new(new(42,91),new(2,0,-35))]}]
        };
        var window=new NearbyMapSnapshot(new TruckLib.ScsMap.Map(),[],[],[])
            {PrefabPaths=[passage],RoadStructures=new Dictionary<ulong,RoundaboutStructure>{{42,ring}}};
        var now=DateTimeOffset.UnixEpoch;
        var sdk=RouteSnapshot.Parse([new(10,240,24),new(10,120,12),new(10,0,0)],now);
        var navigation=NavigationRouteState.Empty.Accept(sdk);
        var guidance=new GuidanceCoordinator();var runtime=new NavigationRuntime(guidance:guidance);
        GuidanceSourcePlan Drive(float x)
        {
            now=now.AddSeconds(1);
            var truck=new VehicleSnapshot(x,0,-5,0,10,180,true,false,1,now);
            var game=new GameDataSnapshot(truck,sdk,sdk.Availability,"session",true){NavigationRoute=navigation};
            Assert.NotNull(runtime.ProcessFrame(game,window,now).Navigation!.ReferenceLanes);
            return guidance.Timeline.Sources.Single(s=>s.Source=="navigation");
        }
        var before=Drive(2);var after=Drive(32);
        Assert.Equal(before.CoordinateFrame,after.CoordinateFrame);
        var next=before.Events.Single(e=>e.Id.Contains(":visit:1:")&&e.Id.Contains(":enter:"));
        var moved=after.Events.Single(e=>e.Id==next.Id);
        Assert.Equal(40,next.AlongMeters,3);Assert.Equal(40,moved.AlongMeters,3);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "LaneManeuverSeam")]
    [Trait("Interface", "ManeuverPlayback")]
    [Fact]
    public async Task UnrecognizedNativeReturnIsUTurnAndItsRealEndClearsPendingSpeech()
    {
        var returning=Return();double end=RouteGeometry.Length(returning);
        var maneuver=Assert.Single(new NavigationManeuverDetector().FindSequence([returning],0,[returning]));
        Assert.Equal(ManeuverKind.UTurn,maneuver.Kind);Assert.Equal(end,maneuver.EndDistanceMeters);
        var now=DateTimeOffset.UtcNow;var scheduler=new SpeechTriggerScheduler();var timeline=new GuidanceTimeline();
        timeline.Publish(new NavigationEventPlanner().Build("s",now,0,[maneuver],true,false,false,scheduler));
        await using var playback=new GuidancePlaybackManager(null,new NeverPlayer(),()=>null);
        playback.ApplyBatch(scheduler.Update(timeline,now,0),false,null);Assert.Single(playback.Pending);
        timeline.UpdateProgress("navigation","s",end+.1,now.AddSeconds(1),true);
        playback.ApplyBatch(scheduler.Update(timeline,now.AddSeconds(1),0),false,null);Assert.Empty(playback.Pending);
    }
}
