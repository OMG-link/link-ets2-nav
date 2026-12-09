using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Core.Guidance;
using LinkEts2Nav.Map;
namespace LinkEts2Nav.Runtime;

/// <summary>Immutable route facts in one component-local coordinate system. No vehicle progress is stored here.</summary>
internal sealed record NavigationStructurePlan(IReadOnlyList<RouteEdge> Route,
    IReadOnlyList<NavigationManeuver> Actions,LaneNavigationPlan Lanes,IReadOnlyList<LaneMergeObservation> Merges,
    IReadOnlyList<RoadForkDiagnostic> Forks,double ConfirmedUntil,bool Unresolved,double UnresolvedAlong)
{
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

    public NavigationStructurePlan Build(IReadOnlyList<RouteEdge> route,RouteSnapshot sdkRoute,NearbyMapSnapshot nearby,RoadPathSource paths,LaneNavigationPlan lanes,IReadOnlyList<int> sourceNodeIndices,AuxiliaryLaneIndex? auxiliaries=null,long firstNodeOrdinal=0)
    {
        var ranges=RoundaboutRouteAdapter.Build(route,nearby.RoadStructures,sourceNodeIndices,firstNodeOrdinal,
            uid=>nearby.Map.Nodes.TryGetValue(uid,out var node)&&node is TruckLib.ScsMap.Node?node.Position:null);
        detector.MissingConnection=paths.DescribeMissingConnection;
        if(nearby.Components is {} components)detector.Components.UseIndex(paths.GetNavigationGraph(),components);
        IReadOnlyList<NavigationManeuver> upcoming=detector.FindSequence(route,0,paths.GetNavigationGraph(),out double confirmedUntil,out bool unresolvedJoin,out double firstUnresolvedJoinAlong,lanes,ranges);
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
            double offset=0;double? entry=null;
            foreach(var edge in route)
            {
                if(edge.StartNodeUid==leg.EntranceUid){entry=offset;break;}
                offset+=RouteGeometry.Length(edge);
                if(edge.EndNodeUid==leg.EntranceUid){entry=offset;break;}
            }
            if(entry is not {} at)continue;
            var names=FerryNavigationPrompts.Passage(leg.Source.Name,leg.Target.Name);
            upcoming=upcoming.Append(new NavigationManeuver(leg.Id,ManeuverKind.BoardFerry,at,route[^1].Id,route[^1].Id)
            {
                EntryDistanceMeters=at,EndDistanceMeters=at,JunctionId="prefab:"+leg.Source.PrefabUid.ToString("X16"),
                Instruction="进入码头",NearInstruction=string.Concat(names.Parts().Select(part=>part.Text)),PlaceSpeech=names
            }).OrderBy(m=>m.DistanceMeters).ToArray();
        }
        foreach(var edge in route)
        {
            if(edge.JunctionLaneDependency is MissingMapObjects laneDependency)paths.ReportMapIssue(laneDependency);
            if(edge.JoinPriorityDependency is MissingMapObjects joinDependency)paths.ReportMapIssue(joinDependency);
        }
        foreach(var issue in detector.Components.Issues)paths.ReportMapIssue(issue);
        var merges=mergeDetector.Find(route,paths.GetNavigationGraph(),lanes,paths.DescribeMissingConnection)
            .Where(m=>!ranges.Any(range=>range.ContainsVisit(m.SourceVisitIndex))).ToArray();
        foreach(var issue in merges.Select(m=>m.Origin?.MapIssue).OfType<MapQueryIssue>())paths.ReportMapIssue(issue);
        upcoming=ActionPointConstraints.Apply(LaneContractionGuidance.Apply(upcoming,merges));
        var issues=detector.ForkDiagnostics.Concat(merges.Where(m=>m.Kind==LaneMergeKind.Uncertain)
            .Select(m=>new RoadForkDiagnostic($"prefab:{m.PrefabUid:X16}",m.EndingEntryNode??0,0,m.Reason))).Distinct().ToArray();
        var unresolved=detector.UnresolvedSpans.OrderBy(s=>s.StartMeters).ToArray();
        return new NavigationStructurePlan(route,upcoming,lanes,merges,issues,confirmedUntil,
            unresolvedJoin,firstUnresolvedJoinAlong){RoundaboutRanges=ranges,Auxiliaries=auxiliaries,
                UnresolvedSpans=unresolved,OrdinaryUnresolvedSpans=detector.OrdinaryUnresolvedSpans};
    }
}
