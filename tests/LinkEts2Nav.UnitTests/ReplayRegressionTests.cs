using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

public sealed class ReplayRegressionTests
{
    [Fact]
    public void DuplicateSdkNodeDoesNotInvalidateTheRoute()
    {
        var results = ReplayFixtureDriver.ParseRoutes("duplicate-sdk-node.json").ToArray();
        Assert.Equal(new long[] { 106, 107 }, results.Select(result => result.Frame));
        Assert.All(results, result =>
        {
            var route = result.Route;
            Assert.Equal(RouteAvailability.Available, route.Availability);
            Assert.Equal(25, route.Nodes.Count);
            Assert.Single(route.Nodes, node => node.Uid == 6547376300548817402);
        });
        Assert.Equal(results[0].Route.Revision, results[1].Route.Revision);
    }

    [Fact]
    public void SwedishCameraUsesTheRaisedPostedLimitWithinTheSameRoadEnvironment()
    {
        var (frame, limit) = Assert.Single(ReplayFixtureDriver.ResolveSpeedLimits("swedish-camera-speed-limit.json"));
        Assert.Equal(4603, frame);
        Assert.Null(limit.MapIssue);
        Assert.Equal(80, limit.Kph);
        Assert.Contains("589432A896440001", limit.Reason);
    }
}
