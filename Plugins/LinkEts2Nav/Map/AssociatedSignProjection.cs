using System.Numerics;
using LinkEts2Nav.Core;
using TruckLib.ScsMap;
using NativeMap = TruckLib.ScsMap.Map;

namespace LinkEts2Nav.Map;

/// <summary>Projects signs after all required native objects have been published.</summary>
internal static class AssociatedSignProjection
{
    internal sealed record ResolvedSign(SignIdentity Id, string Model, LimitSign Sign);

    internal sealed class Window
    {
        private readonly GameDataManager data;
        private readonly NativeMap currentMap;
        private readonly PublishedMapObjects objects;
        private readonly HashSet<ulong> current;
        private readonly SignComponentAssociations associations;
        private readonly ResolvedSign[] placed;
        private readonly HashSet<ulong> competitors;
        private readonly Dictionary<ulong, MapItem> geometryItems = [];
        private readonly IReadOnlyDictionary<ulong, PrefabPlayerProjection> access;

        internal IReadOnlyDictionary<ulong, MissingMapObjects> Pending { get; }

        internal Window(GameDataManager data, NativeMap currentMap, PublishedMapObjects objects,
            CancellationToken token)
        {
            this.data = data;
            this.currentMap = currentMap;
            this.objects = objects;
            associations = data.PrepareSignAssociations(token);
            current = currentMap.MapItems.Values.Where(item => item is Road or Prefab).Select(item => item.Uid).ToHashSet();

            var pending = new Dictionary<ulong, HashSet<MapObjectKey>>();
            var resolved = new List<ResolvedSign>();
            var components = new Dictionary<ulong, (MapItem? Item, HashSet<MapObjectKey> Missing)>();
            foreach (var id in current.SelectMany(associations.Signs).Distinct().Order())
            {
                token.ThrowIfCancellationRequested();
                var missing = new HashSet<MapObjectKey>();
                var candidates = associations.Components(id);
                var sign = ResolveSign(id, missing);
                foreach (ulong uid in candidates)
                {
                    var component = Component(uid);
                    missing.UnionWith(component.Missing);
                    if (sign is not null && component.Item is Prefab)
                        CollectPrefabDependencies(uid, missing, Component, token);
                }

                if (missing.Count > 0)
                {
                    foreach (ulong uid in candidates.Where(current.Contains))
                    {
                        if (!pending.TryGetValue(uid, out var keys)) pending[uid] = keys = [];
                        keys.UnionWith(missing);
                    }
                }
                else if (sign is not null) resolved.Add(sign);
            }

            Pending = pending.ToDictionary(pair => pair.Key, pair => new MissingMapObjects(pair.Value,
                $"Sign projection for component {pair.Key:X16} needs published native objects."));
            placed = WithoutDuplicateLocators(resolved);
            competitors = placed.SelectMany(sign => associations.Components(sign.Id)).ToHashSet();
            foreach (var (uid, component) in components)
                if (component.Item is { } item) geometryItems.Add(uid, item);
            access = BuildPrefabAccess(data, geometryItems, competitors, token);

            (MapItem? Item, HashSet<MapObjectKey> Missing) Component(ulong uid)
            {
                if (components.TryGetValue(uid, out var existing)) return existing;
                var missing = new HashSet<MapObjectKey>();
                var value = (objects.Component(uid, missing), missing);
                components.Add(uid, value);
                return value;
            }
        }

        internal PrefabPlayerProjection? AccessFor(ulong uid) => access.GetValueOrDefault(uid);

        internal SpeedLimitData Build(IReadOnlyList<RouteEdge> localPaths, IReadOnlyList<LimitRegion> regions, CancellationToken token)
        {
            var paths = SupplementPrefabPaths(localPaths, token);
            var roadMap = new NativeMap();
            foreach (var road in geometryItems.Values.OfType<Road>().Where(road => competitors.Contains(road.Uid)
                || IsPrefabBoundary(road.Node) || IsPrefabBoundary(road.ForwardNode)))
                roadMap.MapItems.Add(road.Uid, road);
            foreach (var road in currentMap.MapItems.Values.OfType<Road>())
                roadMap.MapItems.TryAdd(road.Uid, road);

            var limits = data.SpeedLimits.Build(roadMap, placed.Select(s => s.Sign), token, data.Map.NativeBase, regions, data);
            var signIds = placed.ToDictionary(s => s.Sign.Id, s => s.Id, StringComparer.Ordinal);
            var ready = current.Where(uid => !Pending.ContainsKey(uid)).ToHashSet();
            return ProjectedSignBuilder.BuildAssociated(limits, paths, sign => associations.Components(signIds[sign.Id]), ready, token);
        }

        private bool IsPrefabBoundary(INode node) => node is Node physical &&
            (physical.BackwardItem is { } back && access.ContainsKey(back.Uid) && competitors.Contains(back.Uid) ||
                physical.ForwardItem is { } forward && access.ContainsKey(forward.Uid) && competitors.Contains(forward.Uid));

        private IEnumerable<RouteEdge> SupplementPrefabPaths(IReadOnlyList<RouteEdge> localPaths, CancellationToken token)
        {
            foreach (var path in localPaths) yield return path;
            var local = localPaths.Select(ProjectedSignBuilder.ComponentOf).ToHashSet();
            foreach (ulong uid in competitors.Order())
            {
                token.ThrowIfCancellationRequested();
                if (local.Contains(uid) || geometryItems[uid] is not Prefab prefab) continue;
                var resource = SignAssociationMap.Resource(data, prefab)!;
                var original = data.GetPrefabNavigationDescription(prefab, resource)!;
                var projection = access[uid];
                foreach (var path in data.GetPrefabNavigation(prefab, resource, original, projection.Descriptor, projection.CacheKey).Passages.Values)
                    yield return path;
            }
        }

        private ResolvedSign? ResolveSign(SignIdentity id, HashSet<MapObjectKey> missing)
        {
            if (objects.Item(id.Uid) is not {} source)
            {
                if (objects.KnowsItem(id.Uid))
                    throw new NavigationContractException($"Associated sign source {id} was discarded by the map reader.");
                missing.Add(new(MapObjectKind.PublishedItem, id.Uid));
                return null;
            }
            if (id.Locator < 0 && source is Sign native)
            {
                var node = objects.ResolveNode(native.Node, missing);
                return node is not null && data.SpeedLimits.ReadSign(native, node) is {} sign
                    ? new(id, native.Model.ToString(), sign) : null;
            }
            if (id.Locator >= 0 && source is Prefab)
            {
                if (objects.Component(id.Uid, missing) is not Prefab prefab) return null;
                var locator = data.GetPrefabSignLocator(prefab, id.Locator);
                return data.SpeedLimits.ReadSign(locator) is {} sign ? new(id, locator.Model, sign) : null;
            }
            throw new NavigationContractException($"Associated sign {id} has source type {source.ItemType}.");
        }

        private void CollectPrefabDependencies(ulong uid, HashSet<MapObjectKey> missing,
            Func<ulong, (MapItem? Item, HashSet<MapObjectKey> Missing)> component, CancellationToken token)
        {
            var seen = new HashSet<ulong>();
            var pending = new Queue<ulong>();
            pending.Enqueue(uid);
            while (pending.TryDequeue(out ulong owner))
            {
                token.ThrowIfCancellationRequested();
                if (!seen.Add(owner)) continue;
                var resolved = component(owner);
                missing.UnionWith(resolved.Missing);
                if (resolved.Item is not Prefab prefab) continue;
                foreach (var node in prefab.Nodes.OfType<Node>())
                foreach (var reference in new[] { node.BackwardItem, node.ForwardItem })
                {
                    if (reference is null || reference.Uid == 0 || reference.Uid == owner) continue;
                    if (objects.Item(reference.Uid) is Road or Prefab)
                        pending.Enqueue(reference.Uid);
                    else if (!objects.KnowsItem(reference.Uid))
                        missing.Add(new(MapObjectKind.PublishedItem, reference.Uid));
                }
            }
        }
    }

    internal static ResolvedSign[] WithoutDuplicateLocators(IReadOnlyList<ResolvedSign> result)
    {
        // An identical placement, model and application rule can establish one physical
        // sign across the two sources. Keep native map identity and any city name.
        var duplicates = new HashSet<SignIdentity>();
        foreach (var group in result.GroupBy(s => (s.Model, s.Sign.Position, s.Sign.Action)))
        {
            var matches = group.Take(3).ToArray();
            if (matches.Length != 2 || (matches[0].Id.Locator < 0) == (matches[1].Id.Locator < 0)) continue;
            var mapSign = matches.Single(s => s.Id.Locator < 0);
            var locator = matches.Single(s => s.Id.Locator >= 0);
            if (!mapSign.Sign.FollowRoad && !mapSign.Sign.TemplateOverride
                && Vector3.Dot(Vector3.Normalize(mapSign.Sign.Direction), Vector3.Normalize(locator.Sign.Direction)) > 0.999999f)
                duplicates.Add(locator.Id);
        }
        return result.Where(s => !duplicates.Contains(s.Id)).ToArray();
    }

    internal static IEnumerable<RouteEdge> BuildPrefabPaths(GameDataManager data, NativeMap inputs,
        HashSet<ulong> components, CancellationToken token)
    {
        var access = BuildPrefabAccess(data, inputs.MapItems, components, token);
        foreach (ulong uid in components.Order())
            if (access.TryGetValue(uid, out var permissions) && inputs.MapItems[uid] is Prefab prefab)
                foreach (var path in PrefabPathGeometry.Build(prefab, permissions.Descriptor))
                    yield return path;
    }

    private static IReadOnlyDictionary<ulong, PrefabPlayerProjection> BuildPrefabAccess(GameDataManager data,
        IReadOnlyDictionary<ulong, MapItem> inputs, HashSet<ulong> components, CancellationToken token)
    {
        var sources = new List<PrefabPermissionSource>();
        var visited = new HashSet<ulong>();
        var pending = new Queue<Prefab>(components.Order().Select(uid => inputs.GetValueOrDefault(uid)).OfType<Prefab>());
        while (pending.TryDequeue(out var prefab))
        {
            token.ThrowIfCancellationRequested();
            if (!visited.Add(prefab.Uid)) continue;
            var resource = SignAssociationMap.Resource(data, prefab);
            if (data.GetPrefabNavigationDescription(prefab, resource) is not {} descriptor)
                throw new NavigationContractException($"Prefab {prefab.Uid:X16} has no PPD for sign projection.");
            sources.Add(new(prefab, descriptor));
            foreach (var endpoint in prefab.Nodes.OfType<Node>())
            foreach (var reference in new[] { endpoint.BackwardItem, endpoint.ForwardItem })
                if (reference is not null && inputs.GetValueOrDefault(reference.Uid) is Prefab next)
                    pending.Enqueue(next);
        }
        var connections = sources.SelectMany(source => source.Prefab.Nodes).OfType<Node>().DistinctBy(node => node.Uid)
            .ToDictionary(node => node.Uid, node => new[] { node.BackwardItem, node.ForwardItem }
                .Where(item => item is not null).Select(item => inputs.GetValueOrDefault(item.Uid))
                .OfType<MapItem>().DistinctBy(item => item.Uid).ToArray());
        return PrefabPlayerAccessWindow.Build(sources, data.SpeedLimits.RoadLanePlayerAccess,
            data.SpeedLimits.RoadPlayerAccess, data.SpeedLimits.RulePlayerAccess,
            uid => connections.GetValueOrDefault(uid) ?? [], token: token);
    }
}
