using System.Globalization;
using System.Numerics;
using LinkEts2Nav.Core;
namespace LinkEts2Nav.Map;

/// <summary>Marks roundabout visits and creates their actions without replacing any route edge.</summary>
public static class RoundaboutRoutePlanner
{
    private const double FullTurn=2*Math.PI;
    private const double BearingTolerance=1e-6;

    public static IReadOnlyList<RoundaboutRouteRange> Build(IReadOnlyList<RouteEdge> route,
        IReadOnlyDictionary<ulong, RoundaboutStructure> annotations,IReadOnlyList<int> sourceNodeIndices,
        Func<ulong,Vector3?>? mapNodePosition=null)
        => Build(route, annotations, sourceNodeIndices, 0, mapNodePosition);

    internal static IReadOnlyList<RoundaboutRouteRange> Build(IReadOnlyList<RouteEdge> route,
        IReadOnlyDictionary<ulong,RoundaboutStructure> annotations,IReadOnlyList<int> sourceNodeIndices,
        long firstNodeOrdinal,Func<ulong,Vector3?>? mapNodePosition,
        int startVisit=0,IReadOnlyList<RoundaboutRouteRange>? previous=null,IReadOnlyList<double>? referenceStarts=null,IReadOnlySet<int>? recheckVisits=null,
        bool confirmedInternalGoal=false,bool deferActions=false,Func<bool>? confirmInternalGoal=null,
        Action<int,NavigationManeuver>? actionConstructed=null)
    {
        ValidateSourceNodes(route,sourceNodeIndices);
        var result = previous?.Where(range=>range.EndVisitIndexExclusive<=startVisit).ToList()??[];
        var offsets=referenceStarts??Offsets(route);
        var retained=recheckVisits is null?null:previous?.Where(range=>
            !recheckVisits.Any(range.ContainsVisit)).ToDictionary(range=>range.StartVisitIndex);
        RoundaboutStructure? Owner(int visit) => TryOwner(route[visit],out ulong uid)?annotations.GetValueOrDefault(uid):null;
        bool EndsAt(RoundaboutStructure ring,int visit) => ring.ExitPorts.Any(p=>p.BoundaryNodeUid==route[visit].EndNodeUid);
        foreach(var (ring,range) in SpecialStructureRouteRanges.Find(route,sourceNodeIndices,firstNodeOrdinal,offsets,Owner,EndsAt,startVisit,(a,b)=>a.Id==b.Id))
        {
            if(retained?.GetValueOrDefault(range.StartVisitIndex) is {} existing
                && existing.EndVisitIndexExclusive==range.EndVisitIndexExclusive)
                result.Add(existing);
            else if(deferActions)
            {
                int first=range.StartVisitIndex,last=range.EndVisitIndexExclusive-1;
                bool endsInside=last==route.Count-1&&ring.InternalNodes.Contains(route[last].EndNodeUid);
                result.Add(new(ring.Id,first,last+1,range.StartMeters,range.EndMeters,[])
                {
                    StartsInside=!ring.EntryPorts.Any(port=>port.NodeUid==route[first].StartNodeUid),
                    EndsInside=endsInside,AwaitingExit=endsInside&&!confirmedInternalGoal,
                    PlanPassage=()=>BuildRange(route,ring,first,last,range.EntryOrdinal,range.StartMeters,range.EndMeters,
                        mapNodePosition,confirmedInternalGoal&&(!endsInside||confirmInternalGoal?.Invoke()!=false),actionConstructed)
                });
            }
            else result.Add(BuildRange(route,ring,range.StartVisitIndex,range.EndVisitIndexExclusive-1,range.EntryOrdinal,
                range.StartMeters,range.EndMeters,mapNodePosition,confirmedInternalGoal,actionConstructed));
        }
        return result;
    }

    private static double[] Offsets(IReadOnlyList<RouteEdge> route)
    {
        var offsets=new double[route.Count+1];
        for(int i=0;i<route.Count;i++)offsets[i+1]=offsets[i]+RouteGeometry.Length(route[i]);
        return offsets;
    }

    private static RoundaboutRouteRange BuildRange(IReadOnlyList<RouteEdge> route, RoundaboutStructure ring,
        int first, int last, long sourceNodeIndex, double startMeters, double endMeters, Func<ulong,Vector3?>? mapNodePosition,bool confirmedInternalGoal,
        Action<int,NavigationManeuver>? actionConstructed)
    {
        ulong firstNode=route[first].StartNodeUid;
        var entry = ring.EntryPorts.SingleOrDefault(p => p.NodeUid == firstNode);
        bool startsInside=entry is null;
        if(startsInside && (first!=0 || !ring.InternalNodes.Contains(firstNode)))
        {
            if(first==0)throw new NotSupportedException($"Roundabout {ring.Id}: route starts at {firstNode:X16} without a retained entry interface or a proven internal start.");
            throw new InvalidDataException($"Roundabout {ring.Id}: route entry {firstNode:X16} is not a declared entry interface.");
        }
        if(!double.IsFinite(ring.RingLength)||ring.RingLength<=0)
            throw new InvalidDataException($"Roundabout {ring.Id}: invalid reference length {ring.RingLength}.");
        ulong lastNode=route[last].EndNodeUid;
        bool endsInside=last==route.Count-1 && ring.InternalNodes.Contains(lastNode);
        RoundaboutRouteRange Range(int? exitNumber, IReadOnlyList<(int Number,double AlongMeters)> passed, double? departure)
        {
            var actions=BuildActions(ring.Id,sourceNodeIndex,route[first],route[last],startMeters,endMeters,exitNumber,passed,departure,startsInside);
            if(actionConstructed is not null)
                foreach(var action in actions)actionConstructed(first,action);
            return new(ring.Id,first,last+1,startMeters,endMeters,actions){StartsInside=startsInside,EndsInside=endsInside};
        }
        if(endsInside)
            return confirmedInternalGoal?Range(null,[],null)
                :new(ring.Id,first,last+1,startMeters,endMeters,[])
                    {StartsInside=startsInside,EndsInside=true,AwaitingExit=true};
        var exitMatches=ring.ExitPorts.Where(p=>p.BoundaryNodeUid==lastNode).ToArray();
        if(exitMatches.Length!=1)
            throw new InvalidDataException($"Roundabout {ring.Id}: invalid exit interface {lastNode:X16}.");
        var edges = route.Skip(first).Take(last - first + 1).ToArray();
        var points = edges.SelectMany(e => e.Points).ToArray();
        var starts=new List<int>();int pointOffset=0;
        foreach(var edge in edges)
        {
            if(pointOffset>0)starts.Add(pointOffset);
            starts.AddRange(edge.SegmentStarts.Select(n=>n+pointOffset));pointOffset+=edge.Points.Count;
        }
        double length=endMeters-startMeters;
        var selectedPort=exitMatches[0];
        double departure=NativeDeparture(selectedPort,edges)
            ??Project(selectedPort.DepartureCandidates,points,starts,0,length,true);
        double startBearing;
        if(entry is not null)startBearing=entry.Bearing;
        else if(sourceNodeIndex==0 && ring.BearingFrame is {} frame && mapNodePosition?.Invoke(firstNode) is {} position
            &&float.IsFinite(position.X)&&float.IsFinite(position.Z)&&(position.X!=frame.CenterX||position.Z!=frame.CenterZ))
            startBearing=frame.Bearing(position);
        else
        {
            // A component may start after a gap in the loaded route. Its exit is known, its original entry is not.
            return Range(null,[],departure);
        }
        // Bearings already follow the ring's native circulation direction.
        double Ahead(RoundaboutExitPort port)=>(port.Bearing-startBearing+FullTurn)%FullTurn;
        var ordered = ring.ExitPorts.GroupBy(p => p.BoundaryNodeUid)
            .Select(g => (Port:g.MinBy(Ahead)!,Angle:g.Min(Ahead))).OrderBy(p => p.Angle).ToArray();
        bool ambiguous = ordered.Zip(ordered.Skip(1)).Any(p => Math.Abs(p.First.Angle - p.Second.Angle) < BearingTolerance);
        if(ambiguous)return Range(null,[],departure);
        if(startsInside&&ordered.Any(p=>AtStartBearing(p.Angle)))
            ordered=OrderTiedExits(ordered,selectedPort,departure,ring.BearingFrame!.Value,startBearing,points,starts,length);
        int ordinal=Array.FindIndex(ordered,p=>p.Port.BoundaryNodeUid==selectedPort.BoundaryNodeUid)+1;
        if(ordinal==0)throw new InvalidDataException($"Roundabout {ring.Id}: selected exit has no entry-relative ordinal.");
        var cues=new List<(int Number,double AlongMeters)>();double previous=0;
        for(int n=0;n<ordinal-1;n++)
        {
            var port=ordered[n].Port;
            double along=Project(port.DepartureCandidates,points,starts,previous,departure);
            cues.Add(new(n+1,along));previous=along;
        }
        return Range(ordinal,cues,departure);
    }
    private static bool AtStartBearing(double angle)=>Math.Min(angle,FullTurn-angle)<BearingTolerance;

    // Coincident rays can be reached immediately or after one circuit. Use the
    // departure on this route to choose the right side of the angular cut.
    private static (RoundaboutExitPort Port,double Angle)[] OrderTiedExits(
        IEnumerable<(RoundaboutExitPort Port,double Angle)> ports,RoundaboutExitPort selected,double departure,
        RoundaboutBearingFrame frame,double startBearing,IReadOnlyList<Vector3> points,IReadOnlyList<int> starts,double length)
    {
        var ordered=new List<(RoundaboutExitPort Port,double Angle)>();
        foreach(var port in ports)
        {
            if(!AtStartBearing(port.Angle)){ordered.Add(port);continue;}
            bool target=port.Port.BoundaryNodeUid==selected.BoundaryNodeUid;
            double along=target?departure:Project(port.Port.DepartureCandidates,points,starts,0,length);
            if(!target&&(along<=0||along>=departure))continue;
            double sweep=TravelledBearing(frame,startBearing,points,starts,along);
            ordered.Add((port.Port,sweep>Math.PI?FullTurn:0));
        }
        return ordered.OrderBy(p=>p.Angle).ToArray();
    }

    private static double TravelledBearing(RoundaboutBearingFrame frame,double previous,
        IReadOnlyList<Vector3> points,IReadOnlyList<int> starts,double remaining)
    {
        double sweep=0;
        for(int i=0;i<points.Count&&remaining>0;i++)
        {
            var point=points[i];
            double length=i==0||starts.Contains(i)?0:Vector3.Distance(points[i-1],point);
            if(remaining<length)point=Vector3.Lerp(points[i-1],point,(float)(remaining/length));
            double angle=frame.Bearing(point);
            sweep+=Math.IEEERemainder(angle-previous,FullTurn);
            previous=angle;
            remaining-=length;
        }
        return sweep;
    }
    [System.Diagnostics.Conditional("DEBUG")]
    private static void ValidateSourceNodes(IReadOnlyList<RouteEdge> route,IReadOnlyList<int> sourceNodeIndices)
    {
        if(sourceNodeIndices.Count!=route.Count||sourceNodeIndices.Any(i=>i<0)||sourceNodeIndices.Distinct().Count()!=route.Count)
            throw new NavigationContractException("Each raw route visit requires its unique original SDK source-node index.");
    }
    private static IReadOnlyList<NavigationManeuver> BuildActions(string ringId,long sourceNodeIndex,RouteEdge entry,
        RouteEdge exit,double start,double end,int? exitNumber,IReadOnlyList<(int Number,double AlongMeters)> passed,double? departure,bool startsInside)
    {
        // Use the complete SDK route occurrence, not this active component's
        // local visit index, which changes when earlier map geometry unloads.
        string sequence=$"roundabout:{ringId}:{entry.StartNodeUid:X16}:visit:{sourceNodeIndex}";
        string id=sequence+$":{exit.EndNodeUid:X16}";
        var actions=new List<NavigationManeuver>();
        if(!startsInside)
            actions.Add(new(id+":enter",ManeuverKind.EnterRoundabout,start,entry.Id,exit.Id)
            {EntryDistanceMeters=start,EndDistanceMeters=end,JunctionId="roundabout:"+ringId,SpeechSequenceId=sequence,HasSdkVisitIdentity=true,
                SpeechSequenceStartDistanceMeters=start,Instruction="进入环岛",
                NearInstruction=exitNumber is {} number?"进入环岛，请从第"+NavigationPrompts.Number(number)+"出口驶出":"进入环岛"});
        foreach(var cue in passed)
        {
            actions.Add(new(id+":exit:"+cue.Number,ManeuverKind.PassRoundaboutExit,
                start+cue.AlongMeters,entry.Id,exit.Id)
            {EntryDistanceMeters=start,EndDistanceMeters=end,JunctionId="roundabout:"+ringId,ExecutionOnly=true,SpeechSequenceId=sequence,HasSdkVisitIdentity=true,
                SpeechSequenceStartDistanceMeters=start,SpeechSequenceOrder=cue.Number,
                Instruction="经过第"+NavigationPrompts.Number(cue.Number)+"出口"});
        }
        if(departure is {} along)
            actions.Add(new(id+":exit:"+(exitNumber?.ToString()??"selected"),ManeuverKind.ExitRoundabout,start+along,entry.Id,exit.Id)
            {EntryDistanceMeters=start,EndDistanceMeters=end,JunctionId="roundabout:"+ringId,ExecutionOnly=true,SpeechSequenceId=sequence,HasSdkVisitIdentity=true,
                SpeechSequenceStartDistanceMeters=start,SpeechSequenceOrder=exitNumber??1,Instruction="驶出环岛"});
        return actions.ToArray();
    }
    // A target exit must use the actual selected native branch, not another lane
    // ring's spatially close departure near the entrance. Mileage follows the
    // selected polyline; metadata records indices, not a second route geometry.
    private static double? NativeDeparture(RoundaboutExitPort port,IEnumerable<RouteEdge> route)
    {
        double offset=0;double? first=null;
        foreach(var edge in route)
        {
            if(TryOwner(edge,out ulong owner))
            {
                LanePolyline? line = null;
                for (int i = 0; i < edge.NativeCurveSpans.Count; i++)
                {
                    var span = edge.NativeCurveSpans[i];
                    if(!port.DepartureBranches.Any(b=>b.Curve.ItemUid==owner&&b.Curve.CurveIndex==span.CurveIndex))continue;
                    double along = offset + (edge.Points is CurveChainGeometry chain ? chain.CurveStation(i)
                        : (line ??= new LanePolyline(edge.Points, edge.SegmentStarts)).Along[span.PointIndex]);
                    first=first is {} known?Math.Min(known,along):along;
                }
            }
            offset+=RouteGeometry.Length(edge);
        }
        return first;
    }
    // Locate each physical departure on the actual selected path, preserving exit order.
    private static double Project(IReadOnlyList<Vector3> candidates,IReadOnlyList<Vector3> path,IReadOnlyList<int> starts,
        double minimum,double maximum,bool preferLater=false)
    {
        double offset=0,bestAlong=double.NaN,bestDistance=double.PositiveInfinity;
        for(int i=1;i<path.Count;i++)
        {
            if(starts.Contains(i))continue;
            var a=path[i-1];var delta=path[i]-a;double length=delta.Length();
            if(length>0 && offset+length>=minimum && offset<=maximum)
            {
                double low=Math.Max(0,(minimum-offset)/length),high=Math.Min(1,(maximum-offset)/length);
                foreach(var point in candidates)
                {
                    float t=(float)Math.Clamp(Vector3.Dot(point-a,delta)/(length*length),low,high);
                    double distance=Vector3.DistanceSquared(point,a+t*delta),along=offset+t*length;
                    if(distance<bestDistance-1e-6||preferLater&&Math.Abs(distance-bestDistance)<=1e-6&&along>bestAlong)
                    {bestDistance=distance;bestAlong=along;}
                }
            }
            offset+=length;
        }
        if(!double.IsFinite(bestAlong))
            throw new InvalidDataException($"Roundabout departure has no projection onto a usable route segment in [{minimum}, {maximum}].");
        return bestAlong;
    }
    private static bool TryOwner(RouteEdge road, out ulong uid)
    {
        var parts = road.Id.Split(':');
        return ulong.TryParse(parts.Length == 4 && parts[0] == "prefab" ? parts[1] : road.Id,
            NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uid);
    }
}
