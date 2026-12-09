using LinkEts2Nav.Core;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Map;

/// <summary>Native lookups captured together after a GDM publication.</summary>
internal sealed class PublishedMapObjects(Func<ulong, MapItem?> item, Func<ulong, INode?> node, IReadOnlySet<ulong> discarded)
{
    internal MapItem? Item(ulong uid) => item(uid);
    internal Node? Node(ulong uid) => node(uid) as Node;
    internal bool KnowsItem(ulong uid) => Item(uid) is not null || discarded.Contains(uid);

    internal MapItem? Component(ulong uid, HashSet<MapObjectKey> missing)
    {
        var native = Item(uid);
        if (native is null)
        {
            if (KnowsItem(uid))
                throw new NavigationContractException($"Associated component {uid:X16} was discarded by the map reader.");
            missing.Add(new(MapObjectKind.PublishedItem, uid));
            return null;
        }
        if (native is not (Road or Prefab))
            throw new NavigationContractException($"Associated component {uid:X16} has type {native.ItemType}.");

        var endpoints = HostMapView.NodesOf(native).ToArray();
        if (endpoints.All(endpoint => endpoint is Node)) return native;
        var resolved = endpoints.Select(endpoint => ResolveNode(endpoint, missing)).ToArray();
        if (resolved.Any(endpoint => endpoint is null)) return null;

        // Published native references remain immutable. Bind a projection input
        // only when the item and its physical endpoints arrived separately.
        return native.WithPublishedNodes(resolved.OfType<INode>().DistinctBy(endpoint => endpoint.Uid)
            .ToDictionary(endpoint => endpoint.Uid));
    }

    internal Node? ResolveNode(INode reference, HashSet<MapObjectKey> missing)
    {
        if (reference is Node physical) return physical;
        if (Node(reference.Uid) is {} published) return published;
        missing.Add(new(MapObjectKind.PublishedNode, reference.Uid));
        return null;
    }
}
