using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Runtime;

internal readonly record struct SdkRoutePosition(long Ordinal,ulong NodeUid)
{
    internal bool HasReached(long ordinal,ulong uid)=>Ordinal>ordinal||Ordinal==ordinal&&NodeUid==uid;
}

internal sealed record AlignedNavigationFrame(double RouteOrigin, double PlayerAlong, string CoordinateFrame,
    NavigationManeuver[] Upcoming, IReadOnlyList<NavigationManeuver> PlannedActions,
    bool ConfirmedContinuation, double ConfirmedAhead, double ContinuationEnd,
    double? CurrentPassageEnd, string? CurrentJunction, double? LastActionEnd, NavigationManeuver? Next, SdkRoutePosition? SdkPosition);

/// <summary>Projects component-local route facts onto the driver's stable progress frame.</summary>
internal sealed class NavigationRouteProgress
{
    private readonly RouteProgressTracker tracker = new();
    private RouteComponent? priorComponent;
    private long priorGeneration;
    private string? session;
    private double routeOrigin;
    private RouteReferenceProjection? priorProjection;
    private long priorFirstOrdinal;

    public AlignedNavigationFrame Align(string sessionId, long geometryGeneration, RouteComponent route,
        NavigationStructurePlan structure, double along, bool structuralUpdate, bool yardApproach,
        RouteReferenceProjection? projection = null)
        => TryAlign(sessionId,geometryGeneration,route,structure,along,structuralUpdate,yardApproach,projection,false)!;

    internal AlignedNavigationFrame? TryAlign(string sessionId,long geometryGeneration,RouteComponent route,
        NavigationStructurePlan structure,double along,bool structuralUpdate,bool yardApproach,
        RouteReferenceProjection? projection,bool requireAnchor,long firstOrdinal=0,
        IReadOnlyCollection<SdkTransportPassage>? transports=null)
    {
        if(projection is {} locatedTransport&&transports is {Count:>0})
        {
            // Float world coordinates and the sampled reference can differ at the same SDK node.
            const double nodeToleranceMeters=.01;
            int visit=locatedTransport.Visit;
            var range=route.SourceNodeRanges[visit];
            var edge=route[visit];
            var starts=locatedTransport.Structure.Starts;
            if(Math.Abs(along-starts[visit+1])<=nodeToleranceMeters&&transports.Any(passage=>
                passage.EntranceOrdinal==firstOrdinal+range.End&&passage.EntranceUid==edge.EndNodeUid))
                along=starts[visit+1];
            else if(Math.Abs(along-starts[visit])<=nodeToleranceMeters&&transports.Any(passage=>
                passage.ExitOrdinal==firstOrdinal+range.Start&&passage.ExitUid==edge.StartNodeUid))
                along=starts[visit];
        }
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
            if(knownOrigin is null&&priorComponent is {} previousRoute&&projection is {} arrived)
            {
                long first=firstOrdinal+route.SourceNodeRanges[0].Start;
                var reached=SdkPosition(route,arrived,along,firstOrdinal);
                foreach(var transport in transports??[])
                {
                    if(!reached.HasReached(transport.ExitOrdinal,transport.ExitUid))continue;
                    double? entry=Station(previousRoute,priorProjection?.Structure.Starts??RouteGeometry.Stations(previousRoute),
                        priorFirstOrdinal,transport.EntranceOrdinal,transport.EntranceUid);
                    if(entry is null)continue;
                    double? exit=Station(route,arrived.Structure.Starts,firstOrdinal,transport.ExitOrdinal,transport.ExitUid);
                    if(exit is not null||first>transport.ExitOrdinal)
                    {
                        knownOrigin=routeOrigin+entry.Value-(exit??0);
                        break;
                    }
                }
            }
            bool hasVisitIdentities=priorProjection?.PassageIds.Count>0&&projection?.PassageIds.Count>0;
            if(requireAnchor&&hasVisitIdentities&&knownOrigin is null)return null;
            if(tracker.Update(sessionId,route,0,knownOrigin,requireAnchor) is not {} aligned)return null;
            routeOrigin=aligned;
            priorComponent=route;priorGeneration=geometryGeneration;priorFirstOrdinal=firstOrdinal;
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
        var currentSpecial=structure.SpecialRanges.FirstOrDefault(t=>along>=t.Range.StartMeters&&along<t.Range.EndMeters);
        var currentJunction=yardApproach?null:currentRing is {} ring?"roundabout:"+ring.RingId:
            currentSpecial?.Action?.JunctionId??CurrentJunction(structure,along);
        var lastAction=structure.Actions.LastOrDefault(NavigationEventPlanner.IsNavigationAction);
        double? lastActionEnd=lastAction?.EndDistanceMeters??(lastAction?.SdkPassageEnd is not null?lastAction.DistanceMeters:null);
        double continuationEnd=structure.ConfirmationEndAfter(lastActionEnd??along);
        double? componentEnd=structure.Actions.Where(NavigationEventPlanner.IsNavigationAction)
            .Where(m=>m.DistanceMeters<along&&m.EndDistanceMeters>=along).Select(m=>m.EndDistanceMeters).FirstOrDefault();
        if(!yardApproach&&currentRing is {StartsInside:true})componentEnd=currentRing.EndMeters;
        if(!yardApproach&&currentSpecial is {StartsInside:true,AwaitingExit:false})componentEnd=currentSpecial.Range.EndMeters;
        return new(routeOrigin, playerAlong, tracker.Frame, upcoming, plannedActions, confirmedContinuation,
            confirmedAhead, continuationEnd, componentEnd, currentJunction, lastActionEnd, next,
            projection is {} located?SdkPosition(route,located,along,firstOrdinal):null);
    }

    private static SdkRoutePosition SdkPosition(RouteComponent route,RouteReferenceProjection position,double along,long firstOrdinal)
    {
        var range=route.SourceNodeRanges[position.Visit];
        var edge=route[position.Visit];
        return along>=position.Structure.Starts[position.Visit+1]-.0001
            ?new(firstOrdinal+range.End,edge.EndNodeUid):new(firstOrdinal+range.Start,edge.StartNodeUid);
    }

    private static double? Station(RouteComponent route,IReadOnlyList<double> starts,long firstOrdinal,long ordinal,ulong uid)
    {
        for(int visit=0;visit<route.Count;visit++)
        {
            var range=route.SourceNodeRanges[visit];
            if(firstOrdinal+range.Start==ordinal&&route[visit].StartNodeUid==uid)return starts[visit];
            if(firstOrdinal+range.End==ordinal&&route[visit].EndNodeUid==uid)return starts[visit+1];
        }
        return null;
    }

    internal void ResumeRouteSession(string nextSession)
    {
        session=nextSession;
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
