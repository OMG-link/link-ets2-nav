using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

public sealed partial class FerryTravelTests
{
    private static readonly DateTimeOffset Now=new(2026,11,14,0,0,0,TimeSpan.Zero);
    private static VehicleSnapshot Pose(double x,double seconds,ulong clock=1,bool sdk=true)
        =>new(x,0,0,0,0,1000,sdk,false,clock,Now.AddSeconds(seconds));
    private static FerryTelemetrySample Raw(bool flag,string from="",string to="")=>new(flag,from,to,100);
    private static FerryTravelExpectation Expectation(float destination = 10000)
    {
        FerryPort Port(string id,ulong node,float x)=>new(id,id,node+100,node,new(x,0,0),node+200,[node+300],false);
        var from=Port("a",1,0);var to=Port("b",2,destination);
        FreeNavigationArea Area(string id,float x)=>new(id,[new(x-20,0,-20),new(x+20,0,-20),new(x+20,0,20),new(x-20,0,20)],[]);
        return new(new(from,to,301,302,999),Now,[Area("from",0)],[Area("to",destination)]);
    }
    private static GameSnapshotStore Store(bool initialFlag=false,string initialFrom="",string initialTo="")
    {
        var store=new GameSnapshotStore();store.UpdateVehicle(Pose(0,0),Raw(initialFlag,initialFrom,initialTo));
        store.UpdateRoute(RouteSnapshot.Parse([new(301,1000,10),new(999,0,0)],Now));
        store.ExpectFerry(Expectation());return store;
    }

    [Trait("Group", "Runtime")]
    [Fact]
    public void ToggleThenLatePayloadIsConfirmedBeforeTheSpaceSessionChanges()
    {
        var store=Store();string before=store.Capture(Now).SessionId;
        store.UpdateVehicle(Pose(10000,.1,2),Raw(true));
        Assert.True(store.Capture(Now.AddSeconds(.1)).IsTransportPending);
        Assert.False(store.Capture(Now.AddSeconds(.1)).IsVehicleUsable);
        store.UpdateVehicle(Pose(10000,.2,3),Raw(true,"a","b"));
        Assert.True(store.Capture(Now.AddSeconds(.2)).IsTransportPending);
        store.UpdateVehicle(Pose(10000,.3,4),Raw(true,"a","b"));
        var arrived=store.Capture(Now.AddSeconds(.3));
        Assert.False(arrived.IsTransportPending);Assert.True(arrived.IsVehicleUsable);
        Assert.NotEqual(before,arrived.SessionId);Assert.NotNull(arrived.FerryArrival);
        Assert.Equal(before,arrived.FerryArrival.PreviousSessionId);Assert.Equal(arrived.SessionId,arrived.FerryArrival.CurrentSessionId);
        Assert.Equal("a",arrived.FerryUse!.SourceId);Assert.Equal(RouteAvailability.Available,arrived.RouteAvailability);
    }

    [Trait("Group", "Runtime")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AShortCrossingConfirmsEvidenceBeforeOrAfterArrival(bool late)
    {
        var store = Store();
        store.ExpectFerry(Expectation(189));
        var initial = store.Capture(Now);
        if (late)
        {
            store.UpdateVehicle(Pose(189, .1, 2), Raw(true));
            Assert.True(store.Capture(Now.AddSeconds(.1)).IsTransportPending);
        }
        store.UpdateVehicle(Pose(late ? 189 : 0, .2, 3), Raw(true, "a", "b"));
        Assert.Null(store.Capture(Now.AddSeconds(.2)).FerryArrival);
        store.UpdateVehicle(Pose(late ? 189 : 0, .3, 4), Raw(true, "a", "b"));
        if (!late)
        {
            Assert.Null(store.Capture(Now.AddSeconds(.3)).FerryArrival);
            store.UpdateVehicle(Pose(189, .4, 5), Raw(true, "a", "b"));
        }
        var arrival = store.Capture(Now.AddSeconds(.4));
        Assert.False(arrival.IsTransportPending);
        Assert.Equal(initial.SessionId, Assert.IsType<VerifiedFerryArrival>(arrival.FerryArrival).PreviousSessionId);
        Assert.NotEqual(initial.SessionId, arrival.SessionId);
        Assert.Equal(initial.NavigationRoute.ContinuityGeneration, arrival.NavigationRoute.ContinuityGeneration);
    }

    [Trait("Group", "Runtime")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AShortMoveWithoutMatchingEvidenceExpiresInTheSameDrivingSession(bool updateAtExpiry)
    {
        var store = Store();
        store.ExpectFerry(Expectation(189));
        var initial = store.Capture(Now);
        store.UpdateVehicle(Pose(189, .1, 2), Raw(true, "a", "other"));
        store.UpdateVehicle(Pose(189, .2, 3), Raw(true, "a", "other"));
        Assert.True(store.Capture(Now.AddSeconds(.2)).IsTransportPending);
        if (updateAtExpiry)
            store.UpdateVehicle(Pose(189, 1.2, 4), Raw(true, "a", "other"));
        var expired = store.Capture(Now.AddSeconds(1.2));
        Assert.False(expired.IsTransportPending);
        Assert.Null(expired.FerryArrival);
        Assert.Equal(initial.SessionId, expired.SessionId);
        Assert.Equal(initial.NavigationRoute.ContinuityGeneration, expired.NavigationRoute.ContinuityGeneration);
    }

    [Trait("Group", "Runtime")]
    [Fact]
    public void AnEmptyRouteWhileWaitingForFerryProofCannotClearTheJourney()
    {
        var store = Store();
        var initial = store.Capture(Now);
        store.UpdateVehicle(Pose(10000, .1, 2), Raw(true));
        store.UpdateRoute(RouteSnapshot.Parse([], Now.AddSeconds(.1)));
        var pending = store.Capture(Now.AddSeconds(.1));
        Assert.True(pending.IsTransportPending);
        Assert.Equal(RouteAvailability.None, pending.Route.Availability);
        Assert.Equal(RouteAvailability.Invalid, pending.RouteAvailability);
        Assert.Same(initial.NavigationRoute.FullRoute, pending.NavigationRoute.FullRoute);
        store.UpdateVehicle(Pose(10000, .2, 3), Raw(true, "a", "b"));
        store.UpdateVehicle(Pose(10000, .3, 4), Raw(true, "a", "b"));
        store.UpdateRoute(RouteSnapshot.Parse([new(999, 0, 0)], Now.AddSeconds(.3)));
        var arrived = store.Capture(Now.AddSeconds(.3));
        Assert.NotNull(arrived.FerryArrival);
        Assert.Equal(initial.NavigationRoute.ContinuityGeneration, arrived.NavigationRoute.ContinuityGeneration);
    }

    [Trait("Group", "Runtime")]
    [Theory][InlineData(false)][InlineData(true)]
    public void AStableOldNonemptyPayloadDoesNotConsumeTheNewEventEdge(bool initialFlag)
    {
        var store=Store(initialFlag,"oldA","oldB");
        store.UpdateVehicle(Pose(0,.1,2),Raw(!initialFlag,"oldA","oldB"));
        store.UpdateVehicle(Pose(0,.2,3),Raw(!initialFlag,"oldA","oldB"));
        store.UpdateVehicle(Pose(10000,.3,4),Raw(!initialFlag,"a","b"));
        store.UpdateVehicle(Pose(10000,.4,5),Raw(!initialFlag,"a","b"));
        Assert.NotNull(store.Capture(Now.AddSeconds(.4)).FerryArrival);
    }

    [Trait("Group", "Runtime")]
    [Theory]
    [InlineData(true,"a","b",true,"a","b")] // A latched event at connection is not new.
    [InlineData(false,"","",false,"a","b")] // Payload changed without an edge.
    [InlineData(false,"","",true,"a","other")] // An unrelated event does not prove this crossing.
    public void MissingOrUnrelatedEventExpiresAsAnOrdinaryTeleport(bool oldFlag,string oldFrom,string oldTo,bool flag,string from,string to)
    {
        var store=Store(oldFlag,oldFrom,oldTo);string before=store.Capture(Now).SessionId;
        store.UpdateVehicle(Pose(10000,.1,2),Raw(flag,from,to));
        store.UpdateVehicle(Pose(10000,.2,3),Raw(flag,from,to));
        var expired=store.Capture(Now.AddSeconds(1.2)); // No further SDK sample is required to expire.
        Assert.False(expired.IsTransportPending);Assert.Null(expired.FerryArrival);Assert.NotEqual(before,expired.SessionId);
        Assert.Equal(RouteAvailability.Unknown,expired.RouteAvailability);
    }

    [Trait("Group", "Runtime")]
    [Theory][InlineData(false)][InlineData(true)]
    public void SdkReconnectAndSimulationRewindAreNeverExempted(bool sdkChange)
    {
        var store=Store();store.UpdateVehicle(Pose(0,.1,10),Raw(true,"a","b"));
        store.UpdateVehicle(Pose(0,.2,11),Raw(true,"a","b"));
        store.UpdateVehicle(Pose(10000,.3,sdkChange?12UL:1UL,!sdkChange),Raw(true,"a","b"));
        var data=store.Capture(Now.AddSeconds(.3));Assert.Null(data.FerryArrival);Assert.False(data.IsTransportPending);
    }

    [Trait("Group", "Runtime")]
    [Fact]
    public void EventAndLocationMustBothMatchTheRegisteredDestination()
    {
        var store=Store();store.UpdateVehicle(Pose(0,.1,2),Raw(true,"a","b"));
        store.UpdateVehicle(Pose(0,.2,3),Raw(true,"a","b"));
        store.UpdateVehicle(Pose(12000,.3,4),Raw(true,"a","b"));
        var data=store.Capture(Now.AddSeconds(.3));Assert.Null(data.FerryArrival);Assert.False(data.IsTransportPending);
    }

    [Trait("Group", "Runtime")]
    [Fact]
    public void ArrivalUsesTheRealUnloadPositionInsteadOfAnActivationPointRadius()
    {
        var store=Store();var expected=Expectation();
        expected=expected with{Leg=expected.Leg with{Target=expected.Leg.Target with{UnloadPosition=new(12000,0,0)}},ArrivalAreas=[]};
        store.ExpectFerry(expected);store.UpdateVehicle(Pose(0,.1,2),Raw(true,"a","b"));
        store.UpdateVehicle(Pose(0,.2,3),Raw(true,"a","b"));store.UpdateVehicle(Pose(12000,.3,4),Raw(true,"a","b"));
        Assert.NotNull(store.Capture(Now.AddSeconds(.3)).FerryArrival);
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
