using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
namespace LinkEts2Nav.UnitTests;

public sealed partial class ComponentNavigationIntegrationTests
{
    [Trait("Group", "Maneuvers")]
    [Fact]
    public void CompleteTwoWayOneToOnePassagesDoNotInventAMissingComponent()
    {
        RouteEdge Edge(ulong a,ulong b,float start,float finish)
        {
            Vector3[] points=[new(0,0,start),new(0,0,finish)];
            var geometry=new NativeLaneGeometry(42,[new(0,points[0],points[1],points[1]-points[0],points[1]-points[0],[],[])]);
            var lane=new PrefabLanePath(42,a,b,0,0,0,0,1,1,[0],points,100){NativeGeometry=geometry};
            return new($"prefab:2A:{a}:{b}",a,b,points){LanePaths=[lane]};
        }
        var forward=Edge(1,2,0,100);var reverse=Edge(2,1,100,0);var detector=new NavigationManeuverDetector();
        Assert.Empty(detector.FindSequence([forward],0,[forward,reverse],out _,out bool unknown,out _));
        Assert.False(unknown);Assert.Empty(detector.Components.Issues);
    }

    [Trait("Group", "Maneuvers")]
    [Fact]
    public void UninterruptedOneToOnePrefabDoesNotCreateAFakeJunction()
    {
        var edge=HardJoin()[0];var lane=edge.LanePaths[0] with{CurveIndices=[0],NativeGeometry=new(42,[new(0,Vector3.Zero,new(100,0,0),new(100,0,0),new(100,0,0),[],[])])};
        edge=edge with{LanePaths=[lane],JoinPriority=null};
        Assert.Empty(new NavigationManeuverDetector().FindSequence([edge],0,[edge]));
    }
}
