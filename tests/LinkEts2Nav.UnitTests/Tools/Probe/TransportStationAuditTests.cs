using System.Numerics;
using System.Text.Json;
using LinkEts2Nav.Map;
using LinkEts2Nav.Probe;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

[Trait("Group","Tools")]
public sealed class TransportStationAuditTests
{
    [Fact]
    public void ADefinitionMissingFromTheIndexFailsTheAuditInItsOwnDirection()
    {
        var map=new TruckLib.ScsMap.Map();
        var approachA=Road.Add(map,new(-200,0,0),new(-100,0,0),default);
        var approachB=Road.Add(map,new(900,0,0),new(950,0,0),default);
        FerryMapFixture.AddPort(map,approachA.ForwardNode,Vector3.Zero,"a");
        FerryMapFixture.AddPort(map,approachB.ForwardNode,new(1000,0,0),"b");
        var index=new FerryJourneyIndex(map,[("a","b")]);
        string path=Path.GetTempFileName();
        try
        {
            Assert.Equal(1,TransportStationAudit.Run(index,[("a","b"),("b","a")],path,"fixture",[]));
            using var report=JsonDocument.Parse(File.ReadAllText(path));
            var root=report.RootElement;
            Assert.Equal(2,root.GetProperty("checkedConnections").GetInt32());
            Assert.Equal(1,root.GetProperty("failed").GetInt32());
            var results=root.GetProperty("results").EnumerateArray().ToArray();
            Assert.Equal(JsonValueKind.Null,results[0].GetProperty("failure").ValueKind);
            Assert.Equal("b",results[1].GetProperty("source").GetString());
            Assert.Equal("a",results[1].GetProperty("target").GetString());
            Assert.Contains("missing",results[1].GetProperty("failure").GetString());
        }
        finally { File.Delete(path); }
    }
}
