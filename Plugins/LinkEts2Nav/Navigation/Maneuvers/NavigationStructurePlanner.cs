using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
namespace LinkEts2Nav.Runtime;

/// <summary>Immutable route facts in one component-local coordinate system. No vehicle progress is stored here.</summary>
internal sealed record NavigationStructurePlan(IReadOnlyList<RouteEdge> Route,
    IReadOnlyList<NavigationManeuver> Actions,IReadOnlyList<LaneMergeObservation> Merges,
    IReadOnlyList<RoadForkDiagnostic> Forks,double ConfirmedUntil,bool Unresolved,double UnresolvedAlong)
{
    internal IReadOnlyList<(int Visit,NavigationManeuver Action)> NativeActions { get; init; }=[];
    internal IReadOnlyList<(int Visit,MissingMapObjects Issue)> Dependencies { get; init; }=[];
    internal int? FirstPendingVisit { get; init; }
    internal IReadOnlyList<int> RebuiltVisits { get; init; }=[];
    internal IReadOnlyDictionary<int,ConfirmedSilentMerge> SilentMerges { get; init; }=new Dictionary<int,ConfirmedSilentMerge>();
    internal IReadOnlyList<(int Visit,NavigationUnresolvedSpan Span,bool Ordinary)> VisitUnresolved { get; init; }=[];
    internal IReadOnlyList<RoutePlanningDiagnostic> Failures { get; init; }=[];
    internal MissingMapObjects? DestinationWait { get; init; }
    public IReadOnlyList<RoundaboutRouteRange> RoundaboutRanges {get;init;}=[];
    internal IReadOnlyList<SpecialStructurePassage> SpecialRanges { get; init; }=[];
    public AuxiliaryLaneIndex? Auxiliaries {get;init;}
    public LaneContractionView? Contractions {get;init;}
    public IReadOnlyList<NavigationUnresolvedSpan> UnresolvedSpans {get;init;}=[];
    public IReadOnlyList<NavigationUnresolvedSpan> OrdinaryUnresolvedSpans {get;init;}=[];
    internal double ActionConfirmedUntil=>Math.Min(ConfirmedUntil,UnresolvedAlong);
    /// <summary>Past ambiguity does not erase a later confirmed stretch. Active or future ambiguity remains a boundary.</summary>
    public double ConfirmationEndAfter(double boundary)
        =>Math.Min(ConfirmedUntil,UnresolvedSpans.FirstOrDefault(s=>s.EndMeters>boundary)?.StartMeters??double.PositiveInfinity);
}

/// <summary>Runs only when route topology or loaded map facts change.</summary>
internal sealed class NavigationStructurePlanner(Action<string>? log=null,Action<int,NavigationManeuver>? actionConstructed=null,
    Func<PlaceSpeechValue, bool>? canSpeakName=null)
{
    private readonly NavigationManeuverDetector detector=new();
    private readonly LaneMergeDetector mergeDetector=new();
    private NativeLaneGraph? fallbackGraph;
    private IReadOnlyList<RouteEdge>? fallbackEdges;
    private NearbyMapSnapshot? fallbackSnapshot;
    private ComponentContinuityIndex? fallbackComponents;
    internal int MergeOriginIndexBuildCount=>mergeDetector.OriginIndexBuildCount;

    public NavigationStructurePlan Build(IReadOnlyList<RouteEdge> route,RouteSnapshot sdkRoute,NearbyMapSnapshot nearby,RoadPathSource paths,LaneNavigationPlan? lanes,IReadOnlyList<int> sourceNodeIndices,AuxiliaryLaneIndex? auxiliaries=null,long firstNodeOrdinal=0,
        NavigationStructurePlan? previous=null,int firstChangedVisit=0,HashSet<int>? recheckVisits=null,IReadOnlyList<double>? referenceStarts=null)
    {
        var starts=referenceStarts??RouteGeometry.Stations(route);
        if(previous is not null)
        {
            if(previous.FirstPendingVisit is {} pending&&pending<route.Count)
            {
                firstChangedVisit=Math.Min(firstChangedVisit,pending);
                recheckVisits?.UnionWith(Enumerable.Range(pending,route.Count-pending));
            }
            foreach(var range in previous.RoundaboutRanges)
            {
                if(recheckVisits is not null&&recheckVisits.Any(range.ContainsVisit))
                    recheckVisits.UnionWith(Enumerable.Range(range.StartVisitIndex,range.EndVisitIndexExclusive-range.StartVisitIndex));
                if(range.StartVisitIndex<firstChangedVisit&&(range.EndVisitIndexExclusive>firstChangedVisit
                    ||range.EndsInside&&range.EndVisitIndexExclusive==firstChangedVisit&&firstChangedVisit<route.Count))
                    firstChangedVisit=range.StartVisitIndex;
            }
            firstChangedVisit=Math.Min(firstChangedVisit,recheckVisits?.DefaultIfEmpty(firstChangedVisit).Min()??firstChangedVisit);
            if(recheckVisits is null&&firstChangedVisit>0
                &&route[firstChangedVisit-1].JunctionLaneComponent?.InternalNodes is {} internalNodes
                &&internalNodes.Contains(route[firstChangedVisit-1].EndNodeUid))
            {
                firstChangedVisit--;
                while(firstChangedVisit>0&&internalNodes.Contains(route[firstChangedVisit].StartNodeUid))firstChangedVisit--;
            }
            double cut=Station(firstChangedVisit);
            double earliest=previous.NativeActions.Select(item=>item.Action).Where(action=>action.DistanceMeters<cut&&action.EndDistanceMeters>cut)
                .Select(action=>action.EntryDistanceMeters??action.DistanceMeters).DefaultIfEmpty(cut).Min();
            if(earliest<cut&&recheckVisits is null)
            {
                for(int visit=0;visit<firstChangedVisit;visit++)
                    if(Station(visit+1)>earliest){firstChangedVisit=visit;break;}
            }
        }
        bool hasDestination=route is RouteComponent confirmed&&NavigationDestination.IsTerminal(sdkRoute,confirmed);
        var ownership=new Lazy<MissingMapObjects?>(()=>hasDestination?NavigationDestination.PendingComponents(nearby,route[^1].EndNodeUid):null);
        // Discover the extents that suppress ordinary maneuvers before planning any visit.
        var ranges=RoundaboutRoutePlanner.Build(route,nearby.RoadStructures,sourceNodeIndices,firstNodeOrdinal,
            uid=>nearby.Map.Nodes.TryGetValue(uid,out var node)&&node is TruckLib.ScsMap.Node?node.Position:null,
            firstChangedVisit,previous?.RoundaboutRanges,starts,recheckVisits,confirmedInternalGoal:hasDestination,deferActions:true,
            confirmInternalGoal:()=>ownership.Value is null,actionConstructed:actionConstructed);
        var borders=BorderStationRoutePlanner.Build(route,sdkRoute,nearby.BorderStations,paths,sourceNodeIndices,firstNodeOrdinal,starts);
        bool InBorder(int visit)=>borders.Any(range=>range.ContainsVisit(visit));
        ranges=ranges.Where(range=>!Enumerable.Range(range.StartVisitIndex,range.EndVisitIndexExclusive-range.StartVisitIndex).Any(InBorder)).ToArray();
        var tolls=TollStationRoutePlanner.Build(route,sdkRoute,nearby.TollStations,ranges,paths,sourceNodeIndices,firstNodeOrdinal,starts);
        var specials=borders.Concat(tolls.Where(toll=>!Enumerable.Range(toll.Range.StartVisitIndex,
            toll.Range.EndVisitIndexExclusive-toll.Range.StartVisitIndex).Any(InBorder))).ToArray();
        foreach(var special in specials.Concat(previous?.SpecialRanges??[]))
        {
            var range=special.Range;
            if(range.StartVisitIndex<firstChangedVisit && range.EndVisitIndexExclusive>firstChangedVisit)
                firstChangedVisit=range.StartVisitIndex;
            if(range.StartVisitIndex<route.Count&&recheckVisits is not null&&recheckVisits.Any(range.ContainsVisit))
            {
                firstChangedVisit=Math.Min(firstChangedVisit,range.StartVisitIndex);
                recheckVisits.UnionWith(Enumerable.Range(range.StartVisitIndex,
                    Math.Min(route.Count,range.EndVisitIndexExclusive)-range.StartVisitIndex));
            }
        }
        bool Rebuilt(int visit)=>visit>=firstChangedVisit&&(recheckVisits is null||recheckVisits.Contains(visit));
        var earlier=previous?.NativeActions.Where(item=>!Rebuilt(item.Visit)&&item.Visit<route.Count).ToArray()??[];
        detector.MissingConnection=paths.DescribeMissingConnection;
        var graph=paths.GetNavigationGraph();
        if(!ReferenceEquals(fallbackEdges,graph)||!ReferenceEquals(fallbackSnapshot,nearby))
        {
            fallbackEdges=graph;fallbackSnapshot=nearby;
            fallbackGraph=nearby.NativeGraph??new(graph,[],nearby.TraceStructures());
            fallbackComponents=null;
        }
        var nativeGraph=fallbackGraph!;
        var components=nearby.Components??(fallbackComponents??=ComponentContinuityIndex.Build(nativeGraph,paths.DescribeMissingConnection));
        detector.Components.UseIndex(graph,components);
        var merges=(previous?.Merges.Where(merge=>merge.SourceVisitIndex<route.Count&&!Rebuilt(merge.SourceVisitIndex))??[]).ToList();
        Func<ulong,MapQueryIssue> describeMissingConnection=paths.DescribeMissingConnection;
        IReadOnlyList<LaneMergeObservation> PlanMerges(int visit)
        {
            var observations=mergeDetector.Find(route,nativeGraph,lanes,describeMissingConnection,visit,Station(visit),
                endVisitExclusive:visit+1);
            merges.AddRange(observations);
            return observations;
        }
        detector.FindSequence(route,0,graph,out double confirmedUntil,out bool unresolvedJoin,
            out double firstUnresolvedJoinAlong,lanes,ranges,firstChangedVisit,recheckVisits,previous?.SilentMerges,starts,
            stopAtMissing:true,specialRanges:specials,describeStationExit:paths.DescribeRouteBoundary,
            planMerges:PlanMerges,actionConstructed:actionConstructed);
        var visitUnresolved=(previous?.VisitUnresolved.Where(item=>item.Visit<route.Count&&!Rebuilt(item.Visit))??[])
            .Concat(detector.VisitUnresolved).ToList();
        var ownershipIssue=ownership.IsValueCreated||hasDestination&&visitUnresolved.Count==0&&confirmedUntil>=starts[^1]-.0001
            ?ownership.Value:null;
        int destinationWaitVisit=detector.PlannedRoundabouts.Values.FirstOrDefault(range=>range.EndsInside&&range.AwaitingExit)?.StartVisitIndex
            ??route.Count-1;
        if(ownershipIssue is not null)
            visitUnresolved.Add((destinationWaitVisit,new(starts[^1],starts[^1]){NeedsMapObjects=true},false));
        var pendingAction=visitUnresolved.OrderBy(item=>item.Span.StartMeters).FirstOrDefault();
        double limit=pendingAction.Span?.StartMeters??double.PositiveInfinity;
        bool BeforeWait(NavigationManeuver action)=>action.DistanceMeters<limit
            &&(action.EndDistanceMeters??action.DistanceMeters)<=limit
            ||action.AnnouncementMode==NavigationAnnouncementMode.SilentPassage&&action.EndDistanceMeters<=limit;
        var nativeActions=earlier.Concat(detector.VisitActions).Where(item=>BeforeWait(item.Action)).ToArray();
        IReadOnlyList<NavigationManeuver> upcoming=nativeActions.Select(item=>item.Action).OrderBy(action=>action.DistanceMeters).ToArray();
        if(route is RouteComponent destinationRoute&&hasDestination&&starts[^1]<limit&&starts[^1]<=confirmedUntil+.0001
            &&NavigationDestination.Find(sdkRoute,destinationRoute,starts[^1],0) is {} destination)
        {
            if (nearby.Companies.AtTerminal(route[^1].EndNodeUid) is { DisplayName: { } name })
            {
                destination = PlaceNameSpeech.SelectDestination(destination with { DestinationCompanyCandidate = name }, canSpeakName);
                if (destination.DestinationCompanyName is not null)
                    log?.Invoke("Resolved the route endpoint's company yard name from prefab ownership: " + name);
            }
            upcoming=upcoming.Append(destination).OrderBy(m=>m.DistanceMeters).ToArray();
        }
        foreach(var leg in nearby.Ferries?.OnRoute(sdkRoute).Where(leg => !leg.Source.Train)??[])
        {
            if(route is not RouteComponent component)continue;
            int visit=Enumerable.Range(0,route.Count).FirstOrDefault(index=>
                component.SourceNodeRanges[index].End==leg.EntranceIndex&&route[index].EndNodeUid==leg.EntranceUid,-1);
            if(visit<0)continue;
            double at=Station(visit+1);
            if(at>=limit)continue;
            upcoming=upcoming.Append(new NavigationManeuver(leg.Id,ManeuverKind.BoardFerry,at,route[visit].Id,route[visit].Id)
            {
                EntryDistanceMeters=at,JunctionId=leg.Id,
                SdkPassageEnd=new(firstNodeOrdinal+leg.ExitIndex,leg.ExitUid)
            }).OrderBy(m=>m.DistanceMeters).ToArray();
        }
        var observedIssues=detector.VisitIssues.Concat(detector.Components.VisitIssues)
            .Concat(detector.PlannedStations.Where(item=>item.Value.Issue is not null).Select(item=>(Visit:item.Key,Issue:item.Value.Issue!)))
            .Concat(ownershipIssue is null?[]:new[]{(Visit:destinationWaitVisit,Issue:(MapQueryIssue)ownershipIssue)})
            .Concat(merges.Where(merge=>merge.Origin?.MapIssue is not null).Select(merge=>(Visit:merge.SourceVisitIndex,Issue:merge.Origin!.MapIssue!))).ToArray();
        var dependencies=(previous?.Dependencies.Where(item=>item.Visit<route.Count&&!Rebuilt(item.Visit))??[])
            .Concat(observedIssues.Where(item=>item.Issue is MissingMapObjects)
                .Select(item=>(item.Visit,(MissingMapObjects)item.Issue))).Distinct().ToArray();
        if(pendingAction.Span is not null)dependencies=dependencies.Where(item=>item.Visit<=pendingAction.Visit).ToArray();
        foreach(var (_,issue) in dependencies)paths.ReportMapIssue(issue);
        foreach(var (_,issue) in observedIssues.Where(item=>item.Issue is not MissingMapObjects))paths.ReportMapIssue(issue);
        upcoming=ActionPointConstraints.Apply(upcoming.Where(action=>!action.Id.StartsWith("merge:",StringComparison.Ordinal)).ToArray())
            .Where(BeforeWait).ToArray();
        var mergeFailures=merges.Where(merge=>merge.Kind==LaneMergeKind.Uncertain&&merge.Origin?.MapIssue is not MissingMapObjects)
            .Select(merge=>
            {
                int visit=merge.SourceVisitIndex;
                var edge=route[visit];
                var fork=new RoadForkDiagnostic($"prefab:{merge.PrefabUid:X16}",edge.StartNodeUid,edge.EndNodeUid,merge.Reason);
                return RoutePlanningDiagnostic.At(visit,edge,fork.Reason,fork);
            }).ToArray();
        var issues=detector.ForkDiagnostics.Concat(mergeFailures.Select(failure=>failure.Fork!)).Distinct().ToArray();
        var failures=(previous?.Failures.Where(failure=>failure.Visit<route.Count&&!Rebuilt(failure.Visit))??[])
            .Concat(detector.VisitFailures).Concat(mergeFailures)
            .Where(failure=>pendingAction.Span is null||failure.Visit<=pendingAction.Visit).Distinct().ToArray();
        if(pendingAction.Span is not null)
            visitUnresolved.RemoveAll(item=>item.Visit>pendingAction.Visit);
        var unresolved=visitUnresolved.Select(item=>item.Span).Distinct().OrderBy(span=>span.StartMeters).ToArray();
        var ordinary=visitUnresolved.Where(item=>item.Ordinary).Select(item=>item.Span).Distinct().ToArray();
        var retainedForks=previous?.Forks.Where(fork=>route.Select((edge,visit)=>(edge,visit)).Any(item=>!Rebuilt(item.visit)
            &&item.edge.StartNodeUid==fork.EntryNode&&item.edge.EndNodeUid==fork.ExitNode))??[];
        return new NavigationStructurePlan(route,upcoming,merges.Where(merge=>merge.DistanceMeters<limit).ToArray(),retainedForks.Concat(issues).Distinct().ToArray(),confirmedUntil,
            unresolvedJoin||unresolved.Length>0,Math.Min(firstUnresolvedJoinAlong,unresolved.FirstOrDefault()?.StartMeters??double.PositiveInfinity))
        {
            NativeActions=nativeActions,Dependencies=dependencies,
            RoundaboutRanges=ranges.Select(range=>detector.PlannedRoundabouts.GetValueOrDefault(range.StartVisitIndex)??range)
                .Where(range=>range.PlanPassage is null&&(range.StartMeters<limit||range.AwaitingExit&&range.StartMeters==limit)).ToArray(),
            SpecialRanges=(previous?.SpecialRanges.Where(special=>special.Range.StartVisitIndex<route.Count
                &&!Rebuilt(special.Range.StartVisitIndex))??[])
                .Concat(detector.PlannedStations.Values).OrderBy(special=>special.Range.StartVisitIndex).ToArray(),
            Auxiliaries=auxiliaries,
            RebuiltVisits=Enumerable.Range(0,pendingAction.Span is null?route.Count:pendingAction.Visit+1).Where(Rebuilt).ToArray(),
            FirstPendingVisit=pendingAction.Span is null?null:pendingAction.Visit,VisitUnresolved=visitUnresolved,
            Failures=failures,DestinationWait=ownershipIssue,
            SilentMerges=(previous?.SilentMerges.Where(item=>item.Key<route.Count&&!Rebuilt(item.Key))??[])
                .Concat(detector.Components.SilentMerges)
                .Where(item=>item.Value.Action.EndDistanceMeters<=limit).ToDictionary(),
            UnresolvedSpans=unresolved,OrdinaryUnresolvedSpans=ordinary
        };

        double Station(int visit)=>starts[visit];
    }
}
