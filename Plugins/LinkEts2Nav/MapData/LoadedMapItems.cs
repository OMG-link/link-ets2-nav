using TruckLib.ScsMap;

namespace LinkEts2Nav.Map;

/// <summary>Read-only traversal of already loaded items; compound children already have world-space nodes.</summary>
public static class LoadedMapItems
{
    /// <summary>Top-level items win duplicate UIDs. Every physical item is returned at most once.</summary>
    public static IEnumerable<MapItem> Enumerate(IEnumerable<MapItem> source)
    {
        var roots=source.ToArray();var seen=new HashSet<ulong>();var pending=new Stack<Compound>();
        foreach(var item in roots)
            if(seen.Add(item.Uid))
            {
                yield return item;
                if(item is Compound compound)pending.Push(compound);
            }
        while(pending.TryPop(out var parent))
            foreach(var item in parent.MapItems.Values)
                if(seen.Add(item.Uid))
                {
                    yield return item;
                    if(item is Compound compound)pending.Push(compound);
                }
    }

    public static bool RetainSupplementSigns(Compound compound)
        => RetainSupplementSources(compound, _ => false);

    /// <summary>
    /// Prunes a newly deserialized supplement container before publication. Never call on host-owned items.
    /// Child nodes retain their original owner, position, rotation and item references.
    /// </summary>
    public static bool RetainSupplementSources(Compound compound, Func<Model, bool>? keepHookedModel = null, bool keepGates = false)
    {
        var visited=new HashSet<Compound>(ReferenceEqualityComparer.Instance);
        bool Trim(Compound current)
        {
            if(!visited.Add(current))throw new InvalidDataException($"Compound {current.Uid:X16}: repeated object reference in the supplement hierarchy.");
            foreach(var item in current.MapItems.Values.ToArray())
            {
                bool keep=item is Sign||keepGates&&item is Gate||item is Model { ModelHookups: true } model && (keepHookedModel?.Invoke(model) ?? true)||item is Compound nested&&Trim(nested);
                if(!keep)current.MapItems.Remove(item.Uid);
            }
            var nodes=current.MapItems.Values.OfType<SingleNodeItem>().Select(i=>i.Node.Uid).ToHashSet();
            if(keepGates)nodes.UnionWith(current.MapItems.Values.OfType<Gate>().SelectMany(gate=>gate.ActivationPoints.Select(point=>point.Node.Uid)));
            foreach(ulong uid in current.Nodes.Keys.Where(uid=>!nodes.Contains(uid)).ToArray())current.Nodes.Remove(uid);
            if(current.MapItems.Count==0)return false;
            current.MapItems.TrimExcess();
            current.Nodes.TrimExcess();
            return true;
        }
        return Trim(compound);
    }
}
