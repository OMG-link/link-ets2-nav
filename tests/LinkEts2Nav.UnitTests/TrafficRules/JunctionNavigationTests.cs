using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public sealed partial class JunctionNavigationTests
{
    [Trait("Group", "TrafficRules")]
    [Fact]
    public void RearmNeedsNearPassageThenFiftyMetersSeparation()
    {
        var engine = new CameraWarningEngine();
        WarningSnapshot Data(double distance, CameraApproach approach=CameraApproach.RouteAhead) =>
            new("s","r",true,true,Now,[new("camera",approach,distance)]);
        Assert.Single(engine.Update(Data(490),Now));
        Assert.Empty(engine.Update(Data(900),Now));
        Assert.Empty(engine.Update(Data(490),Now));
        Assert.Single(engine.Update(Data(199),Now));
        Assert.Empty(engine.Update(Data(10,CameraApproach.Behind),Now));
        Assert.Empty(engine.Update(Data(49,CameraApproach.Behind),Now));
        Assert.Empty(engine.Update(Data(30),Now));
        Assert.Empty(engine.Update(Data(50,CameraApproach.Behind),Now));
        Assert.Empty(engine.Update(Data(600,CameraApproach.Behind),Now));
        Assert.Single(engine.Update(Data(490),Now));
    }
}
