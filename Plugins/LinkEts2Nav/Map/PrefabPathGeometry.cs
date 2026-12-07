using System.Numerics;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;
using LinkEts2Nav.Core;
namespace LinkEts2Nav.Map;

/// <summary>Preserves every reachable input/output lane pair and a compatible representative path.</summary>
public static class PrefabPathGeometry
{
    public static IReadOnlyList<RouteEdge> Build(Prefab prefab,PrefabDescriptor descriptor)
        => BuildNavigation(prefab, descriptor, []).Paths;

    internal static IEnumerable<RouteEdge> BuildSignPaths(Prefab prefab, PrefabDescriptor descriptor)
    {
        if (descriptor.NavCurves.Count == 0 || !PrefabPlacement.TryCreate(prefab, descriptor, out var placement)) yield break;
        var nodes = placement.ControlNodes;
        var sampling = new SampledGeometry?[descriptor.NavCurves.Count];
        var targets = nodes.SelectMany(node => node.OutputLines).Where(index => index >= 0).ToHashSet();
        var searches = nodes.SelectMany(node => node.InputLines).Where(index => index >= 0).Distinct()
            .ToDictionary(index => index, index => PrefabCurvePathfinder.FindEach(descriptor, index, targets, prefab.Uid));
        for (int from = 0; from < nodes.Count; from++)
        for (int to = 0; to < nodes.Count; to++)
        {
            var paths = new List<PrefabLanePath>();
            for (int input = 0; input < nodes[from].InputLines.Length; input++)
            for (int output = 0; output < nodes[to].OutputLines.Length; output++)
            {
                int start = nodes[from].InputLines[input], end = nodes[to].OutputLines[output];
                if (start < 0 || end < 0 || !searches[start].TryGetValue(end, out var chain)) continue;
                var points = Passage(sampling, placement, descriptor, chain, prefab, from, to);
                paths.Add(new(prefab.Uid, prefab.Nodes[from].Uid, prefab.Nodes[to].Uid, input, output,
                    0, 0, 0, 0, chain, points, points.Length) { CurveStartPointIndices = points.CurveStarts });
            }
            if (paths.Count != 0)
                yield return new($"prefab:{prefab.Uid:X16}:{from}:{to}", prefab.Nodes[from].Uid, prefab.Nodes[to].Uid,
                    paths[0].Points) { LanePaths = paths, SegmentStarts = paths[0].SegmentStarts };
        }
    }

    internal static (IReadOnlyList<RouteEdge> Paths, NativeLaneGeometry? Geometry) BuildNavigation(
        Prefab prefab, PrefabDescriptor descriptor, IReadOnlyList<NativeContinuationOverride> continuityOverrides)
    {
        int count=descriptor.Nodes.Count;
        PrefabDescriptorInput.AssertInstance(prefab,descriptor);
        PrefabDescriptorInput.AssertCurveIndices(descriptor);
        PrefabDescriptorInput.AssertCurveGeometry(descriptor);
        PrefabDescriptorInput.AssertBlinkers(descriptor);
        if(descriptor.NavCurves.Count==0)return ([], null);
        if(!PrefabPlacement.TryCreate(prefab,descriptor,out var placement))return ([], null);
        var control=placement.ControlNodes;var curves=descriptor.NavCurves;
        var sampling = new SampledGeometry?[descriptor.NavCurves.Count];
        var targets=control.SelectMany(n=>n.OutputLines).Where(i=>i!=-1).ToHashSet();
        var searches=control.SelectMany(n=>n.InputLines).Where(i=>i!=-1).Distinct()
            .ToDictionary(i=>i,i=>PrefabCurvePathfinder.FindEach(descriptor,i,targets,prefab.Uid));
        var laneConnections=PrefabLaneTopology.Build(prefab,descriptor);
        var junction=PrefabJunctionClassifier.Analyze(descriptor);
        var result=new List<RouteEdge>();
        Dictionary<int,int> Order(int node,bool input)
        {
            var lines=input?control[node].InputLines:control[node].OutputLines;
            var valid=lines.Select((line,slot)=>(line,slot)).Where(p=>p.line!=-1).ToArray();
            if(valid.Length==0)return [];
            Vector3 Position(int line)=>placement.ToWorld(input?curves[line].StartPosition:curves[line].EndPosition);
            Vector3 heading=Vector3.Zero;
            foreach(var p in valid)
            {
                var q=input?curves[p.line].StartRotation:curves[p.line].EndRotation;
                var local=Vector3.Transform(-Vector3.UnitZ,q);
                heading+=placement.ToWorld(local)-placement.ToWorld(Vector3.Zero);
            }
            var right=new Vector3(-heading.Z,0,heading.X);
            return valid.OrderBy(p=>Vector3.Dot(Position(p.line)-prefab.Nodes[node].Position,right)).ThenBy(p=>p.slot)
                .Select((p,rank)=>(p.slot,rank)).ToDictionary(p=>p.slot,p=>p.rank);
        }
        var entryOrders = Enumerable.Range(0, count).Select(node => Order(node, true)).ToArray();
        var exitOrders = Enumerable.Range(0, count).Select(node => Order(node, false)).ToArray();
        NativeLanePort[] Ports(IReadOnlyList<Dictionary<int, int>> orders, bool input)
            => orders.SelectMany((slots, node) => slots.Select(slot => new NativeLanePort(
                prefab.Nodes[node].Uid, slot.Key, slot.Value,
                (input ? control[node].InputLines : control[node].OutputLines)[slot.Key]))).ToArray();
        var nativeGeometry=BuildNativeGeometry(prefab.Uid,descriptor,placement) with
        {
            ContinuationOverrides = continuityOverrides,
            Inputs = Ports(entryOrders, true),
            Outputs = Ports(exitOrders, false)
        };
        var forks=PrefabForkTopology.Build(prefab,descriptor,placement,node=>entryOrders[node]);
        var laneSignals=PrefabForkTopology.LaneSignals(prefab,descriptor,placement,node=>entryOrders[node]);
        for(int from=0;from<count;from++)
        for(int to=0;to<count;to++)
        {
            var entryOrder=entryOrders[from];var exitOrder=exitOrders[to];
            var candidates=new List<PrefabLanePath>();
            PrefabLanePath? representative=null;
            for(int input=0;input<control[from].InputLines.Length;input++)
            for(int output=0;output<control[to].OutputLines.Length;output++)
            {
                int start=control[from].InputLines[input],end=control[to].OutputLines[output];
                if(start==-1||end==-1||!searches[start].TryGetValue(end,out var chain))continue;
                var lanePoints = Passage(sampling, placement, descriptor, chain, prefab, from, to);
                var path=new PrefabLanePath(prefab.Uid,prefab.Nodes[from].Uid,prefab.Nodes[to].Uid,input,output,
                    entryOrder[input],exitOrder[output],entryOrder.Count,exitOrder.Count,chain,lanePoints,
                    lanePoints.Length)
                    {NativeGeometry=nativeGeometry,CurveStartPointIndices=lanePoints.CurveStarts,CurveBlinkers=chain.Select(i=>(LaneBlinker)(int)curves[i].Blinker).ToArray(),
                        NativeBranchSignal=laneSignals.GetValueOrDefault((prefab.Nodes[from].Uid,input,prefab.Nodes[to].Uid,output))};
                candidates.Add(path);
                if (representative is null || path.LengthMeters < representative.LengthMeters)
                    representative = path;
            }
            if(representative is null)continue;
            var indices=representative.CurveIndices;
            result.Add(new($"prefab:{prefab.Uid:X16}:{from}:{to}",prefab.Nodes[from].Uid,prefab.Nodes[to].Uid,representative.Points)
                {LaneConnections=laneConnections,LanePaths=candidates.ToArray(),Junction=junction,
                    ControlPositions=(prefab.Nodes[from].Position,prefab.Nodes[to].Position),SegmentStarts=representative.SegmentStarts,
                    IsMinorStraight=junction.IsMinorPassage((from+prefab.Origin)%count,(to+prefab.Origin)%count),
                    ForkInfo=forks.GetValueOrDefault(prefab.Nodes[from].Uid),
                    NativeCurveSpans=indices.Zip(representative.CurveStartPointIndices,(curve,start)=>new PrefabCurveSpan(curve,start)).ToArray(),
                    NativeEntryTangent=placement.ToWorldDirection(Vector3.Transform(-Vector3.UnitZ,curves[indices[0]].StartRotation)),
                    NativeExitTangent=placement.ToWorldDirection(Vector3.Transform(-Vector3.UnitZ,curves[indices[^1]].EndRotation))});
        }
        return (result, nativeGeometry);
    }

    internal static RouteEdge WithReferenceLane(RouteEdge edge,PrefabLanePath lane)
    {
        var geometry=lane.NativeGeometry!;
        var entry=geometry.Curves.First(c=>c.Index==lane.CurveIndices[0]).StartTangent;
        var exit=geometry.Curves.First(c=>c.Index==lane.CurveIndices[^1]).EndTangent;
        return edge with {Points=lane.Points,
            NativeCurveSpans=lane.CurveIndices.Zip(lane.CurveStartPointIndices,(c,i)=>new PrefabCurveSpan(c,i)).ToArray(),
            NativeEntryTangent=Vector3.Normalize(entry),NativeExitTangent=Vector3.Normalize(exit),
            SegmentStarts=lane.SegmentStarts};
    }

    private static NativeLaneGeometry BuildNativeGeometry(ulong prefabUid,PrefabDescriptor descriptor,PrefabPlacement placement)
    {
        // Access projection disconnects forbidden curves from all links and ports.
        var curves=descriptor.NavCurves;
        var inputIndices=descriptor.Nodes.SelectMany(n=>n.InputLines).Where(i=>i!=-1).Distinct().Order().ToArray();
        var outputIndices=descriptor.Nodes.SelectMany(n=>n.OutputLines).Where(i=>i!=-1).Distinct().Order().ToArray();
        var included=inputIndices.Concat(outputIndices).ToHashSet();
        for(int index=0;index<curves.Count;index++)
        {
            foreach(int adjacent in curves[index].NextLines.Concat(curves[index].PreviousLines))
            {
                included.Add(index);
                included.Add(adjacent);
            }
        }
        var result=new List<NativeLaneCurve>();
        Vector3 Derivative(Quaternion rotation,float length)
            =>float.IsFinite(rotation.LengthSquared())&&rotation.LengthSquared()>1e-10f
                ?placement.ToWorldDirection(Vector3.Transform(-Vector3.UnitZ,rotation))*length:Vector3.Zero;
        foreach(int i in included.Order())
        {
            var curve=curves[i];
            result.Add(new(i,placement.ToWorld(curve.StartPosition),placement.ToWorld(curve.EndPosition),
                Derivative(curve.StartRotation,curve.Length),Derivative(curve.EndRotation,curve.Length),
                curve.NextLines.Distinct().ToArray(),curve.PreviousLines.Distinct().ToArray())
                {Blinker=(LaneBlinker)(int)curve.Blinker});
        }
        return new(prefabUid,result.ToArray())
        {
            InputCurveIndices=inputIndices,
            OutputCurveIndices=outputIndices
        };
    }

    private static CurveChainGeometry Passage(SampledGeometry?[] samples, PrefabPlacement placement,
        PrefabDescriptor descriptor, IReadOnlyList<int> chain, Prefab prefab, int from, int to)
    {
        SampledGeometry Resolve(int index)
        {
            if (samples[index] is { } existing) return existing;
            var curve = descriptor.NavCurves[index];
            var created = CurveGeometry(curve, placement, Math.Clamp((int)Math.Ceiling(curve.Length / 3), 4, 256));
            return samples[index] = created;
        }

        var geometry = new CurveChainGeometry(chain.Select(Resolve).ToArray());
        if (!double.IsFinite(geometry.Length) || geometry.Length <= .001)
            throw new NavigationContractException($"Prefab {prefab.Uid:X16}, interfaces {prefab.Nodes[from].Uid:X16} " +
                $"to {prefab.Nodes[to].Uid:X16}, curves [{string.Join(',', chain)}]: unusable sampled length {geometry.Length} m.");
        return geometry;
    }

    internal static Vector3[] SampleCurve(NavCurve curve, PrefabPlacement placement)
        => CurveGeometry(curve, placement, Math.Clamp((int)Math.Ceiling(curve.Length / 3), 4, 256)).ToArray();

    internal static UniformCurveGeometry CurveGeometry(NavCurve curve, PrefabPlacement placement, int intervals)
    {
        var start = curve.StartPosition;
        var end = curve.EndPosition;
        var startDirection = Vector3.Transform(-Vector3.UnitZ, curve.StartRotation);
        var endDirection = Vector3.Transform(-Vector3.UnitZ, curve.EndRotation);
        float length = curve.Length;
        return new(intervals, index =>
        {
            float t = (float)index / intervals, t2 = t * t, t3 = t2 * t;
            var position = placement.ToWorld((2*t3 - 3*t2 + 1)*start
                + (t3 - 2*t2 + t)*startDirection*length
                + (-2*t3 + 3*t2)*end
                + (t3 - t2)*endDirection*length);
            if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
                throw new NavigationContractException($"PPD curve at t={t} has nonfinite sampled coordinates.");
            return position;
        });
    }
}
