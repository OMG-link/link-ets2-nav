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
    internal IReadOnlyList<int> RebuiltVisits { get; init; }=[];
    internal IReadOnlyDictionary<int,ConfirmedSilentMerge> SilentMerges { get; init; }=new Dictionary<int,ConfirmedSilentMerge>();
    internal IReadOnlyList<(int Visit,NavigationUnresolvedSpan Span,bool Ordinary)> VisitUnresolved { get; init; }=[];
    public IReadOnlyList<RoundaboutRouteRange> RoundaboutRanges {get;init;}=[];
    public AuxiliaryLaneIndex? Auxiliaries {get;init;}
    public LaneContractionView? Contractions {get;init;}
    public IReadOnlyList<NavigationUnresolvedSpan> UnresolvedSpans {get;init;}=[];
    public IReadOnlyList<NavigationUnresolvedSpan> OrdinaryUnresolvedSpans {get;init;}=[];
    /// <summary>Past ambiguity does not erase a later confirmed stretch. Active or future ambiguity remains a boundary.</summary>
    public double ConfirmationEndAfter(double boundary)
        =>Math.Min(ConfirmedUntil,UnresolvedSpans.FirstOrDefault(s=>s.EndMeters>boundary)?.StartMeters??double.PositiveInfinity);
}

/// <summary>Runs only when route topology or loaded map facts change.</summary>
internal sealed class NavigationStructurePlanner(Action<string>? log=null)
{
    private readonly NavigationManeuverDetector detector=new();
    private readonly LaneMergeDetector mergeDetector=new();

    public NavigationStructurePlan Build(IReadOnlyList<RouteEdge> route,RouteSnapshot sdkRoute,NearbyMapSnapshot nearby,RoadPathSource paths,LaneNavigationPlan? lanes,IReadOnlyList<int> sourceNodeIndices,AuxiliaryLaneIndex? auxiliaries=null,long firstNodeOrdinal=0,
        NavigationStructurePlan? previous=null,int firstChangedVisit=0,HashSet<int>? recheckVisits=null,IReadOnlyList<double>? referenceStarts=null)
    {
        if(previous is not null)
        {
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
        var ranges=RoundaboutRouteAdapter.Build(route,nearby.RoadStructures,sourceNodeIndices,firstNodeOrdinal,
            uid=>nearby.Map.Nodes.TryGetValue(uid,out var node)&&node is TruckLib.ScsMap.Node?node.Position:null,
            firstChangedVisit,previous?.RoundaboutRanges,referenceStarts,recheckVisits);
        double startAlong=Station(firstChangedVisit);
        bool Rebuilt(int visit)=>visit>=firstChangedVisit&&(recheckVisits is null||recheckVisits.Contains(visit));
        var earlier=previous?.NativeActions.Where(item=>!Rebuilt(item.Visit)&&item.Visit<route.Count).ToArray()??[];
        detector.MissingConnection=paths.DescribeMissingConnection;
        if(nearby.Components is {} components)detector.Components.UseIndex(paths.GetNavigationGraph(),components);
        detector.FindSequence(route,0,paths.GetNavigationGraph(),out double confirmedUntil,out bool unresolvedJoin,
            out double firstUnresolvedJoinAlong,lanes,ranges,firstChangedVisit,startAlong,recheckVisits,previous?.SilentMerges);
        var nativeActions=earlier.Concat(detector.VisitActions).ToArray();
        IReadOnlyList<NavigationManeuver> upcoming=nativeActions.Select(item=>item.Action).OrderBy(action=>action.DistanceMeters).ToArray();
        if(route is RouteComponent confirmed && NavigationDestination.Find(sdkRoute,confirmed,0) is {} destination)
        {
            if(nearby.Companies.AtTerminal(route[^1].EndNodeUid) is {DisplayName:{} name})
            {
                destination=destination with{DestinationCompanyName=name,ExecutionInstruction="到达"+name+"货场附近，本次导航结束"};
                log?.Invoke("Resolved the route endpoint's company yard name from prefab ownership: "+name);
            }
            upcoming=upcoming.Append(destination).OrderBy(m=>m.DistanceMeters).ToArray();
        }
        foreach(var leg in nearby.Ferries?.OnRoute(sdkRoute).Where(leg => !leg.Source.Train)??[])
        {
            double? entry=null;
            for(int visit=0;visit<route.Count;visit++)
            {
                if(route[visit].StartNodeUid==leg.EntranceUid){entry=Station(visit);break;}
                if(route[visit].EndNodeUid==leg.EntranceUid){entry=Station(visit+1);break;}
            }
            if(entry is not {} at)continue;
            var names=FerryNavigationPrompts.Passage(leg.Source.Name,leg.Target.Name);
            upcoming=upcoming.Append(new NavigationManeuver(leg.Id,ManeuverKind.BoardFerry,at,route[^1].Id,route[^1].Id)
            {
                EntryDistanceMeters=at,EndDistanceMeters=at,JunctionId="prefab:"+leg.Source.PrefabUid.ToString("X16"),
                Instruction="进入码头",NearInstruction=string.Concat(names.Parts().Select(part=>part.Text)),PlaceSpeech=names
            }).OrderBy(m=>m.DistanceMeters).ToArray();
        }
        var merges=(previous?.Merges.Where(merge=>merge.SourceVisitIndex<route.Count&&!Rebuilt(merge.SourceVisitIndex))??[])
            .Concat(mergeDetector.Find(route,paths.GetNavigationGraph(),lanes,paths.DescribeMissingConnection,firstChangedVisit,startAlong,recheckVisits)
                .Where(merge=>!ranges.Any(range=>range.ContainsVisit(merge.SourceVisitIndex)))).ToArray();
        var observedIssues=route.SelectMany((edge,visit)=>new[]{edge.JunctionLaneDependency,edge.JoinPriorityDependency}
                .OfType<MapQueryIssue>().Select(issue=>(Visit:visit,Issue:issue)))
            .Concat(detector.Components.VisitIssues)
            .Concat(merges.Where(merge=>merge.Origin?.MapIssue is not null).Select(merge=>(Visit:merge.SourceVisitIndex,Issue:merge.Origin!.MapIssue!))).ToArray();
        var dependencies=(previous?.Dependencies.Where(item=>item.Visit<route.Count&&!Rebuilt(item.Visit))??[])
            .Concat(observedIssues.Where(item=>item.Issue is MissingMapObjects)
                .Select(item=>(item.Visit,(MissingMapObjects)item.Issue))).Distinct().ToArray();
        foreach(var (_,issue) in dependencies)paths.ReportMapIssue(issue);
        foreach(var issue in detector.Components.Issues.Where(issue=>issue is not MissingMapObjects))paths.ReportMapIssue(issue);
        foreach(var (_,issue) in observedIssues.Where(item=>item.Issue is not MissingMapObjects))paths.ReportMapIssue(issue);
        upcoming=ActionPointConstraints.Apply(LaneContractionGuidance.Apply(upcoming,merges));
        var issues=detector.ForkDiagnostics.Concat(merges.Where(m=>m.Kind==LaneMergeKind.Uncertain)
            .Select(m=>new RoadForkDiagnostic($"prefab:{m.PrefabUid:X16}",m.EndingEntryNode??0,0,m.Reason))).Distinct().ToArray();
        var visitUnresolved=(previous?.VisitUnresolved.Where(item=>item.Visit<route.Count&&!Rebuilt(item.Visit))??[])
            .Concat(detector.VisitUnresolved).ToArray();
        var unresolved=visitUnresolved.Select(item=>item.Span).Distinct().OrderBy(span=>span.StartMeters).ToArray();
        var ordinary=visitUnresolved.Where(item=>item.Ordinary).Select(item=>item.Span).Distinct().ToArray();
        var retainedForks=previous?.Forks.Where(fork=>route.Select((edge,visit)=>(edge,visit)).Any(item=>!Rebuilt(item.visit)
            &&item.edge.StartNodeUid==fork.EntryNode&&item.edge.EndNodeUid==fork.ExitNode))??[];
        return new NavigationStructurePlan(route,upcoming,merges,retainedForks.Concat(issues).Distinct().ToArray(),confirmedUntil,
            unresolvedJoin||unresolved.Length>0,Math.Min(firstUnresolvedJoinAlong,unresolved.FirstOrDefault()?.StartMeters??double.PositiveInfinity))
        {
            NativeActions=nativeActions,Dependencies=dependencies,RoundaboutRanges=ranges,Auxiliaries=auxiliaries,
            RebuiltVisits=Enumerable.Range(0,route.Count).Where(Rebuilt).ToArray(),VisitUnresolved=visitUnresolved,
            SilentMerges=(previous?.SilentMerges.Where(item=>item.Key<route.Count&&!Rebuilt(item.Key))??[])
                .Concat(detector.Components.SilentMerges).ToDictionary(),
            UnresolvedSpans=unresolved,OrdinaryUnresolvedSpans=ordinary
        };

        double Station(int visit)=>referenceStarts?[visit]??route.Take(visit).Sum(RouteGeometry.Length);
    }
}
