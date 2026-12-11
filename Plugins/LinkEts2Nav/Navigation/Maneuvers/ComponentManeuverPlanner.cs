using LinkEts2Nav.Map;
namespace LinkEts2Nav.Core;

/// <summary>One component index per immutable graph. Lane selection only projects existing facts onto route visits.</summary>
public sealed class ComponentManeuverPlanner
{
    private IReadOnlyList<RouteEdge>? graph;
    private ComponentContinuityIndex? index;
    public void UseIndex(IReadOnlyList<RouteEdge> source,ComponentContinuityIndex prepared)
    {graph=source;index=prepared;}
    public IReadOnlyList<MapQueryIssue> Issues => VisitIssues.Select(item=>item.Issue).Distinct().ToArray();
    public IReadOnlyList<NavigationUnresolvedSpan> Unresolved => VisitUnresolved.Select(item=>item.Span).Distinct().ToArray();
    internal IReadOnlyList<(int Visit,MapQueryIssue Issue)> VisitIssues { get; private set; }=[];
    internal IReadOnlyList<(int Visit,NavigationUnresolvedSpan Span)> VisitUnresolved { get; private set; }=[];
    internal IReadOnlyList<RoutePlanningDiagnostic> VisitFailures { get; private set; }=[];
    internal IReadOnlyDictionary<int,ConfirmedSilentMerge> SilentMerges { get; private set; }=new Dictionary<int,ConfirmedSilentMerge>();

    internal void ClearVisitResults()
    {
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
        var planVisit=BeginRoute(route,source,selected,missing,previousMerges,referenceStarts,stopAtMissing);
        var result=new Dictionary<int,IReadOnlyList<NavigationManeuver>>();
        for(int visit=startVisit;visit<route.Count;visit++)
        {
            if(excludeVisit?.Invoke(visit)==true)continue;
            if(planVisit(visit) is {} actions)result.Add(visit,actions);
            if(stopAtMissing&&VisitUnresolved.Count>0)break;
        }
        return result;
    }

    internal Func<int,IReadOnlyList<NavigationManeuver>?> BeginRoute(IReadOnlyList<RouteEdge> route,
        IReadOnlyList<RouteEdge> source,LaneNavigationPlan? selected,Func<ulong,MapQueryIssue>? missing,
        IReadOnlyDictionary<int,ConfirmedSilentMerge>? previousMerges,IReadOnlyList<double> referenceStarts,bool stopAtMissing)
    {
        var visitIssues=new List<(int,MapQueryIssue)>();VisitIssues=visitIssues;
        var visitUnresolved=new List<(int,NavigationUnresolvedSpan)>();VisitUnresolved=visitUnresolved;
        var failures=new List<RoutePlanningDiagnostic>();VisitFailures=failures;
        var silentMerges=new Dictionary<int,ConfirmedSilentMerge>();SilentMerges=silentMerges;
        var selections=(selected?.Sections??[]).ToDictionary(s=>s.SourceVisitIndex,s=>s.Path);
#if DEBUG
        foreach(var section in selected?.Sections??[])
            if(section.SourceVisitIndex<0||section.SourceVisitIndex>=route.Count||route[section.SourceVisitIndex].Id!=section.EdgeId)
                throw new NavigationContractException($"Selected lane {section.EdgeId} has no matching route visit {section.SourceVisitIndex}.");
#endif
        return PlanVisit;

        IReadOnlyList<NavigationManeuver>? PlanVisit(int i)
        {
            var edge=route[i];if(edge.Junction?.IsJunction==true||edge.ReturnsToEntry)return null;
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
                    visitIssues.Add((i,issue));
                    failures.Add(RoutePlanningDiagnostic.At(i,edge,issue.Reason));
                    var span=new NavigationUnresolvedSpan(referenceStarts[i],referenceStarts[i+1]);
                    visitUnresolved.Add((i,span));
                }
                return null;
            }
            var exits=index.Exits.Where(p=>p.PrefabUid==(entry??exit)!.PrefabUid&&p.EntryNodeUid==edge.StartNodeUid).ToArray();
            var projected=ComponentManeuverProjection.Build(route,i,entry is null?[]:[entry],exits,
                edge.ReferenceLane??selections.GetValueOrDefault(i)??edge.LanePaths.OrderBy(p=>p.EntryOrder).FirstOrDefault(),
                previousMerges?.GetValueOrDefault(i),referenceStarts,stopAtMissing);
            if(projected.SilentMerge is {} silentMerge)silentMerges.Add(i,silentMerge);
            visitIssues.AddRange(projected.Issues.Select(issue=>(i,issue)));
            foreach(var issue in projected.Issues.Where(issue=>issue is not MissingMapObjects))
            {
                var fork=new RoadForkDiagnostic(NativeLaneGraph.Prefab(edge)??edge.Id,edge.StartNodeUid,edge.EndNodeUid,issue.Reason);
                failures.Add(RoutePlanningDiagnostic.At(i,edge,fork.Reason,fork));
            }
            visitUnresolved.AddRange(projected.Unresolved.Select(span=>(i,span)));
            return projected.Actions;
        }
    }
}
