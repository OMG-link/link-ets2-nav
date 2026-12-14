using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Runtime;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.UnitTests;

public sealed partial class ComponentContinuityTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "LaneManeuverSeam")]
    [Theory]
    [InlineData("scored")]
    [InlineData("unresolved-merge")]
    [InlineData("unresolved-lanes")]
    public void DestinationWaitsForMissingMapEvidenceButKeepsTheConfirmedGeometry(string middle)
    {
        var priority=middle=="scored"
            ?RoadJoinPriorityScorer.Evaluate([new(10,1,0,0,10),new(20,1,0,0,10)])
            :new RoadJoinPriority(null,[],[],null,"priority unresolved");
        var junction=Join(true).Select(e=>e with{JoinPriority=priority}).ToArray();
        if(middle=="unresolved-lanes")
            junction[0]=junction[0] with{JunctionLaneDependency=new([new(MapObjectKind.Item,99)],"lane evidence")};
        var tail=new RouteEdge("tail",30,40,[new(100,0,0),new(200,0,0)]);
        var path=new RouteComponent([junction[0],tail],[(0,1),(1,2)],3);
        var native=new NativeLaneGraph([..junction,tail]);
        var scene=new NearbyMapSnapshot(new(),[],[],[]){NativeGraph=native};
        using var source=new RoadPathSource(scene);
        var now=DateTimeOffset.UnixEpoch;
        var sdk=RouteSnapshot.Parse([new(10,1000,50),new(30,500,25),new(40,0,0)],now);
        var selected=new LaneRoutePlanner().Build(path);
        var structure=new NavigationStructurePlanner().Build(path,sdk,scene,source,selected,path.SourceNodeIndices);
        Assert.Equal(middle=="scored",structure.Actions.Any(m=>m.AnnouncementMode==NavigationAnnouncementMode.SilentPassage));
        if(middle=="unresolved-lanes")Assert.Contains(source.MapIssues,issue=>issue is MissingMapObjects);
        if(middle!="scored")
        {
            Assert.Equal(0,structure.FirstPendingVisit);
            Assert.DoesNotContain(structure.Actions,action=>action.Kind==ManeuverKind.Destination);
            return;
        }
        var destination=Assert.Single(structure.Actions,m=>m.Kind==ManeuverKind.Destination);
        Assert.Equal(200,destination.DistanceMeters,5);
        var scheduler=new SpeechTriggerScheduler();
        var timeline=new GuidanceTimeline();
        var plan=new NavigationEventPlanner().Build("s",now,0,structure.Actions,true,false,false,scheduler);
        timeline.Publish(plan);
        timeline.UpdateProgress("navigation","s",180,now,true);
        var due=Assert.Single(scheduler.Update(timeline,now,0),r=>r.Disposition==TriggerDisposition.Queued);
        Assert.StartsWith("destination:",due.Event.Id);
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "LaneManeuverSeam")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingForkEvidenceRegistersForRetryBeforePlanningLaneSelection(bool decelerationLane)
    {
        var geometry=NativeLaneFixture.WithInterfaces(1,decelerationLane
            ?[Curve(0,Vector3.Zero,new(20,0,0),[1,2],[]),
                Curve(1,new(20,0,0),new(100,0,0),[],[0]),Curve(2,new(20,0,0),new(100,0,20),[],[0])]
            :[Curve(0,Vector3.Zero,new(100,0,0),[],[]),Curve(1,new(0,0,4),new(100,0,20),[],[])]);
        var priority=new RoadJoinPriority(20,[],[],9,"main outlet");
        var main=Passage(1,10,20,0,0,decelerationLane?[0,1]:[0],geometry,2,1) with{SplitPriority=priority};
        var side=Passage(1,10,30,decelerationLane?0:1,0,decelerationLane?[0,2]:[1],geometry,2,1)
            with{SplitPriority=priority};
        var approach=new RouteEdge("approach",9,10,[new(-600,0,0),Vector3.Zero]);
        var missing=new MapObjectKey(MapObjectKind.Item,99);
        var dependency=new MissingMapObjects([missing],"The branch origin has not loaded.");
        var retries=new ObservedMapRetries();
        var onward=new RouteEdge("prefab:0000000000000002:20:21",20,21,[new(100,0,0),new(550,0,0)]);
        NearbyMapSnapshot Snapshot(bool ready)
        {
            var map=new TruckLib.ScsMap.Map();
            if(ready)map.MapItems.Add(missing.Uid,new TruckLib.ScsMap.Road{Uid=missing.Uid});
            var fork=ready?side:side with{SplitPriorityDependency=dependency};
            var graph=new NativeLaneGraph([approach,main,fork,onward]);
            return new(map,[],[],[]){NativeGraph=graph,PrefabPaths=[main,fork,onward],Components=ComponentContinuityIndex.Build(graph),Retries=retries};
        }

        var now=DateTimeOffset.UnixEpoch;
        var route=RouteSnapshot.Parse([new(10,550,55),new(20,450,45),new(21,0,0)],now) with{MayBeTruncated=true};
        var guidance=new GuidanceCoordinator();
        using var runtime=new NavigationRuntime(guidance:guidance);
        var queued=new List<QueuedGuidanceSpeech>();
        guidance.Queued+=queued.Add;
        var incomplete=Snapshot(false);
        retries.Owner.Adopt(incomplete,1);
        Assert.DoesNotContain(Frame(incomplete,true).Upcoming,m=>m.Kind==ManeuverKind.ChooseLanes);
        Assert.Equal(1,retries.Waits);
        Assert.Equal(0,retries.CompletedReads);

        var complete=Snapshot(true);
        retries.Owner.Adopt(complete,2);
        Assert.Equal(1,retries.CompletedReads);
        Frame(complete,false);
        Assert.DoesNotContain(queued,q=>q.EventId.StartsWith("component:",StringComparison.Ordinal));
        var resolved=Frame(complete,true);
        Assert.Equal([0,1],runtime.RebuiltManeuverVisits);
        Assert.Equal(!decelerationLane,resolved.Upcoming.Any(m=>m.Kind==ManeuverKind.ChooseLanes));
        Assert.Equal(!decelerationLane,queued.Any(q=>q.EventId.StartsWith("component:",StringComparison.Ordinal)));

        NavigationDiagnostic Frame(NearbyMapSnapshot map,bool usable)
        {
            var pose=new VehicleSnapshot(35,0,0,-.25,10,100,true,false,1,now);
            var frame=new GameDataSnapshot(pose,route,route.Availability,"s",usable);
            guidance.Observe(frame,now,processJourney:false);
            var result=runtime.ProcessFrame(frame,map,now).Navigation!;
            guidance.Tick(frame,now);
            return result;
        }
    }
}
