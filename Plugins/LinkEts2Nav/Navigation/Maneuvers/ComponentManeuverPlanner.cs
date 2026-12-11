using LinkEts2Nav.Map;
namespace LinkEts2Nav.Core;

/// <summary>One component index per immutable graph. Lane selection only projects existing facts onto route visits.</summary>
public sealed class ComponentManeuverPlanner
{
    private IReadOnlyList<RouteEdge>? graph;
    private ComponentContinuityIndex? index;
    public void UseIndex(IReadOnlyList<RouteEdge> source,ComponentContinuityIndex prepared)
    {graph=source;index=prepared;}
    public IReadOnlyList<MapQueryIssue> Issues {get;private set;}=[];
    public IReadOnlyList<NavigationUnresolvedSpan> Unresolved {get;private set;}=[];
    internal IReadOnlyList<(int Visit,MapQueryIssue Issue)> VisitIssues { get; private set; }=[];
    internal IReadOnlyList<(int Visit,NavigationUnresolvedSpan Span)> VisitUnresolved { get; private set; }=[];
    internal IReadOnlyList<RoutePlanningDiagnostic> VisitFailures { get; private set; }=[];
    internal IReadOnlyDictionary<int,ConfirmedSilentMerge> SilentMerges { get; private set; }=new Dictionary<int,ConfirmedSilentMerge>();

    internal void ClearVisitResults()
    {
        Issues=[];
        Unresolved=[];
        VisitIssues=[];
        VisitUnresolved=[];
        VisitFailures=[];
        SilentMerges=new Dictionary<int,ConfirmedSilentMerge>();
    }
    public IReadOnlyDictionary<int,IReadOnlyList<NavigationManeuver>> Build(IReadOnlyList<RouteEdge> route,
        IReadOnlyList<RouteEdge> source,LaneNavigationPlan? selected=null,Func<ulong,MapQueryIssue>? missing=null,Func<int,bool>? excludeVisit=null,int startVisit=0)
        =>Build(route,source,selected,missing,excludeVisit,startVisit,null,RouteGeometry.Stations(route));

    internal IReadOnlyDictionary<int,IReadOnlyList<NavigationManeuver>> Build(IReadOnlyList<RouteEdge> route,
        IReadOnlyList<RouteEdge> source,LaneNavigationPlan? selected,Func<ulong,MapQueryIssue>? missing,
        Func<int,bool>? excludeVisit,int startVisit,IReadOnlyDictionary<int,ConfirmedSilentMerge>? previousMerges,IReadOnlyList<double> referenceStarts,bool stopAtMissing=false)
    {
        var result=new Dictionary<int,IReadOnlyList<NavigationManeuver>>();var issues=new List<MapQueryIssue>();var unresolved=new List<NavigationUnresolvedSpan>();
        var visitIssues=new List<(int,MapQueryIssue)>();
        var visitUnresolved=new List<(int,NavigationUnresolvedSpan)>();
        var failures=new List<RoutePlanningDiagnostic>();VisitFailures=failures;
        var silentMerges=new Dictionary<int,ConfirmedSilentMerge>();SilentMerges=silentMerges;
        var selections=(selected?.Sections??[]).ToDictionary(s=>s.SourceVisitIndex,s=>s.Path);
#if DEBUG
        foreach(var section in selected?.Sections??[])
            if(section.SourceVisitIndex<0||section.SourceVisitIndex>=route.Count||route[section.SourceVisitIndex].Id!=section.EdgeId)
                throw new NavigationContractException($"Selected lane {section.EdgeId} has no matching route visit {section.SourceVisitIndex}.");
#endif
        for(int i=startVisit;i<route.Count;i++)
        {
            if(excludeVisit?.Invoke(i)==true)continue;
            var edge=route[i];if(edge.Junction?.IsJunction==true||edge.ReturnsToEntry)continue;
            if(!ReferenceEquals(graph,source))
            {index=ComponentContinuityIndex.Build(new(source),missing);graph=source;}
            var entry=index!.ForEntry(edge.Id);var exit=index.ForExit(edge.Id);
            if(entry is null&&exit is null)
            {
                if((edge.LanePaths.Count==0||edge.LanePaths.Any(p=>p.NativeGeometry is null||LaneContinuity.Analyze(p.NativeGeometry).MapIssue is not null))
                    &&NativeLaneGraph.Prefab(edge) is {} prefab&&(source.Where(e=>NativeLaneGraph.Prefab(e)==prefab&&!e.ReturnsToEntry)
                    .Any(e=>e.StartNodeUid!=edge.StartNodeUid||e.EndNodeUid!=edge.EndNodeUid)
                    ||edge.LaneConnections?.Any(c=>c.EntryNode!=edge.StartNodeUid||c.ExitNode!=edge.EndNodeUid)==true))
                {
                    var issue=new MapQueryFailure(MapQueryFailureKind.DefinitionUnavailable,"Multi-port component lacks native lane geometry; lane continuity is unavailable.")
                        {QueryAnchor=edge.Points.FirstOrDefault()};
                    issues.Add(issue);visitIssues.Add((i,issue));
                    failures.Add(RoutePlanningDiagnostic.At(i,edge,issue.Reason));
                    var span=new NavigationUnresolvedSpan(referenceStarts[i],referenceStarts[i+1]);
                    unresolved.Add(span);visitUnresolved.Add((i,span));
                    if(stopAtMissing)break;
                }
                continue;
            }
            var exits=index.Exits.Where(p=>p.PrefabUid==(entry??exit)!.PrefabUid&&p.EntryNodeUid==edge.StartNodeUid).ToArray();
            var projected=ComponentManeuverProjection.Build(route,i,entry is null?[]:[entry],exits,
                edge.ReferenceLane??selections.GetValueOrDefault(i)??edge.LanePaths.OrderBy(p=>p.EntryOrder).FirstOrDefault(),
                previousMerges?.GetValueOrDefault(i),referenceStarts,stopAtMissing);
            if(projected.SilentMerge is {} silentMerge)silentMerges.Add(i,silentMerge);
            result[i]=projected.Actions;issues.AddRange(projected.Issues);unresolved.AddRange(projected.Unresolved);
            visitIssues.AddRange(projected.Issues.Select(issue=>(i,issue)));
            foreach(var issue in projected.Issues.Where(issue=>issue is not MissingMapObjects))
            {
                var fork=new RoadForkDiagnostic(NativeLaneGraph.Prefab(edge)??edge.Id,edge.StartNodeUid,edge.EndNodeUid,issue.Reason);
                failures.Add(RoutePlanningDiagnostic.At(i,edge,fork.Reason,fork));
            }
            visitUnresolved.AddRange(projected.Unresolved.Select(span=>(i,span)));
            if(stopAtMissing&&projected.Unresolved.Count>0)break;
        }
        // Only visited component issues become guidance barriers; distant graph
        // defects remain in the index instead of blocking unrelated navigation.
        Issues=issues.Distinct().ToArray();Unresolved=unresolved.Distinct().ToArray();VisitIssues=visitIssues;VisitUnresolved=visitUnresolved;return result;
    }
}
