using System.Collections;
using System.Numerics;
using LinkEts2Nav.Core;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Maneuvers")]
public sealed class ComponentProjectionMileageTests
{
    [Fact]
    public void TwoResumedActionsShareReferenceStationsWithoutReadingPrefixGeometry()
    {
        var prefix=new ObservedPoints([Vector3.Zero,new(0,0,100)]);
        RouteEdge Edge(int visit)=>new($"edge-{visit}",(ulong)visit+1,(ulong)visit+2,
            [new(0,0,visit*100),new(0,0,(visit+1)*100)]);
        RouteEdge[] route=[Edge(0) with{Points=prefix},Edge(1),Edge(2),Edge(3),Edge(4)];
        var starts=RouteGeometry.Stations(route);
        ComponentBoundary Boundary(int visit,double offset)=>new(route[visit].Id,offset,new(0,0,(float)(visit*100+offset)))
            {StartNodeUid=route[visit].StartNodeUid,EndNodeUid=route[visit].EndNodeUid};
        ComponentPassageContinuity Fact(int visit)=>new(route[visit].Id,1,route[visit].StartNodeUid,route[visit].EndNodeUid,false,
            ComponentContinuityKind.Natural,Boundary(visit,20),Boundary(visit+1,12),null,null,[],[],1,1,1,null,[]);
        var baseline=new[]{1,3}.Select(visit=>Assert.Single(ComponentManeuverProjection.Build(route,visit,[Fact(visit)],[]).Actions)).ToArray();
        prefix.Reads=0;
        var resumed=new[]{1,3}.Select(visit=>Assert.Single(ComponentManeuverProjection.Build(route,visit,[Fact(visit)],[],
            null,null,starts).Actions)).ToArray();

        Assert.Equal(0,prefix.Reads);
        Assert.Equal(baseline,resumed);
        Assert.Equal([120d,320d],resumed.Select(action=>action.DistanceMeters));
        Assert.Equal([212d,412d],resumed.Select(action=>action.EndDistanceMeters!.Value));
    }

    private sealed class ObservedPoints(Vector3[] points) : IReadOnlyList<Vector3>
    {
        public int Reads { get; set; }
        public int Count { get { Reads++; return points.Length; } }
        public Vector3 this[int index] { get { Reads++; return points[index]; } }
        public IEnumerator<Vector3> GetEnumerator()
        {
            for(int i=0;i<points.Length;i++)yield return this[i];
        }
        IEnumerator IEnumerable.GetEnumerator()=>GetEnumerator();
    }
}
