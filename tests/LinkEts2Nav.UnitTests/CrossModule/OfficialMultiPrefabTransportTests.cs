using LinkEts2Nav.Map;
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
}
