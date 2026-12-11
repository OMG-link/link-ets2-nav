using System.Collections.Frozen;
using System.Globalization;
using System.Numerics;
using LinkEts2Nav.Core;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;
using NativeMap = TruckLib.ScsMap.Map;

namespace LinkEts2Nav.Map;

internal sealed record BorderSource(ulong Uid,string Kind,string Hookup,Vector3 Position,ulong? Component);
internal sealed record BorderBoundary(ulong Component,ulong? From,ulong? Node,string Reason);
internal sealed record BorderArea(IReadOnlyDictionary<ulong,Vector3[][]> Geometry);
internal sealed record BorderStationInventory(IReadOnlySet<ulong> Inside,IReadOnlySet<ulong> ThroughTraffic,
    IReadOnlyList<BorderSource> Sources,IReadOnlyList<BorderBoundary> Boundaries,IReadOnlyList<BorderArea> Areas);

internal static class BorderStationIndex
{
    internal static readonly IReadOnlySet<ulong> Empty = Array.Empty<ulong>().ToFrozenSet();
    internal static readonly IReadOnlySet<ulong> ManualBoundaries=new ulong[]
    {
        0x43B4966431D30000,0x412CA2C4CE93002B,0x6674CBD9F1130000,0x446E232C8A930001,
        0x5537D403DCA70001,0x553DC75853270000,0x5537C114F5A70001,0x553DD58247A70001,
        0x4E411320E08F2CD2,0x4E4113208D4F2CEA,0x4E411320DC4F2CFC,0x4E4113201DCF2EB3,
        0x2BB1B964F04E0001,0x5F2A99502F930001,0x4A12BCD4DF06DFBD,
        0x52C03080B8060C5B,0x52C0308183060C38,0x52C03082D4060CC4,0x52C030823A060CAA,0x54CDD6ADF6B90000
    }.ToFrozenSet();

    private sealed record PrefabInput(Prefab Prefab,string Resource,PrefabDescriptor Descriptor);
    private sealed record Marker(ulong Uid,string Kind,string Hookup,Vector3 Position,ulong? Owner);
    private readonly record struct Port(ulong Owner,ulong From,ulong To,int Entry,int Exit);
    private const string BorderModel="/model/activation/border.pmd";

    internal static BorderStationInventory Build(GameDataManager data,NativeMap map,CancellationToken token,bool audit=false)
    {
        if(!data.DirectoryExists("/unit/hookup"))return new(Empty,Empty,[],[],[]);
        var prefabs=new Dictionary<ulong,PrefabInput>();
        var roads=new Dictionary<ulong,Road>();
        var markers=new List<Marker>();
        var prefabTriggers=new Dictionary<string,bool>(StringComparer.Ordinal);
        var gateTriggers=new Dictionary<string,bool>(StringComparer.Ordinal);
        foreach(string path in data.GetFiles("/unit/hookup").Where(path=>path.EndsWith(".sii",StringComparison.OrdinalIgnoreCase)))
        foreach(var unit in data.GetSii(path).Units)
        {
            if(unit.Class is not ("gate_trigger" or "gate_item_trigger"))continue;
            if(!WorldDefinitionIndex.Text(unit,"model").Equals(BorderModel,StringComparison.OrdinalIgnoreCase))continue;
            var allowed=WorldDefinitionIndex.Text(unit,"truck_allowed");
            bool trucks=allowed.Length==0||allowed.Equals("true",StringComparison.OrdinalIgnoreCase);
            (unit.Class=="gate_trigger"?prefabTriggers:gateTriggers)[unit.Name]=trucks;
        }
        if(prefabTriggers.Count==0&&gateTriggers.Count==0&&data.World.Prefabs.Count==0)return new(Empty,Empty,[],[],[]);

        var modelMarkers=new Dictionary<string,ModelLocator[]>(StringComparer.Ordinal);
        foreach(var item in LoadedMapItems.Enumerate(map.MapItems.Values))
        {
            token.ThrowIfCancellationRequested();
            if(item is Road {Node:Node,ForwardNode:Node} road)
                roads.Add(road.Uid,road);
            else if(item is Gate {Type:GateType.TriggerActivated} gate)
            {
                foreach(var point in gate.ActivationPoints)
                    if(gateTriggers.GetValueOrDefault(point.Trigger))
                    {
                        if(point.Node is not Node)throw Contract($"Gate {gate.Uid:X16} has a missing activation point node.");
                        markers.Add(new(gate.Uid,"gate",point.Trigger,point.Node.Position,null));
                    }
            }
            else if(item is Prefab prefab)
            {
                if(!data.World.Prefabs.TryGetValue(prefab.Model.ToString(),out var definition))
                    throw Contract($"Prefab {prefab.Uid:X16} ({prefab.Model}) has no definition.");
                if(data.GetPrefabNavigationDescription(prefab,definition.Descriptor) is not {} descriptor)
                    throw Contract($"Prefab {prefab.Uid:X16} has no descriptor at {definition.Descriptor}.");
                prefabs.Add(prefab.Uid,new(prefab,definition.Descriptor,descriptor));

                string model=WorldDefinitionIndex.Text(definition.Unit,"model_desc");
                if(model.Length==0)continue;
                if(!modelMarkers.TryGetValue(model,out var locators))
                    modelMarkers.Add(model,locators=data.GetNamedModelLocators(model).Where(locator=>locator.Hookup is {} hook
                        &&(prefabTriggers.GetValueOrDefault(hook)||IsBooth(hook))).ToArray());
                if(locators.Length==0)continue;
                if(!PrefabPlacement.TryCreate(prefab,descriptor,out var placement))
                    throw Contract($"Border facility {prefab.Uid:X16} cannot place its model locators.");
                string variant=prefab.Variant.ToString();
                var visible=data.GetModelVariant(model,variant.Length==0?"default":variant).Visible;
                var active=locators.Where(locator=>visible.Contains(locator.PartIndex)).ToArray();
                var green=active.Where(locator=>prefabTriggers.GetValueOrDefault(locator.Hookup!)).ToArray();
                foreach(var locator in prefab.Activation?green:[])
                    markers.Add(new(prefab.Uid,"prefab",locator.Hookup!,placement.ToWorld(locator.Position),prefab.Uid));
                foreach(var booth in active.Where(locator=>IsBooth(locator.Hookup!)))
                    markers.Add(new(prefab.Uid,"booth",booth.Hookup!,placement.ToWorld(booth.Position),prefab.Uid));
                if(!prefab.Activation||green.Length==0)
                {
                    var hidden=locators.FirstOrDefault(locator=>prefabTriggers.GetValueOrDefault(locator.Hookup!));
                    if(hidden is not null)
                        markers.Add(new(prefab.Uid,"retained",hidden.Hookup!,placement.ToWorld(hidden.Position),prefab.Uid));
                }
            }
        }
        if(markers.Count==0)return new(Empty,Empty,[],[],[]);

        var definitions=data.TrafficDefinitions;
        var native=new GameMapData(map);
        var seams=data.LaneSeams(map);
        var permissions=PrefabPlayerAccessWindow.Build(prefabs.Values.Select(p=>new PrefabPermissionSource(p.Prefab,p.Descriptor)),
            definitions.RoadLanePlayerAccess,definitions.RoadPlayerAccess,definitions.RulePlayerAccess,native.ConnectedItems,token:token,seams:seams);
        var invisible=ReadInvisibleRoads(data);
        var stops=ManualBoundaries.Where(uid=>roads.ContainsKey(uid)||prefabs.ContainsKey(uid)).ToDictionary(uid=>uid,_=>"manual");
        var publicRoads=new HashSet<ulong>();
        var routes=new Dictionary<Port,RouteEdge>();
        var ownersByRoute=new Dictionary<RouteEdge,Port>(ReferenceEqualityComparer.Instance);
        var nodesByOwner=new Dictionary<ulong,INode[]>();
        var rounds=new RoundaboutMapIndex();
        foreach(var road in roads.Values)
        {
            token.ThrowIfCancellationRequested();
            nodesByOwner.Add(road.Uid,[road.Node,road.ForwardNode]);
            // Roads over prefab surfaces can have collision disabled and still carry player lanes.
            if(data.GetRoadNavigation(road) is not {} navigation)continue;
            bool forward=navigation.ReferenceLaneSlot(true) is not null&&definitions.RoadPlayerAccess(road,true)!=false;
            bool backward=navigation.ReferenceLaneSlot(false) is not null&&definitions.RoadPlayerAccess(road,false)!=false;
            if(!invisible.Contains(road.RoadType.ToString()))
            {
                if(forward&&backward)stops.TryAdd(road.Uid,"two-way-road");
                else if(forward&&Fast(navigation.Forward.SpeedClass)||backward&&Fast(navigation.Backward.SpeedClass))
                    stops.TryAdd(road.Uid,"fast-road");
                if((forward||backward)&&road.ShowInUiMap&&!road.GpsAvoid)publicRoads.Add(road.Uid);
            }
            if(forward)Add(road.Uid,navigation.Edge(true),-1,-1);
            if(backward)Add(road.Uid,navigation.Edge(false),-1,-1);
            if(forward||backward)rounds.AddRoad(road,definitions);
        }
        foreach(var input in prefabs.Values)
        {
            token.ThrowIfCancellationRequested();
            var prefab=input.Prefab;
            nodesByOwner.Add(prefab.Uid,prefab.Nodes.ToArray());
            if(PrefabJunctionClassifier.Analyze(input.Descriptor).CrossingCount>0)
                stops.TryAdd(prefab.Uid,"junction");
            var projected=permissions[prefab.Uid];
            rounds.AddPrefab(prefab,projected,input.Resource);
            foreach(var edge in PrefabPathGeometry.Build(prefab,projected.Descriptor))
            {
                if(edge.ReturnsToEntry)continue;
                foreach(var lane in edge.LanePaths)Add(prefab.Uid,edge,lane.EntryLane,lane.ExitLane);
            }
        }
        rounds.BuildNewSectors(map.Sectors.Keys,token,seams:seams,missingConnection:null);
        foreach(var uid in rounds.RoadAnnotations.Keys)stops.TryAdd(uid,"roundabout");

        var graph=new NativeLaneGraph(routes.Values.ToArray());
        var incoming=graph.Edges.ToLookup(edge=>edge.EndNodeUid);
        var seeds=graph.Edges.Where(edge=>publicRoads.Contains(ownersByRoute[edge].Owner)).ToArray();
        var fromPublic=Reach(seeds,false);
        var toPublic=Reach(seeds,true);
        var eligible=fromPublic.Concat(toPublic).Select(edge=>ownersByRoute[edge]).ToHashSet();
        var eligibleOwners=eligible.Select(port=>port.Owner).ToHashSet();
        var through=fromPublic.Where(toPublic.Contains).Select(edge=>ownersByRoute[edge].Owner).ToFrozenSet();

        var geometry=new Dictionary<ulong,LaneGeometrySample[]>();
        // Use component bounds to stop once no remaining lane can be nearer.
        var bounds=eligibleOwners.ToDictionary(uid=>uid,uid=>ComponentBounds(nodesByOwner[uid],
            roads.GetValueOrDefault(uid),prefabs.GetValueOrDefault(uid)));
        var sources=new List<BorderSource>();
        foreach(var marker in markers.OrderBy(marker=>marker.Uid))
        {
            token.ThrowIfCancellationRequested();
            ulong? component=marker.Owner is {} owner
                ? eligibleOwners.Contains(owner)?owner:null
                : Nearest(marker.Position);
            sources.Add(new(marker.Uid,marker.Kind,marker.Hookup,marker.Position,component));
        }

        var frontier=new List<BorderBoundary>();
        var inside=new HashSet<ulong>();
        foreach(ulong seed in sources.Select(source=>source.Component).OfType<ulong>().Distinct().Order())
        {
            if(stops.TryGetValue(seed,out var reason))frontier.Add(new(seed,null,null,reason));
            else inside.Add(seed);
        }
        var queue=new Queue<ulong>(inside);
        while(queue.TryDequeue(out ulong uid))
        {
            token.ThrowIfCancellationRequested();
            foreach(var (next,node) in Contacts(uid))
                if(stops.TryGetValue(next,out var reason))frontier.Add(new(next,uid,node,reason));
                else if(inside.Add(next))queue.Enqueue(next);
        }

        var areas=new List<BorderArea>();
        if(audit)
        {
            var visited=new HashSet<ulong>();
            foreach(ulong first in inside.Order())
            {
                if(!visited.Add(first))continue;
                var members=new List<ulong>{first};
                for(int index=0;index<members.Count;index++)
                    foreach(var (next,_) in Contacts(members[index]))
                        if(inside.Contains(next)&&visited.Add(next))members.Add(next);
                areas.Add(new(members.Order().ToDictionary(uid=>uid,uid=>DrawLines(uid).ToArray())));
            }
        }
        return new(inside.ToFrozenSet(),through,sources,frontier,areas);

        void Add(ulong uid,RouteEdge edge,int entry,int exit)
        {
            var port=new Port(uid,edge.StartNodeUid,edge.EndNodeUid,entry,exit);
            if(routes.ContainsKey(port))return;
            var reference=new RouteEdge(edge.Id,edge.StartNodeUid,edge.EndNodeUid,[]);
            routes.Add(port,reference);
            ownersByRoute.Add(reference,port);
        }

        HashSet<RouteEdge> Reach(IEnumerable<RouteEdge> start,bool reverse)
        {
            var found=new HashSet<RouteEdge>(start,ReferenceEqualityComparer.Instance);
            var pending=new Queue<RouteEdge>(found);
            while(pending.TryDequeue(out var current))
            {
                token.ThrowIfCancellationRequested();
                var port=ownersByRoute[current];
                var uid=reverse?port.From:port.To;
                if(!map.Nodes.TryGetValue(uid,out var raw)||raw is not Node node)continue;
                ulong? other=OtherOwner(node,port.Owner);
                if(other is null)continue;
                foreach(var adjacent in reverse?incoming[uid]:graph.From(uid))
                {
                    var next=ownersByRoute[adjacent];
                    if(next.Owner!=other||found.Contains(adjacent))continue;
                    int from=reverse?next.Exit:port.Exit, to=reverse?port.Entry:next.Entry;
                    if(from>=0&&to>=0&&(seams.Get(uid).Value is not {} seam
                        ||!seam.Connects(reverse?next.Owner:port.Owner,from,reverse?port.Owner:next.Owner,to)))continue;
                    found.Add(adjacent);
                    pending.Enqueue(adjacent);
                }
            }
            return found;
        }

        ulong? Nearest(Vector3 point)
        {
            (double Distance,ulong Owner,ulong From,ulong To,int Entry,int Exit) best=(double.PositiveInfinity,0,0,0,0,0);
            foreach(var candidate in bounds.Select(pair=>(Uid:pair.Key,Lower:pair.Value.Distance(point))).OrderBy(item=>item.Lower))
            {
                if(candidate.Lower>best.Distance)break;
                foreach(var lane in Geometry(candidate.Uid))
                {
                    var edge=lane.Passage;
                    int entry=prefabs.ContainsKey(candidate.Uid)?lane.EntrySlot:-1;
                    int exit=prefabs.ContainsKey(candidate.Uid)?lane.ExitSlot:-1;
                    if(!eligible.Contains(new(candidate.Uid,edge.StartNodeUid,edge.EndNodeUid,entry,exit)))continue;
                    var hit=(Distance(point,lane.Points,lane.Breaks),candidate.Uid,edge.StartNodeUid,edge.EndNodeUid,lane.EntrySlot,lane.ExitSlot);
                    if(hit.CompareTo(best)<0)best=hit;
                }
            }
            return best.Owner==0?null:best.Owner;
        }

        LaneGeometrySample[] Geometry(ulong uid)
        {
            if(!geometry.TryGetValue(uid,out var lanes))
                geometry.Add(uid,lanes=roads.TryGetValue(uid,out var road)
                    ?LaneGeometry.RoadLanes(data,road).Where(lane=>lane.PlayerAllowed).ToArray()
                    :LaneGeometry.PrefabLanes(PrefabPathGeometry.Build(prefabs[uid].Prefab,permissions[uid].Descriptor)).ToArray());
            return lanes;
        }

        IEnumerable<Vector3[]> DrawLines(ulong uid)
        {
            if(roads.TryGetValue(uid,out var road))
            {
                yield return Enumerable.Range(0,17).Select(i=>road.InterpolateCurve(i/16f).Position).ToArray();
                yield break;
            }
            var prefab=prefabs[uid];
            if(PrefabPlacement.TryCreate(prefab.Prefab,prefab.Descriptor,out var placement))
                foreach(var curve in prefab.Descriptor.NavCurves)yield return PrefabPathGeometry.SampleCurve(curve,placement).ToArray();
        }

        IEnumerable<(ulong Owner,ulong Node)> Contacts(ulong owner)
        {
            foreach(var raw in nodesByOwner[owner])
                if(raw is Node node&&OtherOwner(node,owner) is {} other&&nodesByOwner.TryGetValue(other,out var endpoints)
                    &&endpoints.Any(endpoint=>endpoint.Uid==node.Uid))
                    yield return (other,node.Uid);
        }
    }

    private static ulong? OtherOwner(Node node,ulong uid)
    {
        var (backward,forward)=NativeNodeConnections.DistinctReferences(node);
        return backward==uid?forward:forward==uid?backward:null;
    }

    private static HashSet<string> ReadInvisibleRoads(GameDataManager data)
        =>data.GetFiles("/def/world").Where(path=>Path.GetFileName(path).StartsWith("road_look",StringComparison.Ordinal)&&path.EndsWith(".sii",StringComparison.Ordinal))
            .SelectMany(path=>data.GetSii(path).OfClass("road_look"))
            .Where(unit=>WorldDefinitionIndex.Text(unit,"invisible").Equals("true",StringComparison.OrdinalIgnoreCase))
            .Select(unit=>unit.Name.Split('.').Last()).ToHashSet(StringComparer.Ordinal);

    private static bool IsBooth(string hook)=>hook.StartsWith("border.booth.",StringComparison.Ordinal);
    private static bool Fast(string? type)=>type is "motorway" or "expressway";
    private static NavigationContractException Contract(string evidence)
        =>new($"Border station offline contract violated. {evidence} Reproduce with scripts/audit-border-stations.ps1.");

    private readonly record struct Bounds(Vector3 Min,Vector3 Max)
    {
        internal double Distance(Vector3 p)=>Vector3.Distance(p,Vector3.Clamp(p,Min,Max));
    }

    private static Bounds ComponentBounds(INode[] nodes,Road? road,PrefabInput? input)
    {
        // Native Hermite curves lie inside the hull of their Bezier control points.
        if(road is not null)
        {
            var a=road.Node.Position;
            var b=road.ForwardNode.Position;
            var u=Vector3.Transform(-Vector3.UnitZ,road.Node.Rotation)*(road.Length/3);
            var v=Vector3.Transform(-Vector3.UnitZ,road.ForwardNode.Rotation)*(road.Length/3);
            var padding=new Vector3(road.Length+Vector3.Distance(a,b)+32);
            return new(Vector3.Min(Vector3.Min(a,b),Vector3.Min(a+u,b-v))-padding,
                Vector3.Max(Vector3.Max(a,b),Vector3.Max(a+u,b-v))+padding);
        }
        var min=nodes[0].Position;
        var max=min;
        if(input is not null&&PrefabPlacement.TryCreate(input.Prefab,input.Descriptor,out var placement))
            foreach(var curve in input.Descriptor.NavCurves)
            {
                var a=placement.ToWorld(curve.StartPosition);
                var b=placement.ToWorld(curve.EndPosition);
                var pad=new Vector3(curve.Length+1);
                min=Vector3.Min(min,Vector3.Min(a,b)-pad);
                max=Vector3.Max(max,Vector3.Max(a,b)+pad);
            }
        return new(min,max);
    }

    private static double Distance(Vector3 point,IReadOnlyList<Vector3> line,IReadOnlyList<int> breaks)
    {
        double best=double.PositiveInfinity;
        for(int i=1;i<line.Count;i++)
        {
            if(breaks.Contains(i))continue;
            var from=line[i-1];
            var direction=line[i]-from;
            float length=direction.LengthSquared();
            float fraction=length>0?Math.Clamp(Vector3.Dot(point-from,direction)/length,0,1):0;
            best=Math.Min(best,Vector3.Distance(point,from+fraction*direction));
        }
        return best;
    }
}
