using System.Numerics;
using LinkEts2Nav.Core;
namespace LinkEts2Nav.Map;

public sealed record RoundaboutEntryPort(ulong NodeUid,Vector3 Position)
{
    public double Bearing { get; init; }
}
public sealed record RoundaboutExitPort(ulong BoundaryNodeUid,Vector3 Position)
{
    /// <summary>Native starts of exit-only branches; actual mileage is measured on the selected route.</summary>
    public IReadOnlyList<RoundaboutExitBranch> DepartureBranches { get; init; } = [];
    public IReadOnlyList<Vector3> DepartureCandidates=>DepartureBranches.Select(b=>b.Position).ToArray();
    public double Bearing { get; init; }
    public IReadOnlyList<RoundaboutCurveKey> Branches { get; init; } = [];
}

public sealed record RoundaboutExitBranch(RoundaboutCurveKey Curve,Vector3 Position);

public readonly record struct RoundaboutBearingFrame(double CenterX,double CenterZ,int Direction)
{
    public double Bearing(Vector3 p)=>Direction*Math.Atan2(p.Z-CenterZ,p.X-CenterX);
}

/// <summary>Physical directed interfaces ordered around one reference center, independent of ring connectivity.</summary>
public static class RoundaboutPorts
{
    public static (RoundaboutEntryPort[] Entries,RoundaboutExitPort[] Exits,double Length,
        RoundaboutBearingFrame Frame,IReadOnlySet<ulong> InternalNodes) Build(
        IReadOnlyDictionary<RoundaboutCurveKey,RoundaboutCurve> graph,
        IReadOnlyList<RoundaboutCurveKey> ring,IReadOnlyList<ulong> members,CancellationToken token=default)
    {
        var boundary=RoundaboutBoundary.Build(graph,ring,members);
        double weight=0,centerX=0,centerZ=0,area=0;
        var origin=graph[ring[0]].Points[0];
        // Length weighting avoids bias from uneven sampling densities.
        foreach(var key in ring)
        {
            token.ThrowIfCancellationRequested();
            var points = SampledGeometry.Expand(graph[key].Points);
            for(int i=1;i<points.Count;i++)
            {
                var a=points[i-1];var b=points[i];double length=RouteGeometry.SegmentLength(a,b);
                weight+=length;centerX+=((double)a.X+b.X)*.5*length;centerZ+=((double)a.Z+b.Z)*.5*length;
                area+=(double)(a.X-origin.X)*(b.Z-origin.Z)-(double)(b.X-origin.X)*(a.Z-origin.Z);
            }
        }
        var frame=new RoundaboutBearingFrame(centerX/weight,centerZ/weight,area>=0?1:-1);
        var departures=RoundaboutExitGeometry.Build(boundary,token);
        return (boundary.Entries.Select(p=>new RoundaboutEntryPort(p.NodeUid,p.Position){Bearing=frame.Bearing(p.Position)}).ToArray(),
            boundary.Exits.Select(p=>new RoundaboutExitPort(p.NodeUid,p.Position)
                {Bearing=frame.Bearing(p.Position),Branches=p.Curves,DepartureBranches=departures[p.NodeUid]}).ToArray(),
            weight,frame,boundary.InternalNodes);
    }
}
