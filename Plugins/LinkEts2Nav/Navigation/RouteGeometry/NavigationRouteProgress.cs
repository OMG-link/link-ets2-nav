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
    private (ulong Exit,double Along)? transportExit;

    public AlignedNavigationFrame Align(string sessionId, long geometryGeneration, RouteComponent route,
        NavigationStructurePlan structure, double along, bool structuralUpdate, bool yardApproach,
        RouteReferenceProjection? projection = null)
        => TryAlign(sessionId,geometryGeneration,route,structure,along,structuralUpdate,yardApproach,projection,false)!;

    internal AlignedNavigationFrame? TryAlign(string sessionId,long geometryGeneration,RouteComponent route,
        NavigationStructurePlan structure,double along,bool structuralUpdate,bool yardApproach,
        RouteReferenceProjection? projection,bool requireAnchor)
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
                var priorVisits=previous.PassageIds.Select((id,index)=>(id,index)).ToDictionary(p=>p.id,p=>p.index);
                var shared=Enumerable.Range(0,current.PassageIds.Count).Where(index=>priorVisits.ContainsKey(current.PassageIds[index]))
                    .OrderBy(index=>Math.Abs(index-current.Visit)).FirstOrDefault(-1);
                if(shared>=0)
                    knownOrigin=routeOrigin+previous.Structure.Starts[priorVisits[current.PassageIds[shared]]]-current.Structure.Starts[shared];
            }
            if(transportExit is {} exit)
            {
                var starts=projection?.Structure.Starts??RouteGeometry.Stations(route);
                var exits=Enumerable.Range(0,route.Count).Where(index=>route[index].StartNodeUid==exit.Exit).Take(2).ToArray();
                if(exits.Length==1)knownOrigin=exit.Along-starts[exits[0]];
            }
            bool hasVisitIdentities=priorProjection?.PassageIds.Count>0&&projection?.PassageIds.Count>0;
            if(requireAnchor&&hasVisitIdentities&&knownOrigin is null)return null;
            if(tracker.Update(sessionId,route,0,knownOrigin,requireAnchor) is not {} aligned)return null;
            transportExit=null;
            routeOrigin=aligned;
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

    internal void ResumeAfterFerry(string nextSession,IReadOnlyList<FerryRouteLeg> routeLegs)
    {
        if(priorComponent is { } component)
        {
            var exits=routeLegs.Where(leg=>leg.EntranceUid==component[^1].EndNodeUid&&leg.ExitUid!=0)
                .Select(leg=>leg.ExitUid).Distinct().Take(2).ToArray();
            if(exits.Length==1)
                transportExit=(exits[0],routeOrigin+(priorProjection?.Structure.Starts[^1]??RouteGeometry.Stations(component)[^1]));
        }
        session = nextSession;
        tracker.ResumeAfterFerry(nextSession);
    }

    public void Reset()
    {
        tracker.Reset();
        priorComponent = null;
        priorProjection = null;
        transportExit = null;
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
