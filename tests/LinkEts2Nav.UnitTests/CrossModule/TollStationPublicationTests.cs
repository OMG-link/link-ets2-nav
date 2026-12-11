using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "CrossModule")]
public sealed class TollStationPublicationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStationPublishedInTwoWindowsEntersOnceAndMatchesTheCompleteWindow(bool border)
    {
        var now=DateTimeOffset.UnixEpoch.AddDays(1);
        var map=new TruckLib.ScsMap.Map();
        var approach=Road.Add(map,Vector3.Zero,new(800,0,0),default);
        var onward=Road.Add(map,new(1000,0,0),new(1350,0,0),default);
        const ulong seam=100, firstPrefab=45, secondPrefab=46;
        var first=new RouteEdge("prefab:000000000000002D:0:1",approach.ForwardNode.Uid,seam,[new(800,0,0),new(900,0,0)]);
        var second=new RouteEdge("prefab:000000000000002E:0:1",seam,onward.Node.Uid,[new(900,0,0),new(1000,0,0)]);
        var sdk=RouteSnapshot.Parse([new(approach.Node.Uid,1350,80),new(approach.ForwardNode.Uid,550,38),
            new(seam,450,30),new(onward.Node.Uid,350,22),new(onward.ForwardNode.Uid,0,0)],now);
        var stable=NavigationRouteState.Empty.Accept(sdk);
        var kind=border?ManeuverKind.ApproachBorderStation:ManeuverKind.ApproachTollGate;
        var wording=border?NavigationPrompts.BorderApproachText:NavigationPrompts.TollApproachText;
        var stationText=NavigationPrompts.Action(kind);
        var retries=new ObservedMapRetries();
        var waiting=new NearbyMapSnapshot(map,[],[],[])
        {
            PrefabPaths=[first],Retries=retries,
            TollStations=border?BorderStationIndex.Empty:new HashSet<ulong>{firstPrefab},
            BorderStations=border?new HashSet<ulong>{firstPrefab}:BorderStationIndex.Empty,
            MissingConnection=_=>new MissingMapObjects([new(MapObjectKind.Item,secondPrefab)],"The next station prefab is loading.")
        };
        var ready=waiting with
        {
            PrefabPaths=[first,second],MissingConnection=null,
            TollStations=border?BorderStationIndex.Empty:new HashSet<ulong>{firstPrefab,secondPrefab},
            BorderStations=border?new HashSet<ulong>{firstPrefab,secondPrefab}:BorderStationIndex.Empty
        };
        var guidance=new GuidanceCoordinator();
        var baseline=new GuidanceCoordinator();
        var queued=new List<QueuedGuidanceSpeech>();
        guidance.Queued+=queued.Add;
        using var runtime=new NavigationRuntime(guidance:guidance);
        using var fresh=new NavigationRuntime(guidance:baseline);
        void Frame(NavigationRuntime navigation,GuidanceCoordinator coordinator,NearbyMapSnapshot snapshot,int x,int time)
        {
            var at=now.AddSeconds(time);
            var data=new GameDataSnapshot(new(x,0,0,-.25,12,1350-x,true,false,(ulong)time+1,at),sdk,sdk.Availability,"session",true)
                {NavigationRoute=stable};
            coordinator.Observe(data,at,processJourney:false);
            navigation.ProcessFrame(data,snapshot,at);
            coordinator.Tick(data,at);
        }

        retries.Owner.Adopt(waiting,1);
        Frame(runtime,guidance,waiting,100,0);
        Assert.Empty(guidance.Diagnostic.Actions.Where(action=>action.Action.Kind==kind));
        Assert.DoesNotContain(queued,cue=>cue.Text.Contains(stationText));

        // Publish the lookup key and the geometry in the same window.
        var readyMap=new TruckLib.ScsMap.Map();
        readyMap.MapItems.Add(approach.Uid,approach);
        readyMap.MapItems.Add(onward.Uid,onward);
        readyMap.MapItems.Add(secondPrefab,new TruckLib.ScsMap.Prefab{Uid=secondPrefab});
        ready=ready with{Map=readyMap};
        retries.Owner.Adopt(ready,2);
        Frame(runtime,guidance,ready,100,1);
        Frame(fresh,baseline,ready with{Retries=null},100,1);
        var actual=Assert.Single(guidance.Diagnostic.Actions.Where(action=>action.Action.Kind==kind)).Action;
        var expected=Assert.Single(baseline.Diagnostic.Actions.Where(action=>action.Action.Kind==kind)).Action;
        Assert.Equal(expected,actual);
        Assert.Equal(800,actual.ActionAlong,3);
        Assert.Equal(1000,actual.ExitAlong!.Value,3);
        foreach(var (x,time) in new[]{(290,2),(590,3),(780,4),(805,5),(895,6),(905,7),(980,8),(1002,9)})
            Frame(runtime,guidance,ready,x,time);
        var entry=Assert.Single(queued,cue=>cue.Text==wording);
        Assert.StartsWith(border?"border:passage:":"toll:passage:",entry.EventId);
        Assert.Contains(queued,cue=>cue.Text.Contains("米后")&&cue.Text.Contains(stationText));
    }
}
