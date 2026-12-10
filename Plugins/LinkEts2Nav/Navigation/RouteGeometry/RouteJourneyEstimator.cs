using System.Numerics;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;
using GameMap=TruckLib.ScsMap.Map;

namespace LinkEts2Nav.Map;

public sealed record RouteJourneyEstimate(double? WorldMeters,double? RealSeconds,string? Failure)
{
    public bool Ready=>WorldMeters is not null&&RealSeconds is not null&&Failure is null;
}

/// <summary>
/// Estimates the stable route from its current interface, independently of vehicle pose.
/// Ordinary prefab chords need no PPD geometry; same-interface returns query cached native chains on demand.
/// Per-call spans are released afterwards; no route-sector scan or full-map geometry copy is performed.
/// </summary>
public sealed class RouteJourneyEstimator(GameMapData map,Func<Road,bool,SpeedLimitResult> categorySpeed,double prefabDistanceFactor=1,FerryJourneyIndex? ferries=null,
    Func<Prefab,ulong,ulong,IReadOnlyList<double>>? prefabLengths=null)
{
    public RouteJourneyEstimator(GameMap host,Func<Road,bool,SpeedLimitResult> categorySpeed,double prefabDistanceFactor=1,FerryJourneyIndex? ferries=null,
        Func<Prefab,ulong,ulong,IReadOnlyList<double>>? prefabLengths=null)
        :this(new GameMapData(host),categorySpeed,prefabDistanceFactor,ferries,prefabLengths) { }
    internal const double TransportSeconds = 60;

    private sealed record Span(MapItem? Item,double Length,bool Forward,bool IsTransfer=false);
    private static RouteJourneyEstimate Missing(string reason)=>new(null,null,reason);

    public RouteJourneyEstimate Estimate(NavigationRouteState route)
    {
        if(!double.IsFinite(prefabDistanceFactor)||prefabDistanceFactor<=0)return Missing("The prefab distance factor is invalid");
        var nodes=route.FullRoute.Nodes;
        if(route.CurrentNode is null||route.FullRoute.MayBeTruncated||nodes.Count-route.CurrentNodeIndex<2)
            return Missing("The remaining route is unavailable or truncated");
        if(route.FullRoute.ConfirmedGoalUid is null)
            return Missing("The route endpoint is unverified");
        var spans=new List<Span>();
        for(int i=route.CurrentNodeIndex;i<nodes.Count-1;i++)
        {
            bool transfer=ferries?.Connects(nodes[i].Uid,nodes[i+1].Uid)==true;
            // The SDK also emits ferry activation nodes between a port interface
            // and the actual cross-port edge. They are not PPD interface nodes.
            if(ferries?.TryPortPassage(nodes[i].Uid,nodes[i+1].Uid,out double portChord)==true)
            {
                if(portChord>0)spans.Add(new(null,portChord*prefabDistanceFactor,true));
                continue;
            }
            if(!TryNode(nodes[i].Uid,out var start))
            {
                if(transfer){spans.Add(new(null,0,true,true));continue;}
                return Missing($"Physical route node has not loaded: {nodes[i].Uid:X16}");
            }
            var owners=Owners(start).ToArray();Span? span=null;int stop=i+1;
            if(TryNode(nodes[stop].Uid,out var direct))
            {
                var roads=owners.OfType<Road>().Where(r=>Joins(r,start.Uid,direct.Uid)).ToArray();
                if(roads.Length>1)return Missing("The route road connection is ambiguous");
                if(roads.Length==1)
                {
                    if(owners.OfType<Prefab>().Any(p=>p.Nodes.Any(n=>n.Uid==start.Uid)&&p.Nodes.Any(n=>n.Uid==direct.Uid)))
                        return Missing("The route connection is claimed by both a road and a prefab");
                    var road=roads[0];span=new(road,road.Length,road.Node.Uid==start.Uid);
                }
            }
            if(span is null&&transfer)span=new(null,0,true,true);
            if(span is null&&nodes[i].Uid==nodes[stop].Uid)
            {
                double sdkMeters=(route.LatestDistanceToEnd(i)-route.LatestDistanceToEnd(stop))??double.NaN;
                if(!double.IsFinite(sdkMeters)||sdkMeters<=0)return Missing($"Same-interface route span has no valid positive distance: {start.Uid:X16}");
                if(prefabLengths is null)return Missing($"Same-interface prefab span lacks a native path query: {start.Uid:X16}");
                var loops=owners.OfType<Prefab>().Where(p=>p.Nodes.Any(n=>n.Uid==start.Uid))
                    .SelectMany(p=>prefabLengths(p,start.Uid,start.Uid).Select(d=>new Span(p,d,true))).ToArray();
                if(loops.Length==0)return Missing($"Same-interface prefab has no valid loop: {start.Uid:X16}");
                if(loops.Length==1)span=loops[0];
                else
                {
                    // The SDK retains a positive leg for a return to the same interface.
                    // Scale is only a lane-candidate hint; the chosen distance remains native PPD geometry.
                    var scales=new[]{map.Header?.NormalScale,map.Header?.CityScale}
                        .OfType<float>().Where(v=>float.IsFinite(v)&&v>0).Distinct().ToArray();
                    if(scales.Length==0)return Missing("Map scale is unavailable, so a same-interface native path cannot be selected");
                    span=loops.OrderBy(p=>scales.Min(scale=>Math.Abs(p.Length*scale-sdkMeters)))
                        .ThenBy(p=>p.Length).First();
                }
            }
            if(span is null)
            {
                // Unknown internal UID records may be crossed only between two
                // actual interfaces of one common prefab. A known different road
                // boundary ends the search; it is never silently bridged.
                var candidates=new List<(Span Span,int Stop)>();
                foreach(var prefab in owners.OfType<Prefab>().Where(p=>p.Nodes.Any(n=>n.Uid==start.Uid)))
                    for(int j=i+1;j<nodes.Count;j++)
                    {
                        if(!TryNode(nodes[j].Uid,out var end))continue;
                        if(prefab.Nodes.Any(n=>n.Uid==end.Uid))
                        {
                            if(end.Uid!=start.Uid)candidates.Add((new(prefab,Vector3.Distance(start.Position,end.Position)*prefabDistanceFactor,true),j));
                            break;
                        }
                        if(Owners(end).Any(o=>o.Uid!=prefab.Uid))break;
                    }
                if(candidates.Count!=1)return Missing($"Route connection is missing or has ambiguous ownership: {start.Uid:X16}");
                (span,stop)=candidates[0];
            }
            if(!double.IsFinite(span.Length)||span.Length<0||span.Item is Road&&span.Length==0)return Missing("The host road length is invalid");
            spans.Add(span);i=stop-1;
        }
        var speeds=new double?[spans.Count];
        for(int i=0;i<spans.Count;i++)if(spans[i].Item is Road road)
        {
            var speed=categorySpeed(road,spans[i].Forward);
            if(speed.Kph is not >0)return Missing($"Road class speed limit is unavailable: {road.Uid:X16}; {speed.Reason}");
            speeds[i]=speed.Kph is >0?speed.Kph:null;
        }
        // Consecutive prefabs borrow the closest road category on either side.
        // Where both exist, the slower category provides a conservative estimate.
        double? previous=null;var behind=new double?[spans.Count];
        for(int i=0;i<spans.Count;i++){if(spans[i].IsTransfer){previous=null;continue;}if(speeds[i] is {} speed)previous=speed;behind[i]=previous;}
        double? following=null;
        for(int i=spans.Count-1;i>=0;i--)
        {
            if(spans[i].IsTransfer){following=null;continue;}
            if(spans[i].Item is Road){following=speeds[i];continue;}
            speeds[i]=behind[i] is {} a&&following is {} b?Math.Min(a,b):behind[i]??following;
            if(speeds[i] is null)return Missing("The prefab has no usable speed limit from an adjacent road class");
        }
        double meters=0,seconds=0;
        for(int i=0;i<spans.Count;i++)
        {
            if(spans[i].IsTransfer){seconds+=TransportSeconds;continue;}
            double length=spans[i].Length;
            meters+=length;seconds+=length/(speeds[i]!.Value*.8/3.6);
        }
        return new(meters,seconds,null);
    }

    private bool TryNode(ulong uid,out INode node)
    {
        node=null!;
        // TruckLib's internal unresolved-node implementation throws on access.
        if(!map.Nodes.TryGetValue(uid,out var candidate)||candidate is not Node)return false;
        node=candidate;return true;
    }
    private IEnumerable<MapItem> Owners(INode node)
        =>new[]{node.ForwardItem,node.BackwardItem}.Where(o=>o is not null).DistinctBy(o=>o.Uid)
            .Select(o=>map.Items.TryGetValue(o.Uid,out var actual)?actual:o as MapItem).OfType<MapItem>()
            .Where(o=>o is Road or Prefab);
    private static bool Joins(Road road,ulong a,ulong b)
        =>road.Node.Uid==a&&road.ForwardNode.Uid==b||road.Node.Uid==b&&road.ForwardNode.Uid==a;
}
