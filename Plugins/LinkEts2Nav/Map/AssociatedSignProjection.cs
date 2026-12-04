using System.Numerics;
using LinkEts2Nav.Core;
using TruckLib.ScsMap;
using NativeMap = TruckLib.ScsMap.Map;

namespace LinkEts2Nav.Map;

/// <summary>Loads every cached competitor before projecting signs for the active components.</summary>
internal static class AssociatedSignProjection
{
    internal sealed record ResolvedSign(SignIdentity Id, string Model, LimitSign Sign);

    internal sealed class Window
    {
        private readonly GameDataManager data;
        private readonly NativeMap currentMap;
        private readonly HashSet<ulong> current;
        private readonly SignComponentAssociations associations;
        private readonly NativeMap? inputs;
        private readonly ResolvedSign[] placed;
        private readonly HashSet<ulong> competitors;
        private readonly IReadOnlyDictionary<ulong, PrefabPlayerProjection> access;

        internal Window(GameDataManager data, NativeMap currentMap, CancellationToken token)
        {
            this.data = data;
            this.currentMap = currentMap;
            associations = data.PrepareSignAssociations(token);
            current = currentMap.MapItems.Values.Where(item => item is Road or Prefab).Select(item => item.Uid).ToHashSet();
            var signs = current.SelectMany(associations.Signs).Distinct().Order().ToArray();
            placed = [];
            competitors = [];
            access = new Dictionary<ulong, PrefabPlayerProjection>();
            if (signs.Length == 0) return;

            var candidateIds = signs.SelectMany(associations.Components).ToHashSet();
            inputs = data.ReadSignInputs(candidateIds.Order(), signs, token);
            foreach (ulong uid in candidateIds)
                if (inputs.MapItems.GetValueOrDefault(uid) is not (Road or Prefab))
                    throw new NavigationContractException($"Sign association component {uid:X16} could not be resolved.");

            placed = ResolveSigns(data, inputs, signs, token);
            competitors = placed.SelectMany(sign => associations.Components(sign.Id)).ToHashSet();
            access = BuildPrefabAccess(data, inputs, competitors, token);
        }

        internal PrefabPlayerProjection? AccessFor(ulong uid) => access.GetValueOrDefault(uid);

        internal SpeedLimitData Build(IReadOnlyList<RouteEdge> localPaths, IReadOnlyList<LimitRegion> regions, CancellationToken token)
        {
            var paths = SupplementPrefabPaths(localPaths, token);
            var roadMap = inputs is null ? currentMap : new NativeMap();
            if (inputs is not null)
            {
                foreach (var road in inputs.MapItems.Values.OfType<Road>().Where(road => competitors.Contains(road.Uid)
                    || IsPrefabBoundary(road.Node) || IsPrefabBoundary(road.ForwardNode)))
                    roadMap.MapItems.Add(road.Uid, road);
                foreach (var road in currentMap.MapItems.Values.OfType<Road>())
                    roadMap.MapItems.TryAdd(road.Uid, road);
            }

            var limits = data.SpeedLimits.Build(roadMap, placed.Select(s => s.Sign), token, data.Map.NativeBase, regions, data);
            var signIds = placed.ToDictionary(s => s.Sign.Id, s => s.Id, StringComparer.Ordinal);
            return ProjectedSignBuilder.BuildAssociated(limits, paths, sign => associations.Components(signIds[sign.Id]), current, token);
        }

        private bool IsPrefabBoundary(INode node) => node is Node physical &&
            (physical.BackwardItem is Prefab back && competitors.Contains(back.Uid) ||
                physical.ForwardItem is Prefab forward && competitors.Contains(forward.Uid));

        private IEnumerable<RouteEdge> SupplementPrefabPaths(IReadOnlyList<RouteEdge> localPaths, CancellationToken token)
        {
            foreach (var path in localPaths) yield return path;
            if (inputs is null) yield break;

            var local = localPaths.Select(ProjectedSignBuilder.ComponentOf).ToHashSet();
            foreach (ulong uid in competitors.Order())
            {
                token.ThrowIfCancellationRequested();
                if (local.Contains(uid) || inputs.MapItems[uid] is not Prefab prefab) continue;
                var resource = SignAssociationMap.Resource(data, prefab)!;
                var original = data.GetPrefabNavigationDescription(prefab, resource)!;
                var projection = access[uid];
                foreach (var path in data.GetPrefabNavigation(prefab, resource, original, projection.Descriptor, projection.CacheKey).Passages.Values)
                    yield return path;
            }
        }
    }

    private static ResolvedSign[] ResolveSigns(GameDataManager data, NativeMap inputs,
        SignIdentity[] signs, CancellationToken token)
    {
        var mapSigns = LoadedMapItems.Enumerate(inputs.MapItems.Values).OfType<Sign>().ToDictionary(sign => sign.Uid);
        var prefabSigns = new Dictionary<ulong, PrefabSignLocator[]>();
        var result = new List<ResolvedSign>();
        foreach (var id in signs)
        {
            token.ThrowIfCancellationRequested();
            if (id.Locator < 0)
            {
                if (!mapSigns.TryGetValue(id.Uid, out var native) || native.Node is not Node)
                    throw new NavigationContractException($"Associated map sign {id} could not be resolved.");
                if (data.SpeedLimits.ReadSign(native) is {} sign) result.Add(new(id, native.Model.ToString(), sign));
                continue;
            }

            if (!prefabSigns.TryGetValue(id.Uid, out var locators))
            {
                if (inputs.MapItems.GetValueOrDefault(id.Uid) is not Prefab prefab)
                    throw new NavigationContractException($"Prefab instance for associated locator {id} could not be resolved.");
                prefabSigns.Add(id.Uid, locators = SignAssociationMap.ReadLocators(data, prefab).ToArray());
            }
            if (id.Locator >= locators.Length)
                throw new NavigationContractException($"Associated locator {id} is absent from its native PPD.");
            var locator = locators[id.Locator];
            if (data.SpeedLimits.ReadSign(locator) is {} limit) result.Add(new(id, locator.Model, limit));
        }

        return WithoutDuplicateLocators(result);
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
        var access = BuildPrefabAccess(data, inputs, components, token);
        foreach (ulong uid in components.Order())
            if (access.TryGetValue(uid, out var permissions) && inputs.MapItems[uid] is Prefab prefab)
                foreach (var path in PrefabPathGeometry.Build(prefab, permissions.Descriptor))
                    yield return path;
    }

    private static IReadOnlyDictionary<ulong, PrefabPlayerProjection> BuildPrefabAccess(GameDataManager data,
        NativeMap inputs, HashSet<ulong> components, CancellationToken token)
    {
        var sources = new List<PrefabPermissionSource>();
        var visited = new HashSet<ulong>();
        var pending = new Queue<Prefab>(components.Order().Select(uid => inputs.MapItems.GetValueOrDefault(uid)).OfType<Prefab>());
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
                if (reference is not null && inputs.MapItems.GetValueOrDefault(reference.Uid) is Prefab next)
                    pending.Enqueue(next);
        }
        return PrefabPlayerAccessWindow.Build(sources, data.SpeedLimits, token: token);
    }
}
