using LinkEts2Nav.Map;
namespace LinkEts2Nav.Core;

public sealed record LaneMergeSourceStep(ulong PrefabUid,ulong EndingEntrance,int EndingLane,
    ulong MainEntrance,int MainLane,double BackwardMeters,IReadOnlyList<int> ApplicableEntryLanes);
public sealed record LaneMergeSourceBirth(ulong PrefabUid,int SharedCurve,int BranchCurve,int ExitOrder,double BackwardMeters);
public sealed record LaneMergeSourceBoundary(ulong PrefabUid,ulong NodeUid,int Slot,int SharedCurve,double BackwardMeters);
public sealed record LaneMergeOriginDecision(LaneMergeKind Kind,ulong? SourcePrefab,ulong? EndingEntrance,
    ulong? MainEntrance,double BackwardMeters,string Reason)
{
    public MapQueryIssue? MapIssue {get;init;}
    public ulong? ApplicableEntryNode {get;init;}
    public ulong? ApplicabilitySourcePrefab {get;init;}
    public ulong? SourceEntrance {get;init;}
    public IReadOnlyList<int> ApplicableEntryLanes {get;init;}=[];
    public IReadOnlyList<LaneMergeSourceStep> Steps {get;init;}=[];
    public IReadOnlyList<LaneMergeSourceBirth> Births {get;init;}=[];
    public LaneMergeSourceBoundary? NativeBoundary {get;init;}
}

/// <summary>Follows a native lane pair through same-input structures within one total 500 m source window.</summary>
public sealed class LaneMergeOriginClassifier
{
    private readonly NativeLaneGraph graph;
    private readonly Func<ulong,MapQueryIssue>? missingConnection;
    private readonly LaneTraceStructures traceStructures;
    private readonly NativeLaneTracePaths tracePaths;
    private readonly IReadOnlyDictionary<ulong,RouteEdge[]> roads;
    private readonly ILookup<ulong,RouteEdge> incomingPrefabs;
    private readonly ILookup<(ulong Prefab,ulong Entry),RouteEdge> entries;
    private readonly IReadOnlySet<(ulong Prefab,ulong Exit)> joins;
    public LaneMergeOriginClassifier(NativeLaneGraph graph,Func<ulong,MapQueryIssue>? missingConnection=null)
    {
        this.graph=graph;
        this.missingConnection=missingConnection;
        traceStructures=graph.TraceStructures;
        var native=graph.ThroughTraffic.Edges;
        tracePaths=graph.ThroughTraffic.TracePaths;
        roads=native.Where(e=>NativeLaneGraph.Prefab(e) is null).GroupBy(e=>e.EndNodeUid).ToDictionary(g=>g.Key,g=>g.ToArray());
        var prefabs=native.Where(e=>e.LanePaths.Count>0).ToArray();
        incomingPrefabs=prefabs.ToLookup(e=>e.EndNodeUid);
        entries=prefabs.ToLookup(e=>(e.LanePaths[0].PrefabUid,e.StartNodeUid));
        joins=prefabs.GroupBy(e=>(e.LanePaths[0].PrefabUid,e.EndNodeUid)).Where(g=>g.Select(e=>e.StartNodeUid).Distinct().Count()>1)
            .Select(g=>g.Key).ToHashSet();
    }

    private readonly Dictionary<NativeLaneGeometry,LaneContinuityResult> continuity=new(ReferenceEqualityComparer.Instance);
    private enum Identity { Continues, Dead, Unknown, Stops }
    private (Identity Kind,MapQueryIssue? Issue,IReadOnlyList<LaneMergeSourceBirth> Births,LaneMergeSourceBoundary? Boundary)
        IdentityOf(PrefabLanePath path,double usedMin,double usedMax)
    {
        (Identity,MapQueryIssue?,IReadOnlyList<LaneMergeSourceBirth>,LaneMergeSourceBoundary?) Unknown(string reason,
            MapQueryFailureKind kind=MapQueryFailureKind.DefinitionUnavailable)
            =>(Identity.Unknown,new MapQueryFailure(kind,reason),[],null);
        if(path.NativeGeometry is not {} geometry)return Unknown("Upstream lane lacks native continuity geometry.");
        if(!continuity.TryGetValue(geometry,out var result))continuity[geometry]=result=LaneContinuity.Analyze(geometry);
        if(geometry.Curves.Count==0||geometry.Curves.GroupBy(c=>c.Index).Any(g=>g.Count()!=1))
            return (Identity.Unknown,result.MapIssue??new MapQueryFailure(MapQueryFailureKind.InvalidData,"Native curve index is not usable."),[],null);
        if(path.CurveIndices.Count==0||path.CurveIndices.Any(i=>!geometry.Curves.Any(c=>c.Index==i)))
            return Unknown("Upstream lane references unavailable native curves.");
        var births=new List<LaneMergeSourceBirth>();bool dead=false;
        var line=new LanePolyline(path.Points, path.SegmentStarts);
        if((path.UpstreamSourceStop??path.TraceIdentity) is {End:NativeLaneTraceEnd.NoMainContinuation,Point:{} stop})
        {
            int index=path.CurveIndices.ToList().IndexOf(stop.SharedCurveIndex);
            if(index<0||path.CurveStartPointIndices.Count!=path.CurveIndices.Count)
                throw new NavigationContractException($"Prefab {path.PrefabUid:X16}, node {path.ExitNodeUid:X16}, slot {path.ExitLane}: "
                    +$"native source boundary {stop.SharedCurveIndex} is absent from the measured path.");
            double offset=line.Length-line.Along[path.CurveStartPointIndices[index]];
            if(usedMin+offset<=500&&usedMax+offset>500)
                return Unknown("The native source boundary spans the cumulative 500m search limit.",MapQueryFailureKind.Ambiguous);
            var boundary=new LaneMergeSourceBoundary(path.PrefabUid,path.ExitNodeUid,path.ExitLane,stop.SharedCurveIndex,usedMax+offset);
            return (Identity.Stops,null,[],boundary);
        }
        foreach(var curve in geometry.Curves.Where(c=>path.CurveIndices.Contains(c.Index)&&c.MapIssue is not null))
        {
            int slot=path.CurveIndices.ToList().IndexOf(curve.Index);
            if(path.CurveStartPointIndices.Count!=path.CurveIndices.Count)return (Identity.Unknown,curve.MapIssue,[],null);
            int end=slot+1<path.CurveIndices.Count?path.CurveStartPointIndices[slot+1]:path.Points.Count-1;
            if(end<0||end>=path.Points.Count)return (Identity.Unknown,curve.MapIssue,[],null);
            double suffix = line.Length - line.Along[end];
            if(usedMin+suffix<=500)return (Identity.Unknown,curve.MapIssue,[],null);
        }
        for(int i=0;i<path.CurveIndices.Count;i++)
        foreach(var point in result.Points.Where(p=>p.SharedCurveIndex==path.CurveIndices[i]))
        {
            int at=point.Kind==LaneContinuityPointKind.Merge?i:i+1;
            int branch=point.Kind==LaneContinuityPointKind.Merge?(i>0?path.CurveIndices[i-1]:-1)
                :(i+1<path.CurveIndices.Count?path.CurveIndices[i+1]:-1);
            if(branch<0)continue;
            if(path.CurveStartPointIndices.Count!=path.CurveIndices.Count||at>=path.CurveStartPointIndices.Count)
                return Unknown("Upstream native event lacks its measured path boundary.");
            int index=path.CurveStartPointIndices[at];
            if(index<0||index>=path.Points.Count)return Unknown("Upstream native event path boundary is invalid.",MapQueryFailureKind.InvalidData);
            double suffix = line.Length - line.Along[index];
            // Qualification outside this query's 500m window cannot change its source.
            if(usedMin+suffix>500)continue;
            if(usedMax+suffix>500)return Unknown("Native lane event spans the cumulative 500m source boundary.",MapQueryFailureKind.Ambiguous);
            var role=point.Branches.SingleOrDefault(b=>b.CurveIndex==branch)?.Role;
            if(point.MapIssue is not null||role is null or LaneContinuityRole.Unknown)
                return Unknown("Upstream native lane has no confirmed surviving source.",MapQueryFailureKind.Ambiguous);
            if(point.Kind==LaneContinuityPointKind.Merge)dead|=role==LaneContinuityRole.Dead;
            // A newborn loses main-lane qualification, not its known common input source.
            else if(role==LaneContinuityRole.Newborn)births.Add(new(path.PrefabUid,point.SharedCurveIndex,branch,path.ExitOrder,usedMax+suffix));
        }
        return (dead?Identity.Dead:Identity.Continues,null,births,null);
    }

    public LaneMergeOriginDecision Classify(PrefabLanePath ending,double endingPrefix,PrefabLanePath main,double mainPrefix)
    {
        double a=0,b=0,aMin=0,bMin=0,prefixA=endingPrefix,prefixB=mainPrefix,prefixMinA=endingPrefix,prefixMinB=mainPrefix;
        ulong? approach=ending.EntryNodeUid==main.EntryNodeUid?ending.EntryNodeUid:null,sourceEntrance=null,sourcePrefab=null;
        var orders=entries[(ending.PrefabUid,ending.EntryNodeUid)].SelectMany(edge=>tracePaths.For(edge))
            .GroupBy(p=>p.EntryLane).Where(g=>g.Select(p=>p.EntryOrder).Distinct().Count()==1)
            .ToDictionary(g=>g.Key,g=>g.First().EntryOrder);
        Dictionary<int,PrefabLanePath[]>? projection=null;
        IReadOnlyList<int>? applicable=null;
        var steps=new List<LaneMergeSourceStep>();var births=new List<LaneMergeSourceBirth>();
        var seedLine=ending.Points.Count>1?new LanePolyline(ending.Points, ending.SegmentStarts):null;
        System.Numerics.Vector3? queryAnchor=seedLine is not null&&double.IsFinite(endingPrefix)
            ?seedLine.At(Math.Clamp(endingPrefix,0,seedLine.Length)):null;
        MapQueryIssue? mapIssue=null;
        LaneMergeOriginDecision Decision(LaneMergeKind kind,string reason,ulong? source=null,ulong? fromA=null,ulong? fromB=null)
            =>new(kind,source,fromA,fromB,Math.Min(500,Math.Max(a,b)),reason)
            {ApplicableEntryNode=approach,ApplicabilitySourcePrefab=sourcePrefab,SourceEntrance=sourceEntrance??approach,
                ApplicableEntryLanes=applicable??Array.AsReadOnly(orders.Keys.Order().ToArray()),Steps=Array.AsReadOnly(steps.ToArray()),Births=Array.AsReadOnly(births.Distinct().ToArray()),MapIssue=mapIssue};
        LaneMergeOriginDecision Missing(string reason,MapQueryIssue? issue=null)
        {
            mapIssue=(issue??new MapQueryFailure(MapQueryFailureKind.Ambiguous,reason)) with{QueryAnchor=queryAnchor};
            return Decision(LaneMergeKind.Uncertain,reason);
        }
        LaneMergeOriginDecision Window()=>Decision(LaneMergeKind.LaneReduction,"The native origin search covered 500 m and found no distinct entrances for the two lanes");
        LaneMergeOriginDecision? Boundary(LaneTraceStructure kind,MissingMapObjects? issue)
            =>kind switch
            {
                LaneTraceStructure.Special=>Decision(LaneMergeKind.LaneReduction,"The origin search reached a special structure before finding distinct entrances."),
                LaneTraceStructure.PendingRoundabout=>Missing(issue!.Reason,issue),
                _=>null
            };
        LaneMergeOriginDecision? Budget()=>Math.Max(a,b)<=500?null:Math.Max(aMin,bMin)<=500
            ?Missing("Native curve candidates cross the 500 m search boundary, leaving the origin ambiguous"):Window();
        if(ending.EntryNodeUid==main.EntryNodeUid
            &&(!orders.Values.Contains(ending.EntryOrder)||!orders.Values.Contains(main.EntryOrder)))
            return Missing("Queried native lane mapping is unavailable; no earlier source is assumed.");
        // Only the initial query prefix may be zero. Every later native path
        // or road is positive, so repeats consume the same single distance budget.
        while(true)
        {
            a=LaneTraceDistance.Advance(a,prefixA);b=LaneTraceDistance.Advance(b,prefixB);
            aMin=LaneTraceDistance.Advance(aMin,prefixMinA);bMin=LaneTraceDistance.Advance(bMin,prefixMinB);
            if(Budget() is {} exhausted)return exhausted;
            if(ending.PrefabUid!=main.PrefabUid)return Missing("The two lanes do not share a native origin structure");
            if(ending.EntryNodeUid!=main.EntryNodeUid)
            {
                steps.Add(new(ending.PrefabUid,ending.EntryNodeUid,ending.EntryLane,main.EntryNodeUid,main.EntryLane,
                    Math.Max(a,b),applicable??Array.AsReadOnly(orders.Keys.Order().ToArray())));
                return Decision(LaneMergeKind.Ramp,$"Distinct lane entrances within 500 m: {ending.EntryNodeUid:X16}/{main.EntryNodeUid:X16}",
                    ending.PrefabUid,ending.EntryNodeUid,main.EntryNodeUid);
            }

            if(projection is not null)
                orders=projection.Where(p=>p.Value.Length>0&&p.Value.All(v=>v.EntryNodeUid==ending.EntryNodeUid)
                    &&p.Value.Select(v=>v.EntryOrder).Distinct().Count()==1)
                    .ToDictionary(p=>p.Key,p=>p.Value[0].EntryOrder);
            if(!orders.Values.Contains(ending.EntryOrder)||!orders.Values.Contains(main.EntryOrder))
                return Missing("Queried native lane mapping is unavailable; no earlier source is assumed.");
            // A identifies the nearest joining approach's original downstream lane group.
            // Older recursive sources affect classification, not this already established applicability.
            if(applicable is null&&joins.Contains((ending.PrefabUid,ending.ExitNodeUid)))
            {
                sourceEntrance=ending.EntryNodeUid;sourcePrefab=ending.PrefabUid;
                applicable=Array.AsReadOnly(orders.Keys.Order().ToArray());
            }
            steps.Add(new(ending.PrefabUid,ending.EntryNodeUid,ending.EntryLane,main.EntryNodeUid,main.EntryLane,
                Math.Max(a,b),applicable??Array.AsReadOnly(orders.Keys.Order().ToArray())));
            if(Math.Max(aMin,bMin)>=500)return Window();
            ulong boundary=ending.EntryNodeUid;
            string? lastRoad=null;
            var target=entries[(ending.PrefabUid,ending.EntryNodeUid)].SelectMany(edge=>tracePaths.For(edge)).ToArray();
            var positions=target.GroupBy(path=>path.EntryOrder)
                .ToDictionary(group=>group.Key,group=>RoadLaneTracePorts.AtPort(group.First(),entrance:true));
            var roadSlots=new Dictionary<int,int>();
            bool measuredRoadPorts=false;
            while(true)
            {
                var previous=(roads.GetValueOrDefault(boundary)??[]).Where(e=>e.Id!=lastRoad).ToArray();
                if(previous.Length==0)break;
                if(previous.Length!=1)return Missing("The upstream ordinary road is ambiguous");
                var road=previous[0];
                if(graph.RoadPorts(road) is {} ports)
                {
                    var attached=positions.Select(item=>(Order:item.Key,Lane:RoadLaneTracePorts.Find(road,ports,item.Value,upstream:true,
                            roadSlots.TryGetValue(item.Key,out int slot)?slot:null)))
                        .Where(item=>item.Lane.HasValue).ToArray();
                    if(!attached.Any(item=>item.Order==ending.EntryOrder)||!attached.Any(item=>item.Order==main.EntryOrder))
                        return Decision(LaneMergeKind.LaneReduction,"The upstream native road interface has no continuing lane pair.");
                    positions=attached.ToDictionary(item=>item.Order,item=>item.Lane!.Value.Entrance);
                    roadSlots=attached.ToDictionary(item=>item.Order,item=>item.Lane!.Value.Slot);
                    measuredRoadPorts=true;
                }
                else
                {
                    measuredRoadPorts=false;
                    roadSlots.Clear();
                }
                if(Boundary(traceStructures.At(road,out var roadIssue),roadIssue) is {} roadBoundary)return roadBoundary;
                double length=LaneTraceDistance.Positive(RouteGeometry.Length(road),$"Road {road.Id}");
                a=LaneTraceDistance.Advance(a,length);b=LaneTraceDistance.Advance(b,length);
                aMin=LaneTraceDistance.Advance(aMin,length);bMin=LaneTraceDistance.Advance(bMin,length);
                boundary=road.StartNodeUid;lastRoad=road.Id;
                if(Budget() is {} roadEnd)return roadEnd;
                if(Math.Max(aMin,bMin)>=500)return Window();
            }
            var attachment = lastRoad is null ? ending.LaneSeams?.Get(boundary) : null;
            if (attachment?.Issue is { } seamIssue) return Missing(seamIssue.Reason,seamIssue);
            var seam = attachment?.Value;
            var incoming=incomingPrefabs[boundary].Where(edge=>edge.LanePaths[0].PrefabUid!=ending.PrefabUid).ToArray();
            // Check a closed native seam before consulting structure membership.
            if(seam is not null)
                incoming=incoming.Where(edge=>seam.Pairs.Any(pair=>pair.From==edge.LanePaths[0].PrefabUid
                    &&pair.To==ending.PrefabUid&&target.Any(to=>to.EntryLane==pair.EntrySlot
                        &&(to.EntryOrder==ending.EntryOrder||to.EntryOrder==main.EntryOrder)))).ToArray();
            var owners=incoming.Select(edge=>edge.LanePaths[0].PrefabUid).Distinct().ToArray();
            if(owners.Length==1&&Boundary(traceStructures.At(owners[0],out var prefabIssue),prefabIssue) is {} prefabBoundary)
                return prefabBoundary;
            var source=incoming.SelectMany(edge=>tracePaths.For(edge,upstream:true))
                .DistinctBy(path=>(path.PrefabUid,path.EntryNodeUid,path.EntryLane,path.ExitNodeUid,path.ExitLane,
                    Curves:string.Join(',',path.CurveIndices),Length:path.Geometry?.Length
                        ??new LanePolyline(path.Points,path.SegmentStarts).Length)).ToArray();
            bool Matches(PrefabLanePath from, int order) => seam is not null
                ? target.Any(to=>to.EntryOrder==order&&LaneRouteConnections.Connects(seam,from,to))
                : measuredRoadPorts?positions.TryGetValue(order,out var position)
                    &&RoadLaneTracePorts.Matches(position,RoadLaneTracePorts.AtPort(from,entrance:false))
                : from.NativeGeometry?.Outputs.Count>0&&ending.NativeGeometry?.Inputs.Count>0
                    ? target.Any(to=>to.EntryOrder==order&&to.EntryLane==from.ExitLane)
                    : from.ExitOrder==order && from.ExitLaneCount==ending.EntryLaneCount;
            bool Side(PrefabLanePath from) => Matches(from,ending.EntryOrder);
            bool Main(PrefabLanePath from) => Matches(from,main.EntryOrder);
            if(!source.Any(Side) || !source.Any(Main))
            {
                if (seam is not null) return Decision(LaneMergeKind.Uncertain,$"Interface {boundary:X16} has no paired upstream lane");
                if(measuredRoadPorts&&incoming.Length>0)
                    return Decision(LaneMergeKind.LaneReduction,"The upstream prefab interface has no continuing lane pair.");
                string reason=$"Upstream map or native lane inheritance is unverified at interface {boundary:X16}";
                return Missing(reason,missingConnection?.Invoke(boundary)
                    ??new MapQueryFailure(MapQueryFailureKind.UnresolvedReference,reason));
            }
            var relevant=source.Where(p=>orders.Values.Any(order=>Matches(p,order)))
                .Select(p=>(Path:p,Evidence:IdentityOf(p,
                    Side(p)?aMin:Main(p)?bMin:Math.Min(aMin,bMin),
                    Side(p)?a:Main(p)?b:Math.Max(a,b)))).ToArray();
            if(relevant.FirstOrDefault(p=>p.Evidence.Kind==Identity.Unknown
                &&(Side(p.Path)||Main(p.Path))) is var incomplete&&incomplete.Path is not null)
                return Missing("Upstream lane identity cannot be established from native continuity.",incomplete.Evidence.Issue);
            births.AddRange(relevant.Where(p=>p.Evidence.Kind==Identity.Continues).SelectMany(p=>p.Evidence.Births));
            source=relevant.Where(p=>p.Evidence.Kind==Identity.Continues).Select(p=>p.Path).ToArray();
            var side=source.Where(Side).ToArray();
            var kept=source.Where(Main).ToArray();
            if(side.Length==0||kept.Length==0)
            {
                var stop=relevant.Where(item=>side.Length==0&&Side(item.Path)||kept.Length==0&&Main(item.Path))
                    .Select(item=>item.Evidence.Boundary).OfType<LaneMergeSourceBoundary>().MinBy(item=>item.BackwardMeters);
                if(stop is not null)
                {
                    a=Math.Max(a,stop.BackwardMeters);
                    if(stop.BackwardMeters>500)return Window();
                    return Decision(LaneMergeKind.LaneReduction,
                        $"The upstream lane has no native main continuation at prefab {stop.PrefabUid:X16}, "
                        +$"node {stop.NodeUid:X16}, slot {stop.Slot}, curve {stop.SharedCurve}.") with{NativeBoundary=stop};
                }
                return Missing("Upstream physical predecessors have no surviving native lane identity.");
            }
            var sideLengths=side.Select(p=>LaneTraceDistance.Positive(new LanePolyline(p.Points, p.SegmentStarts).Length,$"Native lane {p.PrefabUid:X16}:{p.EntryOrder}->{p.ExitOrder}")).ToArray();
            var keptLengths=kept.Select(p=>LaneTraceDistance.Positive(new LanePolyline(p.Points, p.SegmentStarts).Length,$"Native lane {p.PrefabUid:X16}:{p.EntryOrder}->{p.ExitOrder}")).ToArray();
            double nextMax=Math.Max(a+sideLengths.Max(),b+keptLengths.Max());
            double nextMin=Math.Max(aMin+sideLengths.Min(),bMin+keptLengths.Min());
            if(nextMax>500)
            {
                if(nextMin<=500)return Missing("Native path candidates span the cumulative 500m source boundary.");
                a=b=500;return Window();
            }
            if(side.Concat(kept).Select(p=>p.PrefabUid).Distinct().Count()!=1)return Missing("The upstream prefab for the two lanes is ambiguous");
            var fromA=side.Select(p=>p.EntryNodeUid).Distinct().ToArray();var fromB=kept.Select(p=>p.EntryNodeUid).Distinct().ToArray();
            if(fromA.Length!=1||fromB.Length!=1)return Missing("At least one lane has an ambiguous upstream entrance");
            // Different entrances are decisive after the known native prefixes fit the total budget.
            if(fromA[0]==fromB[0]&&(side.Select(p=>p.EntryLane).Distinct().Count()!=1||kept.Select(p=>p.EntryLane).Distinct().Count()!=1))
                return Missing("Upstream lane slots at the shared entrance are ambiguous");
            projection=orders.ToDictionary(p=>p.Key,p=>source.Where(v=>Matches(v,p.Value)).ToArray());
            ending=side[0];main=kept[0];
            prefixA=sideLengths.Max();prefixB=keptLengths.Max();
            prefixMinA=sideLengths.Min();prefixMinB=keptLengths.Min();
        }
    }
}
