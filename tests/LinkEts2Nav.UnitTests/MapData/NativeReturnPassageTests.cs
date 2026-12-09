using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

public sealed partial class NativeReturnPassageTests
{
    [Trait("Group", "MapData")]
    [Fact]
    public void SingleInterfacePlacementUsesTheNativeMapRotation()
    {
        var (prefab,descriptor)=NativeReturn();prefab.Nodes[0].Position=new(100,5,200);
        prefab.Nodes[0].Rotation=Quaternion.CreateFromAxisAngle(Vector3.UnitY,MathF.PI/2);
        Assert.True(PrefabPlacement.TryCreate(prefab,descriptor,out var placement));
        var expected=prefab.Nodes[0].Position+Vector3.Transform(new Vector3(0,0,-10),prefab.Nodes[0].Rotation);
        Assert.True(Vector3.Distance(expected,placement.ToWorld(new(0,0,-10)))<.001);
    }
}
