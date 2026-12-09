using System.Globalization;
using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Runtime;

/// <summary>Fixed sampled mileage of the directed visits, shared by every route consumer.</summary>
internal sealed class RouteReferenceStructure
{
    private readonly RouteEdge?[] sampled;
    internal IReadOnlyList<RouteEdge> Route { get; }
    internal IReadOnlyList<double> Starts { get; }
    internal IReadOnlyList<LaneRouteSection> Lanes { get; }
    internal IReadOnlyList<long>? UnavoidableVisits { get; }

    internal RouteReferenceStructure(IReadOnlyList<RouteEdge> route,IReadOnlyList<long>? unavoidableVisits=null,RouteReferenceStructure? previous=null)
    {
        Route = route;
        UnavoidableVisits = unavoidableVisits;
        sampled = new RouteEdge[route.Count];
        var starts = new double[route.Count + 1];
        int prefix=0;
        if(previous is not null)
            while(prefix<route.Count&&prefix<previous.Route.Count&&(ReferenceEquals(route[prefix],previous.Route[prefix])
                ||ReferenceEquals(route[prefix].Points,previous.Route[prefix].Points)
                    &&route[prefix].SegmentStarts.SequenceEqual(previous.Route[prefix].SegmentStarts)))
            {
                starts[prefix+1]=previous.Starts[prefix+1];
                sampled[prefix]=previous.sampled[prefix];
                prefix++;
            }
        for(int i=prefix;i<route.Count;i++)starts[i+1]=starts[i]+RouteGeometry.Length(route[i]);
        Starts = starts;
        Lanes = Array.AsReadOnly(route.Select((edge,visit)=>(edge,visit)).Where(item=>item.edge.ReferenceLane is not null)
            .Select(item=>new LaneRouteSection(item.edge.Id,item.edge.ReferenceLane!,item.visit)).ToArray());
    }

    internal RouteReferenceProjection? Project(int? visit, Vector3 position)
    {
        if (visit is not int i) return null;
        var edge = sampled[i] ??= Route[i] with { Points = SampledGeometry.Expand(Route[i].Points) };
        if (RouteGeometry.ProjectOnEdge(edge, position) is not { } point) return null;
        return new(this, i, position, Vector3.Lerp(edge.Points[point.Segment], edge.Points[point.Segment + 1], (float)point.Fraction),
            point.Segment, point.Fraction, point.Along);
    }

    internal static RouteEdge Reference(NearbyMapSnapshot nearby, RouteEdge edge)
    {
        if (edge.LanePaths.Count != 0)
        {
            var lane = edge.LanePaths.MinBy(lane => lane.LengthMeters)!;
            var reference = ReferenceEquals(edge.Points,lane.Points)&&edge.SegmentStarts.SequenceEqual(lane.SegmentStarts)
                ?edge:lane.NativeGeometry is not null?PrefabPathGeometry.WithReferenceLane(edge,lane)
                :edge with{Points=lane.Points,SegmentStarts=lane.SegmentStarts};
            return reference with{ReferenceLane=lane};
        }
        if (nearby.Data is { } data && ulong.TryParse(edge.Id, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong uid)
            && nearby.Map.MapItems.GetValueOrDefault(uid) is Road road)
        {
            var lane = CameraCoverage.RoadLanes(data, road, materialize: false)
                .FirstOrDefault(lane => lane.PlayerAllowed && lane.Passage.StartNodeUid == edge.StartNodeUid);
            if (lane is not null) return edge with { Points = lane.ReferencePoints, ControlPositions = (edge.EntryInterface, edge.ExitInterface) };
        }
        return nearby.CameraProjections?.For(edge) is { } passage
            ? edge with { Points = passage.Reference.Points, SegmentStarts = passage.Reference.SegmentStarts,
                ControlPositions = (edge.EntryInterface, edge.ExitInterface) }
            : edge;
    }
}

internal sealed record RouteReferenceProjection(RouteReferenceStructure Structure, int Visit, Vector3 VehiclePosition,
    Vector3 Point, int Segment, double Fraction, double SegmentAlong)
{
    internal IReadOnlyList<long> PassageIds { get; init; } = Structure.UnavoidableVisits ?? [];
    internal double Along => Structure.Starts[Visit] + SegmentAlong;
}
