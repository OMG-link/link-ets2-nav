namespace LinkEts2Nav.Core;

/// <summary>Relates native identity traces to the route's entry and outlet ports.</summary>
internal sealed class NativeLaneTracePaths(NativeLaneGraph graph)
{
    private readonly Dictionary<ulong, PrefabPaths> prefabs = [];
    private readonly Dictionary<RouteEdge,IReadOnlyList<PrefabLanePath>> forward = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<RouteEdge,IReadOnlyList<PrefabLanePath>> backward = new(ReferenceEqualityComparer.Instance);

    internal IReadOnlyList<PrefabLanePath> For(RouteEdge edge,bool upstream=false)
    {
        if(edge.LanePaths.FirstOrDefault() is not {} sample)return [];
        var published=graph.PrefabGeometry(sample.PrefabUid);
        var geometry=published??sample.NativeGeometry;
        // Older serialized lane fixtures have geometry but no native port table.
        if(published is null&&(geometry is null||geometry.Inputs.Count==0&&geometry.Outputs.Count==0))return edge.LanePaths;
        var cache=upstream?backward:forward;
        if(cache.TryGetValue(edge,out var existing))return existing;
        if(!prefabs.TryGetValue(sample.PrefabUid,out var paths))prefabs.Add(sample.PrefabUid,paths=new(geometry!));
        var ports=paths.For(edge.StartNodeUid,edge.EndNodeUid,upstream);
        if(ports.Length==0)
            throw new NavigationContractException($"Prefab {sample.PrefabUid:X16}, entry {edge.StartNodeUid:X16} slot {sample.EntryLane}, "
                +$"exit {edge.EndNodeUid:X16} slot {sample.ExitLane}: the published passage has no native port path. "
                +"Reproduce with LinkEts2Nav.Probe audit-native-lane-tracing.");
        return cache[edge]=sample.LaneSeams is null?ports:ports.Select(path=>path with
            {LaneSeams=sample.LaneSeams,ReverseSeams=sample.ReverseSeams}).ToArray();
    }

    private sealed class PrefabPaths(NativeLaneGeometry geometry)
    {
        private readonly NativeLaneIdentityTracer tracer=new(geometry);
        private readonly Dictionary<int,NativeLaneCurve> curves=geometry.Curves.ToDictionary(curve=>curve.Index);
        private readonly ILookup<ulong,NativeLanePort> inputs=geometry.Inputs.ToLookup(port=>port.NodeUid);
        private readonly ILookup<ulong,NativeLanePort> outputs=geometry.Outputs.ToLookup(port=>port.NodeUid);
        private readonly Dictionary<(bool Upstream,int Target),Dictionary<int,int>> reachability=[];
        private readonly Dictionary<(bool Upstream,ulong Node,int Slot),NativeLaneIdentityTrace> traces=[];
        private readonly Dictionary<int,SampledGeometry> samples=[];
        private readonly Dictionary<(ulong From,ulong To,bool Upstream),PrefabLanePath[]> paths=[];

        internal PrefabLanePath[] For(ulong from,ulong to,bool upstream)
        {
            var key=(from,to,upstream);
            if(paths.TryGetValue(key,out var built))return built;
            var result=new List<PrefabLanePath>();
            var entries=inputs[from];
            var exits=outputs[to];
            foreach(var entry in entries)
            foreach(var exit in exits)
            {
                var origin=upstream?exit:entry;
                var goal=upstream?entry:exit;
                var reachable=Reach(goal.CurveIndex,upstream);
                if(!reachable.ContainsKey(origin.CurveIndex))continue;
                var trace=Trace(origin,upstream);
                var preferred=trace.CurveIndices.ToList();
                var upstreamEnd=trace;
                if(upstream)
                {
                    var followed=new HashSet<int>();
                    while(upstreamEnd is {End:NativeLaneTraceEnd.SplitBirth,Point:{} birth}&&followed.Add(birth.SharedCurveIndex))
                    {
                        upstreamEnd=tracer.UpstreamOfBirth(birth.SharedCurveIndex,origin.NodeUid,origin.Slot);
                        preferred.AddRange(upstreamEnd.CurveIndices);
                    }
                }
                var chain=new List<int>{origin.CurveIndex};
                int index=1;
                while(chain[^1]!=goal.CurveIndex&&index<preferred.Count&&reachable.ContainsKey(preferred[index])
                    &&!chain.Contains(preferred[index]))
                    chain.Add(preferred[index++]);
                while(!Complete(goal.CurveIndex,upstream,reachable,chain,chain.ToHashSet()))
                {
                    if(chain.Count==1)
                        throw new NavigationContractException($"Prefab {geometry.PrefabUid:X16}, node {origin.NodeUid:X16}, slot {origin.Slot}: "
                            +$"native path cannot reach node {goal.NodeUid:X16}, slot {goal.Slot}.");
                    chain.RemoveAt(chain.Count-1);
                }
                bool includesNativeEvent=chain.Take(trace.CurveIndices.Count).SequenceEqual(trace.CurveIndices)
                    &&(trace.Port is null||trace.Port==goal);
                bool includesSourceStop=upstream&&upstreamEnd.End==NativeLaneTraceEnd.NoMainContinuation
                    &&chain.Take(preferred.Count).SequenceEqual(preferred);
                if(upstream)chain.Reverse();
                var line=new CurveChainGeometry(chain.Select(Sample).ToArray());
                result.Add(new(geometry.PrefabUid,from,to,entry.Slot,exit.Slot,entry.Order,exit.Order,
                    entries.Count(),exits.Count(),chain.ToArray(),line,line.Length)
                {
                    NativeGeometry=geometry,CurveStartPointIndices=line.CurveStarts,
                    TraceIdentity=includesNativeEvent?trace:null,UpstreamSourceStop=includesSourceStop?upstreamEnd:null
                });
            }
            return paths[key]=result.ToArray();
        }

        private NativeLaneIdentityTrace Trace(NativeLanePort origin,bool upstream)
        {
            var key=(upstream,origin.NodeUid,origin.Slot);
            if(!traces.TryGetValue(key,out var trace))
                traces[key]=trace=upstream?tracer.FromOutput(origin.NodeUid,origin.Slot):tracer.FromInput(origin.NodeUid,origin.Slot);
            return trace;
        }

        private Dictionary<int,int> Reach(int target,bool upstream)
        {
            if(reachability.TryGetValue((upstream,target),out var distances))return distances;
            distances=new(){{target,0}};
            var queue=new Queue<int>();
            queue.Enqueue(target);
            while(queue.TryDequeue(out var current))
                foreach(int adjacent in Links(current,!upstream))
                    if(distances.TryAdd(adjacent,distances[current]+1))queue.Enqueue(adjacent);
            return reachability[(upstream,target)]=distances;
        }

        private bool Complete(int target,bool upstream,IReadOnlyDictionary<int,int> reachable,List<int> chain,HashSet<int> seen)
        {
            if(chain[^1]==target)return true;
            foreach(int next in Links(chain[^1],upstream).Where(reachable.ContainsKey).OrderBy(curve=>reachable[curve]).ThenBy(curve=>curve))
            {
                if(!seen.Add(next))continue;
                chain.Add(next);
                if(Complete(target,upstream,reachable,chain,seen))return true;
                chain.RemoveAt(chain.Count-1);
                seen.Remove(next);
            }
            return false;
        }

        private IReadOnlyList<int> Links(int curve,bool upstream)
            =>upstream?curves[curve].Previous:curves[curve].Next;

        private SampledGeometry Sample(int index)
        {
            if(samples.TryGetValue(index,out var sampled))return sampled;
            var curve=curves[index];
            int intervals=Math.Clamp((int)Math.Ceiling(curve.StartTangent.Length()/3),4,256);
            return samples[index]=new UniformCurveGeometry(intervals,point=>curve.Position((float)point/intervals));
        }
    }
}
