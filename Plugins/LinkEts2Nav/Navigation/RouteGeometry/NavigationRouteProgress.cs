using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Runtime;

internal sealed record AlignedNavigationFrame(double RouteOrigin, double PlayerAlong, string CoordinateFrame,
    NavigationManeuver[] Upcoming, IReadOnlyList<NavigationManeuver> PlannedActions,
    bool ConfirmedContinuation, double ConfirmedAhead, double ContinuationEnd,
    double? CurrentPassageEnd, string? CurrentJunction, double? LastActionEnd, NavigationManeuver? Next);

/// <summary>Projects component-local route facts onto the driver's stable progress frame.</summary>
internal sealed class NavigationRouteProgress
{
    private readonly RouteProgressTracker tracker = new();
    private RouteComponent? priorComponent;
    private long priorGeneration;
    private string? session;
    private double routeOrigin;
    private RouteReferenceProjection? priorProjection;

    public AlignedNavigationFrame Align(string sessionId, long geometryGeneration, RouteComponent route,
        NavigationStructurePlan structure, double along, bool structuralUpdate, bool yardApproach,
        RouteReferenceProjection? projection = null)
    {
        if (session != sessionId)
        {
            priorComponent = null;
            priorProjection = null;
            session = sessionId;
        }
        if(structuralUpdate)
        {
            double? knownOrigin=priorComponent is not null && priorGeneration==geometryGeneration
                && ReferenceEquals(priorComponent.SourceNodeRanges,route.SourceNodeRanges)?routeOrigin:null;
            if (priorProjection is { } previous && projection is { } current)
            {
                long passage = current.PassageIds[current.Visit];
                for (int i = 0; i < previous.PassageIds.Count; i++)
                    if (previous.PassageIds[i] == passage)
                    {
                        knownOrigin = routeOrigin + previous.Structure.Starts[i] - current.Structure.Starts[current.Visit];
                        break;
                    }
            }
            routeOrigin=tracker.Update(sessionId,route,0,knownOrigin);
            priorComponent=route;priorGeneration=geometryGeneration;
        }
        priorProjection = projection;
        double playerAlong=routeOrigin+along;
        var upcoming=structure.Actions.Select(m=>Relative(m,along)).Where(m=>m.DistanceMeters>=0).ToArray();
        IReadOnlyList<NavigationManeuver> plannedActions=structuralUpdate
            ?[..structure.Actions.Where(m=>m.DistanceMeters<along &&
                (m.HasSdkVisitIdentity && structure.RoundaboutRanges.Count>0 ||
                    m.Kind==ManeuverKind.Straight && m.EndDistanceMeters>=along)).Select(m=>Relative(m,along)),..upcoming]
            :upcoming;
        bool confirmedContinuation=!yardApproach&&!upcoming.Any(NavigationEventPlanner.IsNavigationAction);
        double confirmedAhead=Math.Max(0,structure.ConfirmationEndAfter(along)-along);
        var next=upcoming.FirstOrDefault(NavigationEventPlanner.IsNavigationAction);
        var currentRing=structure.RoundaboutRanges.SingleOrDefault(r=>
            (along>r.StartMeters||r.StartsInside&&along==r.StartMeters)&&along<r.EndMeters);
        var currentJunction=yardApproach?null:currentRing is {} ring?"roundabout:"+ring.RingId:CurrentJunction(structure,along);
        double? lastActionEnd=structure.Actions.LastOrDefault(NavigationEventPlanner.IsNavigationAction)?.EndDistanceMeters;
        double continuationEnd=structure.ConfirmationEndAfter(lastActionEnd??along);
        double? componentEnd=structure.Actions.Where(NavigationEventPlanner.IsNavigationAction)
            .Where(m=>m.DistanceMeters<along&&m.EndDistanceMeters>=along).Select(m=>m.EndDistanceMeters).FirstOrDefault();
        if(!yardApproach&&currentRing is {StartsInside:true})componentEnd=currentRing.EndMeters;
        return new(routeOrigin, playerAlong, tracker.Frame, upcoming, plannedActions, confirmedContinuation,
            confirmedAhead, continuationEnd, componentEnd, currentJunction, lastActionEnd, next);
    }

    internal void ResumeAfterFerry(string nextSession)
    {
        session = nextSession;
        tracker.ResumeAfterFerry(nextSession);
    }

    public void Reset()
    {
        tracker.Reset();
        priorComponent = null;
        priorProjection = null;
        session = null;
        routeOrigin = 0;
    }

    internal static NavigationManeuver Relative(NavigationManeuver m,double along)=>m with
    {
        EntryDistanceMeters=m.EntryDistanceMeters-along,DistanceMeters=m.DistanceMeters-along,EndDistanceMeters=m.EndDistanceMeters-along,
        SpeechSequenceStartDistanceMeters=m.SpeechSequenceStartDistanceMeters-along,
        ApproachInterval=m.ApproachInterval is {} interval?new(interval.StartMeters-along,interval.EndMeters-along):null
    };

    private static string? CurrentJunction(NavigationStructurePlan plan,double along)
    {
        double offset=0;
        foreach(var edge in plan.Route)
        {
            double end=offset+RouteGeometry.Length(edge);
            if(along>offset && along<end)
            {
                if(!edge.Id.StartsWith("prefab:",StringComparison.Ordinal))return null;
                var parts=edge.Id.Split(':');
                return parts.Length==4 ? "prefab:"+parts[1] : null;
            }
            offset=end;
        }
        return null;
    }

}
