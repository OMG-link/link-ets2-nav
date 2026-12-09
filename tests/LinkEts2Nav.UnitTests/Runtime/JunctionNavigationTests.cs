using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public sealed partial class JunctionNavigationTests
{
    [Trait("Group", "Runtime")]
    [Fact]
    public void SustainedZeroNavigationDiscardsRepeatedOldRouteButNotMissingOrTornData()
    {
        var store = new GameSnapshotStore();
        var oldRoute = RouteSnapshot.Parse([new(7, 1000, 30)], Now);
        for (int i=0;i<3;i++)
        {
            var time = Now.AddMilliseconds(i*600);
            store.UpdateVehicle(new(0,0,0,0,10,0,true,false,(ulong)(100+i),time));
            store.UpdateRoute(oldRoute with { ReceivedAt = time });
            Assert.Equal(i<2 ? RouteAvailability.Invalid : RouteAvailability.None, store.Capture(time).RouteAvailability);
        }
        var last = Now.AddMilliseconds(1200);
        store.UpdateRoute(RouteSnapshot.Parse([new(7, -1, 30)], last));
        Assert.Equal(RouteAvailability.Invalid, store.Capture(last).RouteAvailability);
        Assert.Equal(RouteAvailability.Stale, store.Capture(last.AddSeconds(4)).RouteAvailability);
    }

    [Trait("Group", "Runtime")]
    [Fact]
    public void FrozenSimulationCannotConfirmThatNavigationWasCleared()
    {
        var store = new GameSnapshotStore();
        for (int i=0;i<3;i++)
        {
            var time = Now.AddMilliseconds(i*600);
            store.UpdateVehicle(new(0,0,0,0,10,0,true,false,100,time));
            store.UpdateRoute(RouteSnapshot.Parse([new(7,1000,30)],time));
        }
        Assert.Equal(RouteAvailability.Invalid,store.Capture(Now.AddMilliseconds(1200)).RouteAvailability);
    }
}
