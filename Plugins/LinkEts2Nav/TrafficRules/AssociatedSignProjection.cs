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
        private readonly ComponentAssociationIndex associations;
        private readonly ResolvedSign[] placed;
        private readonly Dictionary<ulong, MapItem> geometryItems = [];
        private readonly IReadOnlyDictionary<ulong, PrefabPlayerProjection> access;

        internal IReadOnlyDictionary<ulong, MissingMapObjects> Pending { get; }
        internal Dictionary<ulong, MapObjectKey[]> CameraGeometryPending { get; } = [];

        internal Window(GameDataManager data, NativeMap currentMap, PublishedMapObjects objects,
            CancellationToken token)
        {
            this.data = data;
            this.currentMap = currentMap;
            this.objects = objects;
            associations = data.GetSignAssociations(token);
            current = currentMap.MapItems.Values.Where(item => item is Road or Prefab).Select(item => item.Uid).ToHashSet();

            var pending = new Dictionary<ulong, HashSet<MapObjectKey>>();
            var resolved = new List<ResolvedSign>();
            var components = new Dictionary<ulong, (MapItem? Item, HashSet<MapObjectKey> Missing)>();
            var readyPrefabs = new HashSet<ulong>();
            var cameraAssociations = data.PrepareCameraAssociations(token);
            foreach (ulong uid in current.Order())
            {
                var identities = associations.Signs(uid).ToArray();
                bool hasCamera = currentMap.MapItems[uid] is Prefab && cameraAssociations.Cameras(uid).Any();
                if (identities.Length == 0 && !hasCamera) continue;
                token.ThrowIfCancellationRequested();
                var missing = new HashSet<MapObjectKey>();
                var component = Component(uid);
                missing.UnionWith(component.Missing);
                if (component.Item is Prefab) CollectPrefabDependencies(uid, missing, Component, token);
                if (hasCamera && missing.Count != 0) CameraGeometryPending.Add(uid, missing.ToArray());
                if (missing.Count == 0 && component.Item is Prefab) readyPrefabs.Add(uid);
                var signs = identities.Select(id => ResolveSign(id, missing)).OfType<ResolvedSign>().ToArray();
                if (identities.Length > 0 && missing.Count != 0) pending.Add(uid, missing);
                else resolved.AddRange(signs);
            }

            Pending = pending.ToDictionary(pair => pair.Key, pair => new MissingMapObjects(pair.Value,
                $"Sign projection for component {pair.Key:X16} needs published native objects."));
            placed = resolved.ToArray();
            foreach (var (uid, component) in components)
                if (component.Item is { } item) geometryItems.Add(uid, item);
            access = BuildPrefabAccess(data, geometryItems, readyPrefabs, token);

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

        internal RoadTrafficRuleData Build(IReadOnlyList<RouteEdge> localPaths, IReadOnlyList<LimitRegion> regions, CancellationToken token)
        {
            var geometries = new Dictionary<ulong, (SignOwnershipGeometry Geometry, Func<Vector3, bool> WithinRadius)>();
            var references = new Dictionary<SignIdentity, SignReference>();
            foreach (var sign in placed)
            {
                token.ThrowIfCancellationRequested();
                ulong uid = associations.Components(sign.Id).Single();
                if (!geometries.TryGetValue(uid, out var component))
                {
                    component = BuildGeometry(geometryItems[uid]);
                    geometries.Add(uid, component);
                }
                var position = new SignPosition(sign.Id, sign.Sign.Position, sign.Sign.Direction);
                var reference = component.Geometry.Reference(position);
                if (reference is null || !component.WithinRadius(position.Position))
                    throw new AssociationGeometryMismatch(false,
                        $"Sign cache and projection disagree for sign {sign.Id}, component {uid:X16}.");
                references.Add(sign.Id, reference.Value);
            }

            var active = WithoutDuplicateLocators(placed.Where(sign => sign.Sign.Action.Relevant).ToArray());
            var roadMap = new NativeMap();
            foreach (var road in geometryItems.Values.OfType<Road>())
                roadMap.MapItems.TryAdd(road.Uid, road);
            foreach (var road in currentMap.MapItems.Values.OfType<Road>())
                roadMap.MapItems.TryAdd(road.Uid, road);
            foreach (var prefab in currentMap.MapItems.Values.OfType<Prefab>())
            foreach (var node in prefab.Nodes.OfType<Node>())
            foreach (var reference in new[] { node.BackwardItem, node.ForwardItem })
                if (reference is not null && objects.Item(reference.Uid) is Road &&
                    objects.Component(reference.Uid, []) is Road adjacent)
                    roadMap.MapItems.TryAdd(adjacent.Uid, adjacent);

            var limits = data.TrafficDefinitions.Build(roadMap, active.Select(s => s.Sign), token, data.Map.NativeBase, regions, data);
            var owned = active.Select(sign => (Sign: sign.Sign, Owner: associations.Components(sign.Id).Single(), Reference: references[sign.Id]))
                .Where(binding => geometryItems[binding.Owner] is not Road road ||
                    data.TrafficDefinitions.RoadPlayerAccess(road, binding.Reference.Forward) != false)
                .ToLookup(binding => binding.Owner, binding => (binding.Sign, binding.Reference));
            var ready = current.Where(uid => !Pending.ContainsKey(uid)).ToHashSet();
            return ProjectedSignBuilder.BuildOwned(limits, localPaths, owned, ready, token);
        }

        private (SignOwnershipGeometry Geometry, Func<Vector3, bool> WithinRadius) BuildGeometry(MapItem item)
        {
            if (item is Road road && data.GetRoadNavigation(road) is { } navigation)
            {
                var geometry = SignOwnershipGeometry.Road(navigation);
                return (geometry, geometry.WithinRoadRadius);
            }
            if (item is Prefab prefab &&
                data.GetPrefabNavigationDescription(prefab, SignAssociationMap.Resource(data, prefab)) is { } descriptor)
            {
                var geometry = data.BuildSignOwnership(prefab, descriptor);
                var shape = SignAssociationMap.PrefabShape(prefab, descriptor, () => geometry);
                return (geometry, shape.WithinRadius);
            }
            throw new AssociationGeometryMismatch(false, $"Associated component {item.Uid:X16} has no navigation geometry.");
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
                if (node is null) return null;
                var sign = data.TrafficDefinitions.ReadSign(native, node) ?? new(id.ToString(), node.Position,
                    Vector3.Transform(-Vector3.UnitZ, node.Rotation), native.FollowRoadDir, new());
                return new(id, native.Model.ToString(), sign);
            }
            if (id.Locator >= 0 && source is Prefab)
            {
                if (objects.Component(id.Uid, missing) is not Prefab prefab) return null;
                var locator = data.FindPrefabSignLocator(prefab, id.Locator) ?? throw new AssociationGeometryMismatch(false,
                    $"Cached sign locator {id} is absent from its native PPD.");
                var sign = data.TrafficDefinitions.ReadSign(locator) ??
                    new(id.ToString(), locator.Position, locator.Direction, false, new());
                return new(id, locator.Model, sign);
            }
            throw new AssociationGeometryMismatch(false, $"Associated sign {id} has source type {source.ItemType}.");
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

    internal static IReadOnlyDictionary<ulong, PrefabPlayerProjection> BuildPrefabAccess(GameDataManager data,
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
        return PrefabPlayerAccessWindow.Build(sources, data.TrafficDefinitions.RoadLanePlayerAccess,
            data.TrafficDefinitions.RoadPlayerAccess, data.TrafficDefinitions.RulePlayerAccess,
            uid => connections.GetValueOrDefault(uid) ?? [], token: token);
    }
}
