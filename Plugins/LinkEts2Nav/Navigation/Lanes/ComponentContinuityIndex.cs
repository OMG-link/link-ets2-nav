using System.Numerics;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Core;

/// <summary>Snapshot-local component roles. Construction owns all traversal memo; queries do not inspect a player or route.</summary>
public sealed class ComponentContinuityIndex
{
    private readonly IReadOnlyDictionary<string,ComponentPassageContinuity> entries,exits;
    public IReadOnlyList<MapQueryIssue> Issues {get;}
    private ComponentContinuityIndex(Dictionary<string,ComponentPassageContinuity> entries,
        Dictionary<string,ComponentPassageContinuity> exits,IReadOnlyList<MapQueryIssue> issues)
    {this.entries=entries;this.exits=exits;Issues=issues;}
    public ComponentPassageContinuity? ForEntry(string edgeId)=>entries.GetValueOrDefault(edgeId);
    public ComponentPassageContinuity? ForExit(string edgeId)=>exits.GetValueOrDefault(edgeId);
    public IReadOnlyList<ComponentPassageContinuity> Entries=>entries.Values.ToArray();
    public IReadOnlyList<ComponentPassageContinuity> Exits=>exits.Values.ToArray();

    public static ComponentContinuityIndex Build(NativeLaneGraph graph,Func<ulong,MapQueryIssue>? missingConnection=null,
        Action<string>? log=null,CancellationToken cancellationToken=default)
    {
        var through=graph.ThroughTraffic;
        var forward=new Builder(through,missingConnection,false,cancellationToken,edge=>through.TracePaths.For(edge));
        var entries=forward.Build();
        var reverseGeometry=new Dictionary<NativeLaneGeometry,NativeLaneGeometry>(ReferenceEqualityComparer.Instance);
        var reverseEdges=through.Edges.Select(e=>Reverse(e,reverseGeometry)).ToArray();
        var originals=through.Edges.GroupBy(NativeRoadKey.Of).ToDictionary(group=>group.Key,group=>group.First());
        var reversePaths=new Dictionary<RouteEdge,IReadOnlyList<PrefabLanePath>>(ReferenceEqualityComparer.Instance);
        IReadOnlyList<PrefabLanePath> Upstream(RouteEdge edge)
        {
            if(reversePaths.TryGetValue(edge,out var paths))return paths;
            var source=originals[new(edge.Id,edge.EndNodeUid,edge.StartNodeUid)];
            return reversePaths[edge]=Reverse(source,reverseGeometry,through.TracePaths.For(source,upstream:true)).LanePaths;
        }
        IReadOnlyList<RoadLaneTracePort>? ReverseRoadPorts(RouteEdge edge)
            => originals.TryGetValue(new(edge.Id,edge.EndNodeUid,edge.StartNodeUid),out var source)
                ?through.RoadPorts(source)?.Select(port=>new RoadLaneTracePort(port.Slot,port.Outlet,port.Entrance)).ToArray():null;
        var backward=new Builder(new NativeLaneGraph(reverseEdges,[],graph.TraceStructures,ReverseRoadPorts),
            missingConnection,true,cancellationToken,Upstream);
        var exits=forward.BuildExits(backward);
        foreach(var fact in exits.Values.Where(f=>f.Kind==ComponentContinuityKind.Natural))
            foreach(var main in exits.Values.Where(f=>f.IsMain&&f.EntryNodeUid==fact.EntryNodeUid&&f.PrefabUid==fact.PrefabUid).ToArray())
                exits[main.EdgeId]=main with{HasNaturalAlternative=true};
        var issues=forward.Issues.Concat(backward.Issues).Distinct().ToArray();
        foreach(var issue in issues)log?.Invoke(issue.Reason);
        return new(entries,exits,issues);
    }

    private static RouteEdge Reverse(RouteEdge edge,Dictionary<NativeLaneGeometry,NativeLaneGeometry> geometry,
        IReadOnlyList<PrefabLanePath>? paths=null)
    {
        NativeLaneGeometry? Reversed(NativeLaneGeometry? original)
        {
            if(original is null)return null;
            if(!geometry.TryGetValue(original,out var value))geometry[original]=value=new(original.PrefabUid,
                // This reverse merge represents an actual split, which deliberately ignores lamps.
                original.Curves.Select(c=>new NativeLaneCurve(c.Index,c.End,c.Start,-c.EndTangent,-c.StartTangent,c.Previous,c.Next)
                    {MapIssue=c.MapIssue,Blinker=LaneBlinker.NoBlinker}).ToArray())
                {InputCurveIndices=original.OutputCurveIndices,OutputCurveIndices=original.InputCurveIndices,
                    Inputs=original.Outputs,Outputs=original.Inputs,
                    PortHeightOffsets=original.PortHeightOffsets,
                    ContinuationOverrides=original.ContinuationOverrides.Select(o=>o with
                    {Kind=o.Kind==LaneContinuityPointKind.Split?LaneContinuityPointKind.Merge:LaneContinuityPointKind.Split}).ToArray()};
            return value;
        }
        return edge with
        {
            StartNodeUid=edge.EndNodeUid,EndNodeUid=edge.StartNodeUid,Points=ReversePoints(edge.Points),
            SegmentStarts=ReverseBreaks(edge.SegmentStarts,edge.Points.Count),
            ControlPositions=edge.ControlPositions is {} ports?(ports.Exit,ports.Entry):null,ObservedLane=null,
            NativeEntryTangent=-edge.NativeExitTangent,NativeExitTangent=-edge.NativeEntryTangent,
            JoinPriority=edge.SplitPriority,SplitPriority=edge.JoinPriority,
            JoinPriorityDependency=edge.SplitPriorityDependency,SplitPriorityDependency=edge.JoinPriorityDependency,
            LanePaths=(paths??edge.LanePaths).Select(p=>
            {
                int n=p.Points.Count;var starts=p.CurveStartPointIndices;
                var reversedStarts=starts.Count==p.CurveIndices.Count
                    ?Enumerable.Range(0,starts.Count).Select(i=>i==0?0:n-(starts[starts.Count-i])).ToArray():[];
                return new PrefabLanePath(p.PrefabUid,p.ExitNodeUid,p.EntryNodeUid,p.ExitLane,p.EntryLane,p.ExitOrder,p.EntryOrder,
                    p.ExitLaneCount,p.EntryLaneCount,p.CurveIndices.Reverse().ToArray(),ReversePoints(p.Points),p.LengthMeters)
                    {NativeGeometry=Reversed(p.NativeGeometry),CurveStartPointIndices=reversedStarts,
                        LaneSeams=p.LaneSeams,ReverseSeams=!p.ReverseSeams,TraceIdentity=p.TraceIdentity,
                        RecordedSegmentStarts=ReverseBreaks(p.SegmentStarts,n)};
            }).ToArray()
        };
    }

    private static IReadOnlyList<Vector3> ReversePoints(IReadOnlyList<Vector3> points)
        => points is SampledGeometry native ? new ReversedGeometry(native) : new ReversePointView(points);

    private static IReadOnlyList<int> ReverseBreaks(IReadOnlyList<int> starts, int count)
        => starts.Reverse().Select(start => count - start).ToArray();

    private static ComponentBoundary? Restore(ComponentBoundary? point,
        IReadOnlyDictionary<NativeRoadKey,RouteEdge> originals)
    {
        if(point is null)return null;
        var edge=originals[new(point.EdgeId,point.EndNodeUid,point.StartNodeUid)];
        return point with{OffsetMeters=Math.Max(0,RouteGeometry.Length(edge)-point.OffsetMeters),
            Interface=point.Interface switch{ComponentBoundaryInterface.Start=>ComponentBoundaryInterface.End,
                ComponentBoundaryInterface.End=>ComponentBoundaryInterface.Start,_=>ComponentBoundaryInterface.None},
            StartNodeUid=edge.StartNodeUid,EndNodeUid=edge.EndNodeUid};
    }

    private static ComponentTurn ConvertTurn(LaneTurnKind turn, MapQueryIssue? directionIssue)=>turn switch
    {
        LaneTurnKind.ForwardLeft=>new(NavigationSide.Left,ComponentTurnKind.Forward),
        LaneTurnKind.ForwardRight=>new(NavigationSide.Right,ComponentTurnKind.Forward),
        LaneTurnKind.Left=>new(NavigationSide.Left,ComponentTurnKind.Turn),
        LaneTurnKind.Right=>new(NavigationSide.Right,ComponentTurnKind.Turn),
        LaneTurnKind.RearLeft=>new(NavigationSide.Left,ComponentTurnKind.Back),
        LaneTurnKind.RearRight=>new(NavigationSide.Right,ComponentTurnKind.Back),
        _=>new(NavigationSide.None,ComponentTurnKind.Unknown,directionIssue?.Reason??"Native tangents do not resolve the turn direction"){MapIssue=directionIssue}
    };

    private sealed class Builder
    {
        private readonly NativeLaneGraph graph;
        private readonly Func<ulong,MapQueryIssue>? missing;
        private readonly bool reverse;
        private readonly CancellationToken token;
        private readonly Dictionary<ulong,LaneContinuityResult> continuity=[];
        private readonly Dictionary<ulong,IReadOnlyList<RouteEdge>> prefabs;
        private readonly Dictionary<ulong,IReadOnlyList<RouteEdge>> starts;
        private readonly Func<RouteEdge,IReadOnlyList<PrefabLanePath>> lanes;
        public List<MapQueryIssue> Issues {get;}=[];
        private sealed record Segment(RouteEdge Edge,PrefabLanePath? Lane,double Start,double Length);
        private sealed record Local(RouteEdge Edge,PrefabLanePath Lane,LaneContinuityBranch? Death,
            LaneContinuityPoint? Merge,bool IdentityPreserved,MapQueryIssue? Issue)
        {
            public int? NoMainSplitIndex {get;init;}
        }
        // Each comparable lane keeps its own measured progress. Different lane
        // arcs need not have the side lane's length between common interfaces.
        private sealed record Reference(Local Local,double StartDistance);
        private sealed record ReferenceExit(PrefabLanePath Path,double Distance,Vector3 Position,int? RoadSlot=null);

        public Builder(NativeLaneGraph graph,Func<ulong,MapQueryIssue>? missing,bool reverse,CancellationToken token,
            Func<RouteEdge,IReadOnlyList<PrefabLanePath>> lanes)
        {
            this.graph=graph;this.missing=missing;this.reverse=reverse;this.token=token;this.lanes=lanes;
            prefabs=graph.Edges.SelectMany(e=>e.LanePaths.Select(p=>(p.PrefabUid,Edge:e))).GroupBy(p=>p.PrefabUid)
                .ToDictionary(g=>g.Key,g=>(IReadOnlyList<RouteEdge>)g.Select(p=>p.Edge).DistinctBy(e=>e.Id).ToArray());
            starts=graph.Edges.GroupBy(e=>e.StartNodeUid).ToDictionary(g=>g.Key,g=>(IReadOnlyList<RouteEdge>)g.ToArray());
            foreach(var family in graph.Edges.SelectMany(e=>e.LanePaths).Where(p=>p.NativeGeometry is not null).GroupBy(p=>p.PrefabUid))
                continuity[family.Key]=LaneContinuity.Analyze(family.First().NativeGeometry!);
        }

        public Dictionary<string,ComponentPassageContinuity> Build()
        {
            var result=new Dictionary<string,ComponentPassageContinuity>(StringComparer.Ordinal);
            foreach(var group in graph.Edges.Where(e=>e.LanePaths.Count>0&&e.Junction?.IsJunction!=true
                &&graph.TraceStructures.At(e,out _)!=LaneTraceStructure.Special)
                .GroupBy(e=>(e.LanePaths[0].PrefabUid,e.EndNodeUid)))
            {
                token.ThrowIfCancellationRequested();
                var inputs=group.Select(e=>e.StartNodeUid).Distinct().ToArray();
                if(inputs.Length<2)continue;
                if(group.Select(e=>e.JoinPriorityDependency).OfType<MissingMapObjects>().FirstOrDefault() is {} dependency)
                {
                    foreach(var edge in group)result[edge.Id]=IncompletePriority(edge,dependency);
                    continue;
                }
                var priority=group.Select(e=>e.JoinPriority).OfType<RoadJoinPriority>().FirstOrDefault();
                if(priority is { MainEntry:null, WinningMargin:>=0 and <RoadJoinPriorityScorer.RequiredMargin }
                    && priority.Scores.Count==inputs.Length
                    && priority.Scores.Select(score=>score.Measurement.Entry).ToHashSet().SetEquals(inputs))
                {
                    var curvesByEntrance=group.GroupBy(edge=>edge.StartNodeUid).ToDictionary(
                        arrival=>arrival.Key,arrival=>arrival.SelectMany(lanes)
                            .SelectMany(lane=>lane.CurveIndices).ToHashSet());
                    foreach(var edge in group)
                    {
                        var others=curvesByEntrance.Where(arrival=>arrival.Key!=edge.StartNodeUid).Select(arrival=>arrival.Value).ToArray();
                        var outcomes=lanes(edge).Select(lane=>
                        {
                            int shared=Enumerable.Range(0,lane.CurveIndices.Count)
                                .FirstOrDefault(index=>others.All(curves=>curves.Contains(lane.CurveIndices[index])),-1);
                            var entry=At(edge,lane,0);
                            var exit=At(edge,null,RouteGeometry.Length(edge));
                            var end=shared<0?exit:At(edge,lane,CurveOffset(lane,shared));
                            return new ComponentLaneOutcome(lane.EntryOrder,lane.ExitOrder,ComponentLaneFate.Continues,
                                true,0,entry,exit,null,end,null){CurveIndices=lane.CurveIndices};
                        }).ToArray();
                        var latest=outcomes.MaxBy(lane=>lane.LifecycleEnd!.OffsetMeters)!;
                        var representative=edge.LanePaths[0];
                        result[edge.Id]=new(edge.Id,representative.PrefabUid,edge.StartNodeUid,edge.EndNodeUid,false,
                            ComponentContinuityKind.UnprioritizedMerge,At(edge,null,0),latest.LifecycleEnd,null,null,
                            outcomes.Select(lane=>lane.EntryOrder).Distinct().Order().ToArray(),
                            outcomes.Select(lane=>lane.ExitOrder).Distinct().Order().ToArray(),
                            representative.EntryLaneCount,representative.ExitLaneCount,1,null,outcomes);
                    }
                    continue;
                }
                if(priority?.MainEntry is not {} main)
                {
                    var issue=new MapQueryFailure(MapQueryFailureKind.Ambiguous,
                        priority?.Reason??"The component lacks a complete set of main entrance scores");
                    foreach(var edge in group)result[edge.Id]=IncompletePriority(edge,issue);
                    continue;
                }
                var all=prefabs[group.Key.PrefabUid];
                var mainPaths=all.Where(e=>e.StartNodeUid==main).SelectMany(e=>lanes(e).Select(p=>Inspect(e,p)))
                    .Where(p=>p.IdentityPreserved&&p.Death is null&&p.Issue is null).ToArray();
                var completed=new List<ComponentPassageContinuity>();
                MissingMapObjects? waiting=null;
                foreach(var family in group.GroupBy(e=>e.StartNodeUid))
                {
                    var first=family.First();
                    int exits=all.Where(e=>e.StartNodeUid==family.Key).Select(e=>e.EndNodeUid).Distinct().Count();
                    var rootLanes=all.Where(e=>e.StartNodeUid==family.Key).SelectMany(lanes)
                        .Select(p=>p.EntryOrder).Distinct().Order().ToArray();
                    var outcomes=new List<ComponentLaneOutcome>();
                    foreach(var order in rootLanes)
                    {
                        var traced=Walk(first,order,mainPaths,family.Key==main);
                        if(traced.Issue is MissingMapObjects needed){waiting=needed;break;}
                        outcomes.Add(traced.Value!);
                    }
                    if(waiting is not null)break;
                    foreach(var edge in family)
                        completed.Add(ComponentContinuity.Aggregate(edge,family.Key==main,outcomes,exits));
                }
                if(waiting is not null)
                {
                    foreach(var edge in group)result[edge.Id]=IncompletePriority(edge,waiting);
                    continue;
                }
                foreach(var fact in completed)
                {
                    if(fact.Issue is {} issue)Issues.Add(issue);
                    result[fact.EdgeId]=fact;
                }
            }
            return result;
        }
        public Dictionary<string,ComponentPassageContinuity> BuildExits(Builder backward)
        {
            var result=new Dictionary<string,ComponentPassageContinuity>(StringComparer.Ordinal);
            var originals=graph.Edges.GroupBy(NativeRoadKey.Of).ToDictionary(g=>g.Key,g=>g.First());
            var reversed=backward.graph.Edges.GroupBy(NativeRoadKey.Of).ToDictionary(g=>g.Key,g=>g.First());
            foreach(var group in graph.Edges.Where(e=>e.LanePaths.Count>0&&e.Junction?.IsJunction!=true
                &&graph.TraceStructures.At(e,out _)!=LaneTraceStructure.Special)
                .GroupBy(e=>(e.LanePaths[0].PrefabUid,e.StartNodeUid)))
            {
                token.ThrowIfCancellationRequested();
                int exitCount=group.Select(e=>e.EndNodeUid).Distinct().Count();
                if(exitCount<2)continue;
                if(group.Select(e=>e.SplitPriorityDependency).OfType<MissingMapObjects>().FirstOrDefault() is {} dependency)
                {
                    foreach(var edge in group)result[edge.Id]=IncompletePriority(edge,dependency);
                    continue;
                }
                var priority=group.Select(e=>e.SplitPriority).OfType<RoadJoinPriority>().FirstOrDefault();
                var main=priority?.MainEntry;
                // Only complete scoring supplies a margin when there is no winner.
                if(main is null&&priority?.WinningMargin is null&&priority?.NoEligibleOutlet!=true)
                {
                    var issue=new MapQueryFailure(MapQueryFailureKind.Ambiguous,
                        priority?.Reason??"Missing outlet priority");
                    foreach(var edge in group)result[edge.Id]=IncompletePriority(edge,issue);
                    continue;
                }

                var localPaths=group.SelectMany(edge=>lanes(edge).Select(path=>(Edge:edge,Path:path,Split:continuity.GetValueOrDefault(path.PrefabUid)?.FirstSideSplit(path.CurveIndices)))).ToArray();
                var mainPassage=main is {} mainOutlet?group.Single(e=>e.EndNodeUid==mainOutlet):null;
                var origins=new Dictionary<int,ComponentLaneOutcome>();
                MissingMapObjects? waiting=null;
                if(mainPassage is not null)
                {
                    var referenceOrders=localPaths.Where(p=>p.Edge.EndNodeUid==mainPassage.EndNodeUid&&p.Split is null)
                        .Select(p=>p.Path.EntryOrder).Distinct().ToArray();
                    foreach(var family in localPaths.GroupBy(p=>p.Path.EntryOrder))
                    {
                        // The selected path only provides an anchor at the common approach port.
                        // Upstream tracing starts at that port and never traverses this passage.
                        if(referenceOrders.Contains(family.Key)||family.All(p=>p.Split is not null))continue;
                        var root=family.First();
                        var reverseEdge=reversed[new(root.Edge.Id,root.Edge.EndNodeUid,root.Edge.StartNodeUid)];
                        var reversePath=backward.lanes(reverseEdge).First(p=>p.ExitOrder==family.Key);
                        var traced=backward.Trace(reverseEdge,reversePath,null,[],false,referenceOrders);
                        if(traced.Issue is MissingMapObjects needed){waiting=needed;break;}
                        origins.Add(family.Key,traced.Value!);
                    }
                }
                if(waiting is not null)
                {
                    foreach(var edge in group)result[edge.Id]=IncompletePriority(edge,waiting);
                    continue;
                }
                foreach(var paths in localPaths.GroupBy(p=>p.Edge.Id))
                {
                    var edge=paths.First().Edge;
                    var lanes=paths.Select(p=>OutletLane(edge,p.Path,p.Split,origins.GetValueOrDefault(p.Path.EntryOrder),mainPassage,originals)).ToArray();
                    var fact=ComponentContinuity.AggregateOutlet(edge,edge.EndNodeUid==main,lanes,exitCount);
                    if(fact.Issue is {} issue)Issues.Add(issue);
                    result[edge.Id]=fact;
                }
            }
            return result;
        }

        private ComponentLaneOutcome OutletLane(RouteEdge edge,PrefabLanePath path,
            (int Index,LaneContinuityPoint Point,LaneContinuityBranch Branch)? split,ComponentLaneOutcome? origin,
            RouteEdge? mainPassage,IReadOnlyDictionary<NativeRoadKey,RouteEdge> originals)
        {
            double length=Length(path);
            var entry=At(edge,path,0);var midpoint=At(edge,path,length/2);var exit=At(edge,path,length);
            var lane=new ComponentLaneOutcome(path.EntryOrder,path.ExitOrder,ComponentLaneFate.Continues,false,0,
                midpoint,exit,null,exit,null){CurveIndices=path.CurveIndices,MidpointDistanceFromExitMeters=midpoint.OffsetMeters,
                    NativeEntrySlot=path.EntryLane,NativeExitSlot=path.ExitLane};
            if(!continuity.TryGetValue(path.PrefabUid,out var facts))
                return lane with{Fate=ComponentLaneFate.Unresolved,Issue=new MapQueryFailure(MapQueryFailureKind.DefinitionUnavailable,
                    "Native outlet lane geometry is unavailable."){QueryAnchor=entry.Position}};
            if(facts.MapIssue is MissingMapObjects missing)
                return lane with{Fate=ComponentLaneFate.Unresolved,Issue=missing};
            ValidateLaneAnalysis(edge,path,facts.MapIssue);
            if(split is {} change)
            {
                if((change.Branch.MapIssue??change.Point.MapIssue) is MissingMapObjects dependency)
                    return lane with{Fate=ComponentLaneFate.Unresolved,Issue=dependency};
                ValidateLaneAnalysis(edge,path,change.Point.MapIssue,change.Branch.CurveIndex,
                    change.Branch.Role==LaneContinuityRole.Newborn);
                int index=change.Index;
                var terminal=At(edge,path,CurveOffset(path,index));
                return lane with{Fate=ComponentLaneFate.Born,InComponent=true,Terminal=terminal,
                    Turn=ConvertTurn(change.Branch.Turn,change.Branch.MapIssue),TurnPrefabUid=path.PrefabUid,TurnSharedCurveIndex=change.Point.SharedCurveIndex,
                    TurnBranchCurveIndex=change.Branch.CurveIndex,StructuralConstraintId=$"lane-split:{path.PrefabUid:X16}:{change.Point.SharedCurveIndex}",
                    TerminalDistanceFromExitMeters=terminal.OffsetMeters};
            }
            if(origin is null)return lane;
            // The upstream trace still carries pending map data and other unresolved causes together.
            if(origin.Fate==ComponentLaneFate.Unresolved)
                return lane with{Fate=origin.Fate,Issue=origin.Issue};
            ValidateLaneAnalysis(edge,path,origin.Issue);
            if(origin.Fate==ComponentLaneFate.Continues&&origin.Terminal is not null)
                return lane with{Terminal=Restore(origin.Terminal,originals),TerminalDistanceFromExitMeters=-origin.TerminalDistanceFromExitMeters};
            if(origin.Fate is not (ComponentLaneFate.Dies or ComponentLaneFate.Separates))return lane;
            var (turn,issue)=SoftOutletTurn(mainPassage!,edge);
            return lane with{Fate=origin.Fate==ComponentLaneFate.Dies?ComponentLaneFate.Born:ComponentLaneFate.Joins,
                Terminal=Restore(origin.Terminal,originals),SoftAction=Restore(origin.SoftAction,originals),
                Turn=turn,Issue=issue,TerminalDistanceFromExitMeters=-origin.TerminalDistanceFromExitMeters,
                SoftActionDistanceFromExitMeters=-origin.SoftActionDistanceFromExitMeters,StructuralConstraintId=origin.StructuralConstraintId};
        }

        private static (ComponentTurn? Turn,MapQueryIssue? Issue) SoftOutletTurn(RouteEdge main,RouteEdge side)
        {
            var mainPort=main.ExitInterface;
            var sidePort=side.ExitInterface;
            bool HorizontalFinite(Vector3 point)=>float.IsFinite(point.X)&&float.IsFinite(point.Z);
            if(main.NativeExitTangent is not {} tangent||!HorizontalFinite(tangent)||(tangent.X==0&&tangent.Z==0)
                ||!HorizontalFinite(mainPort)||!HorizontalFinite(sidePort))
                return (null,new MapQueryFailure(MapQueryFailureKind.InvalidData,
                    $"Soft outlet {side.Id}: invalid downstream port coordinates or main outlet tangent."){QueryAnchor=side.Points[0]});
            // PPD path tangents point in the forward travel direction. With the
            // map's X/Z axes, a positive determinant is to the driver's right.
            double cross=tangent.X*((double)sidePort.Z-mainPort.Z)-tangent.Z*((double)sidePort.X-mainPort.X);
            if(cross==0)
                return (null,new MapQueryFailure(MapQueryFailureKind.Ambiguous,
                    $"Soft outlet {side.Id}: downstream outlet is collinear with the main outlet heading."){QueryAnchor=side.Points[0]});
            return (new(cross>0?NavigationSide.Right:NavigationSide.Left,ComponentTurnKind.Forward),null);
        }

        private ComponentPassageContinuity IncompletePriority(RouteEdge edge,MapQueryIssue issue)
        {
            issue=issue with{QueryAnchor=edge.Points.FirstOrDefault()};Issues.Add(issue);
            var kind=issue is MissingMapObjects?ComponentContinuityKind.NeedsMapObjects:ComponentContinuityKind.Unknown;
            return new(edge.Id,edge.LanePaths[0].PrefabUid,edge.StartNodeUid,edge.EndNodeUid,false,kind,
                null,null,null,null,edge.LanePaths.Select(p=>p.EntryOrder).Distinct().Order().ToArray(),
                edge.LanePaths.Select(p=>p.ExitOrder).Distinct().Order().ToArray(),edge.LanePaths.Max(p=>p.EntryLaneCount),
                edge.LanePaths.Max(p=>p.ExitLaneCount),0,null,[],issue);
        }

        private Local Inspect(RouteEdge edge,PrefabLanePath path)
        {
            if(path.TraceIdentity is {End:NativeLaneTraceEnd.Port})
                return new(edge,path,null,null,true,null);
            if(path.TraceIdentity is {End:NativeLaneTraceEnd.MergeDeath or NativeLaneTraceEnd.SplitBirth,
                Point:{} nativePoint,Branch:{} nativeBranch})
            {
                if(path.CurveIndices.Contains(nativePoint.SharedCurveIndex))return new(edge,path,nativeBranch,nativePoint,true,null);
            }
            if(path.TraceIdentity is {End:NativeLaneTraceEnd.NoMainContinuation} stop
                &&stop.CurveIndices.Count<path.CurveIndices.Count)
                return new(edge,path,null,null,false,null){NoMainSplitIndex=stop.CurveIndices.Count};
            if(path.NativeGeometry?.Inputs.Count>0&&path.NativeGeometry.Outputs.Count>0)
                return new(edge,path,null,null,false,null);
            if(!continuity.TryGetValue(path.PrefabUid,out var facts))
                return new(edge,path,null,null,false,new MapQueryFailure(MapQueryFailureKind.DefinitionUnavailable,"The component lacks valid native curve geometry"));
            ValidateLaneAnalysis(edge,path,facts.MapIssue);
            for(int i=0;i<path.CurveIndices.Count;i++)
            {
                int curve=path.CurveIndices[i];
                if(i>0)
                {
                    var merge=facts.Points.FirstOrDefault(p=>p.Kind==LaneContinuityPointKind.Merge&&p.SharedCurveIndex==curve);
                    var branch=merge?.Branches.FirstOrDefault(b=>b.CurveIndex==path.CurveIndices[i-1]);
                    ValidateLaneAnalysis(edge,path,merge?.MapIssue,curve,branch?.Role!=LaneContinuityRole.Unknown);
                    if(branch?.Role==LaneContinuityRole.Dead)return new(edge,path,branch,merge,true,null);
                }
                if(i+1<path.CurveIndices.Count)
                {
                    var split=facts.Points.FirstOrDefault(p=>p.Kind==LaneContinuityPointKind.Split&&p.SharedCurveIndex==curve);
                    var branch=split?.Branches.FirstOrDefault(b=>b.CurveIndex==path.CurveIndices[i+1]);
                    ValidateLaneAnalysis(edge,path,split?.MapIssue,curve,branch?.Role!=LaneContinuityRole.Unknown);
                    if(branch is {Role:LaneContinuityRole.Newborn})
                    {
                        // A split with every branch explicitly non-surviving proves
                        // where this lane's identity ends in the reverse graph.
                        bool noMain=reverse&&split!.Branches.All(b=>b.Role==LaneContinuityRole.Newborn);
                        return new(edge,path,null,null,false,null)
                            {NoMainSplitIndex=noMain?i+1:null};
                    }
                }
            }
            return new(edge,path,null,null,true,null);
        }

        private MapQueryResult<ComponentLaneOutcome> Walk(RouteEdge initial,int order,Local[] mains,bool mainEntrance)
        {
            var family=prefabs[initial.LanePaths[0].PrefabUid].Where(e=>e.StartNodeUid==initial.StartNodeUid)
                .SelectMany(e=>lanes(e).Where(p=>p.EntryOrder==order).Select(p=>Inspect(e,p))).ToArray();
            var chosen=Choose(family)??family.FirstOrDefault(candidate=>candidate.Lane.TraceIdentity is
                {End:NativeLaneTraceEnd.NoMainContinuation}&&candidate.NoMainSplitIndex is not null);
            return Trace(initial,chosen?.Lane??family.First().Lane,chosen,mains,mainEntrance,
                initialIssue:family.Select(p=>p.Issue).OfType<MapQueryIssue>().FirstOrDefault());
        }

        private MapQueryResult<ComponentLaneOutcome> Trace(RouteEdge initial,PrefabLanePath path,Local? chosen,Local[] mains,bool mainEntrance,
            IReadOnlyList<int>? upstreamReferenceOrders=null,MapQueryIssue? initialIssue=null)
        {
            double initialLength=Length(path);var originEdge=chosen?.Edge??initial;
            var midpoint=At(originEdge,path,initialLength/2);var exit=At(originEdge,path,initialLength);
            var trace=new List<Segment>();
            if(upstreamReferenceOrders is null)trace.Add(new(originEdge,path,-initialLength,initialLength));
            MapQueryResult<ComponentLaneOutcome> Result(ComponentLaneFate fate,bool current,double distance,ComponentBoundary? terminal=null,
                ComponentBoundary? lifecycle=null,ComponentTurn? turn=null,MapQueryIssue? issue=null)
            {
                double actionDistance=Math.Max(0,distance-ComponentContinuity.AdvanceMeters);
                if(reverse&&fate is ComponentLaneFate.Dies or ComponentLaneFate.Separates)
                    actionDistance=Math.Min(Math.Max(0,distance),ComponentContinuity.AdvanceMeters);
                return MapQueryResult<ComponentLaneOutcome>.Ready(new(path.EntryOrder,path.ExitOrder,fate,current,distance,midpoint,exit,terminal,lifecycle,
                    trace.Count==0?exit:At(trace,actionDistance),turn,issue)
                {
                    CurveIndices=path.CurveIndices,
                    NativeEntrySlot=path.EntryLane,NativeExitSlot=path.ExitLane,
                    MidpointDistanceFromExitMeters=-initialLength/2,
                    LifecycleDistanceFromExitMeters=current?0:distance+(lifecycle is not null&&terminal is not null&&lifecycle.EdgeId==terminal.EdgeId?lifecycle.OffsetMeters-terminal.OffsetMeters:0),
                    SoftActionDistanceFromExitMeters=actionDistance,
                    StructuralConstraintId=fate==ComponentLaneFate.Dies&&chosen?.Death is not null
                        ?Constraint(chosen):fate==ComponentLaneFate.Separates&&terminal is not null
                            ?$"{(reverse?"component-joining":"component-separation")}:{chosen!.Lane.PrefabUid:X16}:{chosen.Edge.StartNodeUid:X16}:{chosen.Edge.EndNodeUid:X16}":null,
                    TurnPrefabUid=fate==ComponentLaneFate.Dies?chosen!.Lane.PrefabUid:null,
                    TurnSharedCurveIndex=fate==ComponentLaneFate.Dies?chosen!.Merge!.SharedCurveIndex:null,
                    TurnBranchCurveIndex=fate==ComponentLaneFate.Dies?chosen!.Death!.CurveIndex:null
                });
            }
            MapQueryResult<ComponentLaneOutcome> Missing(string reason,ulong node,MapQueryIssue? issue=null)
            {
                var cause=(issue??missing?.Invoke(node)??new MapQueryFailure(MapQueryFailureKind.UnresolvedReference,reason))
                    with{QueryAnchor=upstreamReferenceOrders is null?initial.Points[0]:exit.Position};
                return cause is MissingMapObjects
                    ? MapQueryResult<ComponentLaneOutcome>.Unavailable(cause)
                    : Result(ComponentLaneFate.Unresolved,false,0,issue:cause);
            }
            double distance=-initialLength;bool current=true;
            var references=mains.Select(m=>new Reference(m,-Length(m.Lane))).ToArray();
            if(upstreamReferenceOrders is not null)
            {
                distance=0;current=false;
                var terminal=Advance(path,NativeLaneGraph.Prefab(initial)!,
                    prefabs[path.PrefabUid].Where(e=>e.EndNodeUid==path.ExitNodeUid).SelectMany(lanes)
                        .Where(p=>upstreamReferenceOrders.Contains(p.ExitOrder)).Select(p=>new ReferenceExit(p,0,RoadLaneTracePorts.AtPort(p,entrance:false))).ToArray());
                if(terminal is {} upstreamResult)return upstreamResult;
            }
            else
            {
                if(chosen is null)return Missing("The native lane has no unique continuation",initial.StartNodeUid,
                    initialIssue??new MapQueryFailure(MapQueryFailureKind.Ambiguous,"The native lane has no unique continuation"));
                // The scored main entrance needs only its local identity proof.
                // Its downstream graph is a dependency of side-lane classification,
                // not of the already confirmed main continuation in this component.
                if(mainEntrance&&chosen.Death is null&&chosen.NoMainSplitIndex is null)
                    return Result(ComponentLaneFate.Continues,true,0);
            }
            // A repeated edge is another measured occurrence. Positive lengths
            // make the finite-graph traversal advance to its distance budget.
            while(true)
            {
                token.ThrowIfCancellationRequested();
                var localLane=chosen!;
                if(localLane.NoMainSplitIndex is int stop)
                {
                    double offset=CurveOffset(localLane.Lane,stop);
                    var boundary=At(localLane.Edge,localLane.Lane,offset);
                    return Result(ComponentLaneFate.Continues,current,
                        Math.Min(ComponentContinuity.WindowMeters,distance+offset),boundary,boundary);
                }
                if(mains.Length==0&&localLane.Death is null)return Missing("Mainline eligibility was lost and the nearest mainline could not be confirmed",localLane.Edge.StartNodeUid,
                    new MapQueryFailure(MapQueryFailureKind.Ambiguous,"Mainline eligibility was lost and the nearest mainline could not be confirmed"));
                double referenceEnd=references.Length>0&&references.All(r=>r.Local.Death is not null)
                    ?references.Max(r=>LaneTraceDistance.Advance(r.StartDistance,DeathOffset(r.Local))):double.PositiveInfinity;
                double limit=Math.Min(ComponentContinuity.WindowMeters,referenceEnd);
                bool sameDeath=localLane.Death is not null&&references.Any(r=>r.Local.Death is not null
                    &&r.Local.Lane.PrefabUid==localLane.Lane.PrefabUid
                    &&r.Local.Merge!.SharedCurveIndex==localLane.Merge!.SharedCurveIndex);
                bool sameBoundary=references.Any(r=>r.Local.Death is not null&&r.Local.Lane.PrefabUid==localLane.Lane.PrefabUid
                    &&r.Local.Merge!.SharedCurveIndex==localLane.Lane.CurveIndices[0]);
                if(distance>limit&&!sameDeath&&!sameBoundary)
                    return Result(ComponentLaneFate.Continues,false,limit);
                var nearest=mains.Select(m=>(Main:m,Distance:Vector3.DistanceSquared(localLane.Lane.Points[0],m.Lane.Points[0])))
                    .OrderBy(p=>p.Distance).ToArray();
                if(nearest.Length>1&&Math.Abs(nearest[0].Distance-nearest[1].Distance)<1e-6
                    &&nearest[0].Main.Lane.ExitNodeUid!=nearest[1].Main.Lane.ExitNodeUid)
                    return Missing("The nearest mainline is ambiguous",localLane.Edge.StartNodeUid,new MapQueryFailure(MapQueryFailureKind.Ambiguous,"The nearest mainline is ambiguous"));
                if(nearest.Length>0&&localLane.Lane.ExitNodeUid!=nearest[0].Main.Lane.ExitNodeUid)
                {
                    var terminal=At(localLane.Edge,localLane.Lane,0);
                    // The upstream trace establishes a boundary. A soft outlet
                    // uses its own downstream ports to describe the direction.
                    if(reverse)return Result(ComponentLaneFate.Separates,current,distance,terminal,terminal);
                    var (direction,directionIssue)=Toward(localLane.Lane,nearest[0].Main.Lane);
                    return Result(ComponentLaneFate.Separates,current,distance,terminal,terminal,direction,
                        directionIssue);
                }
                if(localLane.Death is {} dead)
                {
                    double local=DeathOffset(localLane);
                    double at=distance+local;
                    // The side's real death at the same origin wins over the
                    // observation range ending there.
                    if(at<=ComponentContinuity.WindowMeters&&(at<=referenceEnd||sameDeath))
                    {
                        return Result(ComponentLaneFate.Dies,current,at,At(localLane.Edge,localLane.Lane,local),
                            At(localLane.Edge,localLane.Lane,Length(localLane.Lane)),reverse?null:ConvertTurn(dead.Turn,dead.MapIssue));
                    }
                    if(referenceEnd>ComponentContinuity.WindowMeters)return Result(ComponentLaneFate.Continues,false,at);
                }
                if(referenceEnd<=ComponentContinuity.WindowMeters)
                    return Result(ComponentLaneFate.Continues,false,referenceEnd);
                distance=LaneTraceDistance.Advance(distance,Length(localLane.Lane));
                if(distance>ComponentContinuity.WindowMeters)return Result(ComponentLaneFate.Continues,false,distance);
                ulong node=localLane.Edge.EndNodeUid;
                var mainEnds=references.Where(r=>r.Local.Death is null&&r.Local.Lane.ExitNodeUid==node)
                    .Select(r=>new ReferenceExit(r.Local.Lane,LaneTraceDistance.Advance(r.StartDistance,Length(r.Local.Lane)),
                        RoadLaneTracePorts.AtPort(r.Local.Lane,entrance:false))).ToArray();
                var advance=Advance(localLane.Lane,NativeLaneGraph.Prefab(localLane.Edge)!,mainEnds);
                if(advance is {} traced)return traced;
            }

            MapQueryResult<ComponentLaneOutcome>? Advance(PrefabLanePath source,string previousPrefab,ReferenceExit[] mainEnds)
            {
                ulong node = source.ExitNodeUid;
                Vector3 position=RoadLaneTracePorts.AtPort(source,entrance:false);
                bool measuredRoadPorts=false;
                int? roadSlot=null;
                var attachment = source.LaneSeams?.Get(node);
                if (attachment?.Issue is { } seamIssue) return Missing(seamIssue.Reason,node,seamIssue);
                var seam = attachment?.Value;
                string? previousRoad=null;
                while(true)
                {
                    var next=(starts.GetValueOrDefault(node)??[]).Where(e=>NativeLaneGraph.Prefab(e)!=previousPrefab&&e.Id!=previousRoad).ToArray();
                    var roads=next.Where(e=>NativeLaneGraph.Prefab(e) is null).ToArray();
                    if(roads.Length==0)break;
                    if(roads.Length!=1||next.Length!=1)return Missing("The adjoining ordinary road is ambiguous",node,new MapQueryFailure(MapQueryFailureKind.Ambiguous,"The adjoining ordinary road is ambiguous"));
                    var road=roads[0];
                    if(graph.RoadPorts(road) is {} ports)
                    {
                        var connected=RoadLaneTracePorts.Find(road,ports,position,upstream:false,roadSlot);
                        if(connected is null)return Result(ComponentLaneFate.Continues,false,distance,At(road,null,0));
                        var connectedReferences=mainEnds.Select(reference=>(Reference:reference,
                            Lane:RoadLaneTracePorts.Find(road,ports,reference.Position,upstream:false,reference.RoadSlot)))
                            .Where(pair=>pair.Lane.HasValue).Select(pair=>pair.Reference with
                                {Position=pair.Lane!.Value.Outlet,RoadSlot=pair.Lane.Value.Slot}).ToArray();
                        if(mainEnds.Length>0&&connectedReferences.Length==0)
                            return Result(ComponentLaneFate.Continues,false,distance,At(road,null,0));
                        mainEnds=connectedReferences;
                        position=connected.Value.Outlet;
                        roadSlot=connected.Value.Slot;
                        measuredRoadPorts=true;
                    }
                    else
                    {
                        measuredRoadPorts=false;
                        roadSlot=null;
                        mainEnds=mainEnds.Select(reference=>reference with{RoadSlot=null}).ToArray();
                    }
                    if(graph.TraceStructures.At(road,out var roadIssue)!=LaneTraceStructure.Ordinary)
                        return roadIssue is null?Result(ComponentLaneFate.Continues,false,distance,At(road,null,0)):Missing(roadIssue.Reason,node,roadIssue);
                    double length=LaneTraceDistance.Positive(RouteGeometry.Length(road),$"Road {road.Id}");
                    mainEnds=mainEnds.Select(r=>r with{Distance=LaneTraceDistance.Advance(r.Distance,length)}).ToArray();
                    trace.Add(new(road,null,distance,length));distance=LaneTraceDistance.Advance(distance,length);node=road.EndNodeUid;previousRoad=road.Id;
                    if(distance>ComponentContinuity.WindowMeters)return Result(ComponentLaneFate.Continues,false,distance);
                }
                bool Connects(PrefabLanePath from,Vector3 port,PrefabLanePath to) => seam is not null && previousRoad is null
                    ? LaneRouteConnections.Connects(seam,from,to) : measuredRoadPorts?RoadLaneTracePorts.Matches(port,RoadLaneTracePorts.AtPort(to,entrance:true))
                    : from.NativeGeometry?.Inputs.Count>0&&to.NativeGeometry?.Inputs.Count>0
                        ? from.ExitLane==to.EntryLane : from.ExitOrder==to.EntryOrder;
                var component=(starts.GetValueOrDefault(node)??[]).Where(e=>NativeLaneGraph.Prefab(e) is not null&&NativeLaneGraph.Prefab(e)!=previousPrefab).ToArray();
                if(seam is not null&&previousRoad is null)
                {
                    var approaches=component.SelectMany(edge=>edge.LanePaths).ToArray();
                    bool Paired(PrefabLanePath lane)=>approaches.Any(to=>LaneRouteConnections.Connects(seam,lane,to));
                    if(!Paired(source)||mainEnds.Length>0&&!mainEnds.Any(reference=>Paired(reference.Path)))
                        return Result(ComponentLaneFate.Continues,false,distance);
                }
                if(component.Length==0)return Missing("The adjoining component within the 500 m window has not loaded",node);
                if(component.Any(e=>e.Junction?.IsJunction==true))
                    return Result(ComponentLaneFate.Continues,false,distance);
                if(measuredRoadPorts)
                {
                    bool ReachesPrefab(Vector3 port)=>component.Any(edge=>RoadLaneTracePorts.HasPrefabEntrance(edge,port));
                    if(!ReachesPrefab(position)||mainEnds.Length>0&&!mainEnds.Any(reference=>ReachesPrefab(reference.Position)))
                        return Result(ComponentLaneFate.Continues,false,distance,At(component[0],null,0));
                }
                if(component.Select(e=>NativeLaneGraph.Prefab(e)).Distinct().Count()!=1)
                    return Missing("The adjoining prefab is ambiguous",node,new MapQueryFailure(MapQueryFailureKind.Ambiguous,"The adjoining prefab is ambiguous"));
                if(graph.TraceStructures.At(component[0],out var componentIssue)!=LaneTraceStructure.Ordinary)
                    return componentIssue is null?Result(ComponentLaneFate.Continues,false,distance,At(component[0],null,0))
                        :Missing(componentIssue.Reason,node,componentIssue);
                var options=component.SelectMany(e=>lanes(e).Where(p=>Connects(source,position,p)).Select(p=>Inspect(e,p))).ToArray();
                chosen=Choose(options);
                if(chosen is null
                    &&options.All(o=>!o.IdentityPreserved&&o.Issue is null))
                {
                    // Discarded side branches may have lost identity before the confirmed stop.
                    var stopped=options.Where(o=>o.NoMainSplitIndex.HasValue
                        &&(reverse||o.Lane.TraceIdentity?.End==NativeLaneTraceEnd.NoMainContinuation)).ToArray();
                    if(stopped.Length>0)
                    {
                        double boundary=stopped.Min(o=>CurveOffset(o.Lane,o.NoMainSplitIndex!.Value));
                        return Result(ComponentLaneFate.Continues,false,
                            Math.Min(ComponentContinuity.WindowMeters,LaneTraceDistance.Advance(distance,boundary)));
                    }
                }
                if(chosen is null)return Missing("The adjoining component lane has no unique native continuation",node,
                    options.Select(p=>p.Issue).OfType<MapQueryIssue>().FirstOrDefault()??new MapQueryFailure(MapQueryFailureKind.Ambiguous,"The adjoining component lane has no unique native continuation"));
                var mainCandidates=component.SelectMany(e=>lanes(e).Where(p=>mainEnds.Any(r=>Connects(r.Path,r.Position,p))).Select(p=>Inspect(e,p))).ToArray();
#if DEBUG
                // Remove this check once lane analysis stops returning issues on reference candidates.
                var invalidReference=mainCandidates.FirstOrDefault(candidate=>candidate.Issue is not null);
                if(invalidReference is not null)
                    throw new NavigationContractException($"Main lane reference {invalidReference.Edge.Id}, entry lane {invalidReference.Lane.EntryOrder}: {invalidReference.Issue!.Reason}");
#endif
                references=mainCandidates.Where(p=>p.IdentityPreserved)
                    .SelectMany(m=>mainEnds.Where(r=>Connects(r.Path,r.Position,m.Lane)).Select(r=>new Reference(m,r.Distance))).ToArray();
                mains=references.Select(r=>r.Local).ToArray();
                trace.Add(new(chosen.Edge,chosen.Lane,distance,Length(chosen.Lane)));current=false;
                return null;
            }
        }
        private static Local? Choose(IEnumerable<Local> paths)
        {
            var options=paths.Where(p=>p.IdentityPreserved&&p.Issue is null)
                .DistinctBy(p=>(p.Edge.Id,p.Lane.EntryOrder,p.Lane.ExitOrder,string.Join(',',p.Lane.CurveIndices))).ToArray();
            if(options.Length==0)return null;
            // A legal native lane has one identity-preserving successor at each
            // local split. Distinct surviving chains are conflicting evidence,
            // not permission to select whichever sampled path is shortest.
            return options.Length==1?options[0]:null;
        }
        private static double Length(PrefabLanePath path)=>LaneTraceDistance.Positive((path.Geometry?.Length ?? new LanePolyline(path.Points, path.SegmentStarts).Length),$"Native lane {path.PrefabUid:X16}:{path.EntryOrder}->{path.ExitOrder}");
        private static ComponentBoundary At(RouteEdge edge,PrefabLanePath? lane,double distance)
        {
            var line=new LanePolyline(lane?.Points ?? edge.Points, lane?.SegmentStarts ?? edge.SegmentStarts);var point=line.At(distance);
            var endpoint=distance==0?ComponentBoundaryInterface.Start:distance==line.Length?ComponentBoundaryInterface.End:ComponentBoundaryInterface.None;
            double offset=endpoint==ComponentBoundaryInterface.Start?0:endpoint==ComponentBoundaryInterface.End?RouteGeometry.Length(edge):new LanePolyline(edge.Points, edge.SegmentStarts).Project(point).Along;
            return new(edge.Id,offset,point){StartNodeUid=edge.StartNodeUid,EndNodeUid=edge.EndNodeUid,Interface=endpoint};
        }
        private static ComponentBoundary At(IReadOnlyList<Segment> segments,double distance)
        {
            var segment=segments.FirstOrDefault(s=>distance<=s.Start+s.Length+.0001)??segments[^1];
            return At(segment.Edge,segment.Lane,Math.Clamp(distance-segment.Start,0,segment.Length));
        }
        private static (ComponentTurn Turn,MapQueryIssue? Issue) Toward(PrefabLanePath side,PrefabLanePath main)
        {
            var curve=side.NativeGeometry?.Curves.FirstOrDefault(c=>c.Index==side.CurveIndices[0]);
            var standard=main.NativeGeometry?.Curves.FirstOrDefault(c=>c.Index==main.CurveIndices[0]);
            if(curve is null||standard is null)return (new(NavigationSide.None,ComponentTurnKind.Unknown,"Lateral merge lacks a native entrance curve"),
                new MapQueryFailure(MapQueryFailureKind.DefinitionUnavailable,"Lateral merge lacks a native entrance curve"));
            var description=LaneContinuity.DescribeTurn(side.NativeGeometry!,curve.Index,standard.StartTangent,standard.Start,true);
            var turn=ConvertTurn(description.Turn,description.MapIssue);
            return (turn.Kind==ComponentTurnKind.Unknown?turn:turn with{Kind=ComponentTurnKind.Forward},description.MapIssue);
        }
        private string Constraint(Local local)
        {
            var point=local.Merge!;
            return $"{(reverse?"lane-split":"lane-merge")}:{local.Lane.PrefabUid:X16}:{point.SharedCurveIndex}";
        }
        private double DeathOffset(Local local)
        {
            // A repeated physical position elsewhere on the polyline is not
            // this native merge visit. Use the shared curve's sampled boundary.
            int shared=local.Merge!.SharedCurveIndex;
            ValidateDeathVisit(local.Lane,shared);
            int index=local.Lane.CurveIndices.ToList().IndexOf(shared);
            return CurveOffset(local.Lane,index);
        }
        private static double CurveOffset(PrefabLanePath lane,int index)
            =>lane.Geometry is CurveChainGeometry chain ? chain.CurveStation(index)
                : new LanePolyline(lane.Points, lane.SegmentStarts).Along[lane.CurveStartPointIndices[index]];
        // Remove this check once map loading validates native lane analysis.
        [System.Diagnostics.Conditional("DEBUG")]
        private static void ValidateLaneAnalysis(RouteEdge edge,PrefabLanePath lane,MapQueryIssue? issue,
            int? curve=null,bool roleKnown=true)
        {
            if(issue is null&&roleKnown)return;
            var curves=curve?.ToString()??string.Join(',',lane.CurveIndices);
            throw new NavigationContractException($"Prefab {lane.PrefabUid:X16}, passage {edge.Id}, lane {lane.EntryOrder}->{lane.ExitOrder}, curve(s) {curves}: {issue?.Reason??"native lane role or upstream origin is unresolved"}");
        }
        [System.Diagnostics.Conditional("DEBUG")]
        private static void ValidateDeathVisit(PrefabLanePath lane,int shared)
        {
            if(lane.CurveStartPointIndices.Count!=lane.CurveIndices.Count||lane.CurveIndices.Count(i=>i==shared)!=1
                ||lane.CurveStartPointIndices.Any(i=>i<0||i>=lane.Points.Count))
                throw new NavigationContractException($"Native lane {lane.PrefabUid:X16}:{lane.EntryOrder}->{lane.ExitOrder} must identify one sampled visit of shared curve {shared}.");
        }
    }
}
