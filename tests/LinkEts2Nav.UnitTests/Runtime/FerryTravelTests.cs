using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public sealed partial class FerryTravelTests
{
    private static readonly DateTimeOffset Now=new(2026,11,14,0,0,0,TimeSpan.Zero);
    private static VehicleSnapshot Pose(double x,double seconds,ulong clock=1,bool sdk=true)
        =>new(x,0,0,0,0,1000,sdk,false,clock,Now.AddSeconds(seconds));
    private static FerryTelemetrySample Raw(bool flag,string from="",string to="")=>new(flag,from,to,100);

    private static FerryJourneyIndex Stations(float destination=10000,bool train=false,float unloadOffset=0,
        bool alternateDirection=false,bool withArea=false,bool ambiguous=false)
    {
        var map=new TruckLib.ScsMap.Map();
        Ferry Port(string id,float x)
        {
            var road=Road.Add(map,new(x,0,-200),new(x,0,-100),default);
            var port=FerryMapFixture.AddPort(map,road.ForwardNode,new(x,0,0),id);
            port.TrainTransport=train;
            return port;
        }
        var a=Port("a",0);
        var b=Port("b",destination);
        b.UnloadOffset=new(unloadOffset,0,0);
        if(ambiguous)Port("c",10);
        if(alternateDirection){Port("c",2000);Port("d",4000);}
        (string,string)[] links=ambiguous?[("a","b"),("c","b")]
            :alternateDirection?[("b","a"),("a","c"),("d","b")]:[("a","b")];
        var area=new FreeNavigationArea(a.Prefab.Uid.ToString("X16"),[new(25,8,-10),new(50,8,-10),new(50,8,10),new(25,8,10)],[]);
        return new(new GameMapData(map),links,null,prefab=>withArea&&prefab.Uid==a.Prefab.Uid?[area]:[]);
    }

    private static GameSnapshotStore Store()
    {
        var store=new GameSnapshotStore();
        store.SetTransportStations(Stations());
        store.UpdateVehicle(Pose(0,0));
        store.UpdateRoute(RouteSnapshot.Parse([new(301,1000,10),new(999,0,0)],Now));
        return store;
    }

    [Trait("Group", "Runtime")]
    [Theory]
    [InlineData(10000,false)]
    [InlineData(189,false)]
    [InlineData(189,true)]
    public void TwoStationPositionsConfirmTheMoveImmediatelyEvenWithoutARoute(int destination,bool train)
    {
        var store=new GameSnapshotStore();
        store.SetTransportStations(Stations(destination,train));
        store.UpdateVehicle(Pose(0,0));
        var departing=store.Capture(Now);
        store.UpdateVehicle(Pose(destination,.1,2));
        var arrived=store.Capture(Now.AddSeconds(.1));
        var confirmed=Assert.IsType<VerifiedFerryArrival>(arrived.FerryArrival);
        Assert.Equal(train?TransportKind.Train:TransportKind.Ferry,confirmed.Kind);
        Assert.Equal("a",confirmed.SourceId);
        Assert.Equal("b",confirmed.TargetId);
        Assert.Equal(departing.SessionId,confirmed.PreviousSessionId);
        Assert.Equal(arrived.SessionId,confirmed.CurrentSessionId);
        Assert.NotEqual(departing.SessionId,arrived.SessionId);
        Assert.True(arrived.IsVehicleUsable);
        store.UpdateVehicle(Pose(destination,.2,3));
        Assert.Same(confirmed,store.Capture(Now.AddSeconds(.2)).FerryArrival);
    }

    [Trait("Group", "Runtime")]
    [Theory]
    [InlineData(0,10,0,0,false)]    // Only one station.
    [InlineData(30,189,0,0,false)]  // Arrival position only.
    [InlineData(0,150,0,0,false)]   // Departure position only.
    [InlineData(0,189,4,0,false)]   // Wrong departure level.
    [InlineData(0,189,0,4,false)]   // Wrong unloading level.
    [InlineData(0,189,0,0,true)]    // Only the reverse connection exists.
    public void OrdinaryMovesContinueWithoutTransport(int from,int to,int fromY,int toY,bool reverse)
    {
        var store=new GameSnapshotStore();
        store.SetTransportStations(Stations(189,alternateDirection:reverse));
        store.UpdateVehicle(Pose(from,0) with{Y=fromY});
        var previous=store.Capture(Now);
        store.UpdateVehicle(Pose(to,.1,2) with{Y=toY});
        var arrived=store.Capture(Now.AddSeconds(.1));
        Assert.Null(arrived.FerryArrival);
        Assert.Equal(previous.SessionId,arrived.SessionId);
        Assert.True(arrived.IsVehicleUsable);
    }

    [Trait("Group", "Runtime")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ActivationAndUnloadRangesAndFreeAreasUseTheStationsOwnLevel(bool onLevel)
    {
        var store=new GameSnapshotStore();
        store.SetTransportStations(Stations(unloadOffset:2000,withArea:true));
        store.UpdateVehicle(Pose(40,0) with{Y=onLevel?8:12});
        store.UpdateVehicle(Pose(12000,.1,2));
        Assert.Equal(onLevel,store.Capture(Now.AddSeconds(.1)).FerryArrival is not null);
        var activationOnly=new GameSnapshotStore();
        activationOnly.SetTransportStations(Stations(unloadOffset:2000));
        activationOnly.UpdateVehicle(Pose(0,0));
        activationOnly.UpdateVehicle(Pose(10000,.1,2));
        Assert.Null(activationOnly.Capture(Now.AddSeconds(.1)).FerryArrival);
    }

    [Trait("Group", "Runtime")]
    [Fact]
    public void TransportUsesTheLastValidPositionAndPreservesRouteContinuity()
    {
        var store=Store();
        var previous=store.Capture(Now);
        store.UpdateVehicle(Pose(double.NaN,.1,2));
        store.UpdateVehicle(Pose(10000,.2,3));
        var arrived=store.Capture(Now.AddSeconds(.2));
        Assert.NotNull(arrived.FerryArrival);
        Assert.Equal(previous.NavigationRoute.ContinuityGeneration,arrived.NavigationRoute.ContinuityGeneration);
        Assert.Equal(RouteAvailability.Available,arrived.RouteAvailability);
    }

    [Trait("Group", "Runtime")]
    [Fact]
    public void PublishingStationsAfterAMapResetDoesNotReuseAnOldDeparturePosition()
    {
        var store=Store();
        var previous=store.Capture(Now);
        store.ResetMapState();
        store.SetTransportStations(Stations());
        store.UpdateVehicle(Pose(10000,.1,2));
        var captured=store.Capture(Now.AddSeconds(.1));
        Assert.Null(captured.FerryArrival);
        Assert.NotEqual(previous.SessionId,captured.SessionId);
        Assert.Equal(RouteAvailability.Unknown,captured.RouteAvailability);
    }

    [Trait("Group", "Runtime")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SdkReconnectAndSimulationRewindAreStillOrdinarySessionChanges(bool reconnect)
    {
        var store=Store();
        store.UpdateVehicle(Pose(0,.1,10));
        store.UpdateVehicle(Pose(10000,.2,reconnect?11UL:1UL,!reconnect));
        Assert.Null(store.Capture(Now.AddSeconds(.2)).FerryArrival);
    }

    [Trait("Group", "Runtime")]
    [Fact]
    public void AmbiguousStationCoverageNamesBothStations()
    {
        var index=Stations(ambiguous:true);
        var error=Assert.Throws<NavigationContractException>(()=>index.MatchTransfer(Vector3.Zero,new(10000,0,0)));
        Assert.Contains("stations a and c",error.Message);
    }

    [Trait("Group", "Runtime")]
    [Theory][InlineData(false)][InlineData(true)]
    public void AVerifiedCrossingPreservesTheOldGoalForArrivalReplanDetection(bool changedGoal)
    {
        var tracker=new NavigationJourneyTracker();
        GameDataSnapshot Data(string session,RouteSnapshot route)=>new(Pose(0,0),route,RouteAvailability.Available,session,true);
        var original=RouteSnapshot.Parse([new(1,2000,100),new(2,1000,50),new(3,0,0)],Now);
        Assert.Equal(NavigationJourneyNoticeKind.Start,tracker.Update(Data("old",original),Now).Notice!.Kind);
        Assert.True(tracker.ResumeAfterFerry("new"));
        var after=RouteSnapshot.Parse([new(2,1000,50),new(changedGoal?4UL:3UL,0,0)],Now);
        var result=tracker.Update(Data("new",after),Now);
        if(changedGoal)Assert.Equal(NavigationJourneyNoticeKind.Replanned,result.Notice!.Kind);
        else Assert.Null(result.Notice);
    }

    private sealed class WarningPlans : IWarningPlanner
    {
        public int Clears { get; private set; }
        public void ClearPlan() => Clears++;
        public void UpdatePlan(WarningSnapshot? snapshot, IReadOnlyList<PlannedCameraWarning> plans, DateTimeOffset now) { }
    }

    private sealed class NoAudio : IGuidanceAudioPlayer
    {
        public Task PlayAsync(string file, CancellationToken token) => throw new InvalidOperationException("Unexpected audio playback.");
    }
}
