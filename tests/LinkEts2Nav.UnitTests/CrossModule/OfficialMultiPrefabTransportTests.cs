using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
﻿using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

[Trait("Group","CrossModule")]
[Trait("Interface","RouteManeuverPlanning")]
public sealed class OfficialMultiPrefabTransportTests
{
    [Fact]
    public void AllFourNynashamnTransfersKeepTheOriginalJourney()
    {
        string? game=Environment.GetEnvironmentVariable("LINK_ETS2_ROUTE_TEST_GAME");
        Assert.SkipWhen(string.IsNullOrEmpty(game),"Set LINK_ETS2_ROUTE_TEST_GAME to the ETS2 installation directory.");
        using var mount=new OfficialArchiveMount(OfficialArchiveMount.FindInstalledArchives(game!));
        using var data=GameDataManager.FromMountedArchives(mount);
        var index=data.ReadTransportStations(TestContext.Current.CancellationToken);
        // Ordered records from the saved Helsinki to Tallinn SDK capture.
        ulong[] helsinki=[0x305841F87C020000,0x28AF524CF90A0002,0x2A19F280B80A0001,
            0x2A1994783A810004,0x29D01A1C2BC50000,0x29D0181876450003];
        var recorded=RouteSnapshot.Parse(helsinki.Select((id,index)=>new RouteNode(id,(5-index)*100,30)),DateTimeOffset.UnixEpoch);
        var recordedLeg=Assert.Single(index.OnRoute(recorded));
        Assert.Equal(("helsinki","tallinn"),(recordedLeg.Source.Id,recordedLeg.Target.Id));
        Assert.Equal((helsinki[1],helsinki[4]),(recordedLeg.EntranceUid,recordedLeg.ExitUid));
        Assert.Equal((helsinki[2],helsinki[3]),(recordedLeg.Source.NodeUid,recordedLeg.Target.NodeUid));

        Assert.Equal(0UL,Assert.Single(index.Ports,port=>port.Id=="nynashamn").PrefabUid);

        (string From,string To)[] directions=[("nynashamn","gdansk"),("gdansk","nynashamn"),
            ("nynashamn","ventspils"),("ventspils","nynashamn")];
        foreach(var (from,to) in directions)
        {
            var source=Assert.Single(index.Ports,port=>port.Id==from);
            var target=Assert.Single(index.Ports,port=>port.Id==to);
            var now=DateTimeOffset.UnixEpoch.AddDays(1);
            var store=new GameSnapshotStore();
            store.SetTransportStations(index);
            var logs=new List<string>();
            var guidance=new GuidanceCoordinator(log:logs.Add);
            using var runtime=new NavigationRuntime(guidance:guidance);
            var host=new NavigationHostSession(guidance,runtime,new(guidance,new()),store);

            var start=source.Position;
            store.UpdateVehicle(new(start.X,start.Y,start.Z,0,0,600,true,false,1,now));
            // Use both real activation IDs, followed by the SDK's remaining land route.
            ulong goal=target.Interfaces.FirstOrDefault(target.ItemUid);
            var nodes=new RouteNode[]{new(source.NodeUid,600,60),new(target.NodeUid,200,20),new(goal,0,0)};
            store.UpdateRoute(RouteSnapshot.Parse(nodes,now));
            var before=store.Capture(now);
            host.Observe(before,now,null);
            var original=guidance.RouteFor(before);
            long planVersion=guidance.RoutePlanVersion;

            var unload=target.UnloadPosition;
            now=now.AddSeconds(1);
            store.UpdateVehicle(new(unload.X,unload.Y,unload.Z,0,0,200,true,false,2,now));
            store.UpdateRoute(RouteSnapshot.Parse(nodes[1..],now));
            var after=store.Capture(now);
            var arrival=Assert.IsType<VerifiedFerryArrival>(after.FerryArrival);
            Assert.Equal((from,to),(arrival.SourceId,arrival.TargetId));
            Assert.Equal(before.SessionId,arrival.PreviousSessionId);
            Assert.True(host.Observe(after,now,null));
            Assert.Equal(original.ContinuityGeneration,guidance.RouteFor(after).ContinuityGeneration);
            Assert.Equal(goal,guidance.RouteFor(after).FullRoute.ConfirmedGoalUid);
            Assert.Equal(planVersion,guidance.RoutePlanVersion);
            Assert.Contains(logs,message=>message.StartsWith($"Confirmed ferry arrival: {from} to {to};",StringComparison.Ordinal));
        }
    }
    [Fact]
    public void GdanskToNynashamnResumesFromTheExitOrThreeHundredFortyMetersBeyondIt()
    {
        string? game=Environment.GetEnvironmentVariable("LINK_ETS2_ROUTE_TEST_GAME");
        Assert.SkipWhen(string.IsNullOrEmpty(game),"Set LINK_ETS2_ROUTE_TEST_GAME to the ETS2 installation directory.");
        using var mount=new OfficialArchiveMount(OfficialArchiveMount.FindInstalledArchives(game!));
        using var data=GameDataManager.FromMountedArchives(mount,Environment.GetEnvironmentVariable("LINK_ETS2_ROUTE_TEST_SIGN_CACHE"));
        var token=TestContext.Current.CancellationToken;
        var index=data.ReadTransportStations(token);
        var link=Assert.Single(index.DirectedLinks,item=>item.Source.Id=="gdansk"&&item.Target.Id=="nynashamn");
        var sectors=NearbyCameraScanner.SectorsNear(link.Source.Position,1800)
            .Concat(NearbyCameraScanner.SectorsNear(link.Target.Position,1800)).Distinct().ToArray();
        var window=new NearbyCameraScanner(data).ReadNearby(link.Source.Position,cancellationToken:token,
            coverage:MapScanCoverage.EntireMap(sectors)) with{Ferries=index};
        // Native directed passages on both sides of the official connection.
        ulong[] nodes=[0x02D28E3E496A0000,0x04BA07765AFB0002,0x04BA0776D40B0000,
            link.Source.NodeUid,link.Target.NodeUid,0x04AB8682F7E10003,0x5A7D5E8A93C90002,
            0x034D1D0A83200002,0x0355094433300000,0x03550942FE000000,0x5A7D610E63C90003,0x5A7D610D85490000];
        var routeNodes=nodes.Select((uid,i)=>new RouteNode(uid,(nodes.Length-i-1)*100,20)).ToArray();
        var time=DateTimeOffset.UnixEpoch.AddDays(2);
        var snapshot=RouteSnapshot.Parse(routeNodes,time);
        var transport=Assert.Single(index.OnRoute(snapshot));
        Assert.Equal((2,5),(transport.EntranceIndex,transport.ExitIndex));
        using var paths=new RoadPathSource(window);
        var components=paths.GetRouteComponents(snapshot);
        var before=Assert.Single(components,route=>route[^1].EndNodeUid==transport.EntranceUid);
        var after=Assert.Single(components,route=>route[0].StartNodeUid==transport.ExitUid);
        var shores=new[]{Reference(before),Reference(after)};

        foreach(int afterExit in new[]{0,340})
        {
            var store=new GameSnapshotStore();
            var guidance=new GuidanceCoordinator();
            var queued=new List<QueuedGuidanceSpeech>();
            guidance.Queued+=queued.Add;
            using var runtime=new NavigationRuntime(guidance:guidance);
            var host=new NavigationHostSession(guidance,runtime,new(guidance,new()),store);
            double entrance=shores[0].Starts[^1];
            double goal=shores[1].Starts[^1];
            Assert.True(goal>340);
            Frame(shores[0],entrance-7,0,false);
            var first=Frame(shores[0],entrance,1,false);
            var boarding=Assert.Single(queued,item=>item.EventId.StartsWith("ferry:",StringComparison.Ordinal));
            var boardingSeries=Assert.Single(guidance.Timeline.Sources.Single(source=>source.Source=="navigation").Sequences,
                sequence=>sequence.Id==boarding.SequenceId);
            Assert.Equal(new SdkPassageSpeechEnd(5,transport.ExitUid),boardingSeries.End);
            var arrival=Frame(shores[1],afterExit,2,true);
            Assert.Null(arrival.FerryArrival);
            Assert.Equal(first.SessionId,arrival.SessionId);
            Assert.Equal(first.NavigationRoute.ContinuityGeneration,arrival.NavigationRoute.ContinuityGeneration);
            Assert.Equal(TriggerDisposition.Queued,guidance.Scheduler.Disposition("navigation",boarding.TriggerId));
            Assert.True(guidance.Scheduler.IsConsumed("navigation",SpeechSequence.EndTriggerId(boardingSeries.Id)));
            var plan=Assert.Single(guidance.Timeline.Sources,source=>source.Source=="navigation");
            Assert.InRange(plan.PlayerAlongMeters,entrance+afterExit-.05,entrance+afterExit+.05);
            Assert.Contains(plan.ActionPlanning,action=>action.Kind==ManeuverKind.Destination);
            var final=Frame(shores[1],goal-1,3,true);
            Assert.Equal(nodes[^1],final.NavigationRoute.FullRoute.ConfirmedGoalUid);
            var finalPlan=Assert.Single(guidance.Timeline.Sources,source=>source.Source=="navigation");
            Assert.InRange(finalPlan.PlayerAlongMeters,entrance+goal-1.05,entrance+goal-.95);
            Assert.Single(queued,item=>item.EventId.StartsWith("ferry:",StringComparison.Ordinal));

            GameDataSnapshot Frame(RouteReferenceStructure shore,double along,int second,bool arrived)
            {
                int visit=Enumerable.Range(0,shore.Route.Count).First(index=>along<=shore.Starts[index+1]);
                var edge=shore.Route[visit];
                var line=new LanePolyline(edge.Points,edge.SegmentStarts);
                double local=along-shore.Starts[visit];
                var position=line.At(local);
                var direction=line.Heading(local);
                var now=time.AddSeconds(second);
                store.UpdateVehicle(new(position.X,position.Y,position.Z,Math.Atan2(-direction.X,-direction.Z)/Math.Tau,
                    5,500,true,false,(ulong)second+1,now));
                store.UpdateRoute(RouteSnapshot.Parse(arrived?routeNodes[5..]:routeNodes,now));
                var frame=store.Capture(now);
                host.Observe(frame,now,null);
                runtime.ProcessFrame(frame,window,now);
                guidance.Tick(frame,now);
                return frame;
            }
        }

        RouteReferenceStructure Reference(RouteComponent component)
            =>new(component.Select(edge=>RouteReferenceStructure.Reference(window,edge)).ToArray());
    }

}
