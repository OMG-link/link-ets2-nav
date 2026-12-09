using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

public sealed partial class ReplayRegressionTests
{
    [Trait("Group", "TrafficRules")]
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
