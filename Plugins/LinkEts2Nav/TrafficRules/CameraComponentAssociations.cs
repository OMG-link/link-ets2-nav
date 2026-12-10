using LinkEts2Nav.Core;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Map;

internal sealed class CameraComponentAssociations(ComponentAssociationIndex pairs)
{
    // Update with any change that affects the persisted camera/component pairs.
    internal const int BuildVersion = 2;
    internal int Count => pairs.Pairs.Count;
    internal IEnumerable<CameraIdentity> Cameras(ulong component) =>
        pairs.Signs(component).Select(id => new CameraIdentity(id.Uid, id.Locator));
    internal bool ContainsSource(ulong uid) => sources.Contains(uid);
    private readonly HashSet<ulong> sources = pairs.Pairs.Select(pair => pair.Sign.Uid).ToHashSet();

    internal static SignComponentPair[] Build(GameDataManager data, SignAssociationMap input,
        SignComponentGrid grid, CancellationToken token, Action<string>? report = null,
        Action<CameraIdentity, CameraObservation, MapItem, CameraLaneCatalog>? inspect = null)
    {
        var pairs = new List<SignComponentPair>();
        var raw = input.Native;
        var lanes = new CameraLaneCatalog(data, uid => raw.MapItems.GetValueOrDefault(uid),
            uid => raw.Nodes.TryGetValue(uid, out var node) ? node as Node : null);
        int cameras = 0;
        foreach (var item in LoadedMapItems.Enumerate(raw.MapItems.Values).Where(CameraSource.IsSource).OfType<SingleNodeItem>())
        {
            token.ThrowIfCancellationRequested();
            if (item.Node is not Node node)
                throw new NavigationContractException($"Camera source {item.Uid:X16} needs physical node {item.Node.Uid:X16}.");
            foreach (var camera in CameraSource.Read(data, item, node))
            {
                if (camera.TriggerDistanceMeters <= 0) continue;
                cameras++;
                var identity = new CameraIdentity(item.Uid, int.Parse(camera.LocatorName, System.Globalization.CultureInfo.InvariantCulture));
                foreach (ulong uid in grid.SphereCandidates(camera.MonitoredPosition, camera.TriggerDistanceMeters))
                {
                    if (!lanes.Lanes(uid).Any(lane => CameraCoverage.FirstEntry(camera, lane, lanes.Incoming) is not null)) continue;
                    pairs.Add(new(new(identity.Source, identity.Locator), uid));
                    inspect?.Invoke(identity, camera, raw.MapItems[uid], lanes);
                }
            }
        }
        report?.Invoke($"Camera association match: {cameras} probes, {pairs.Count} pairs.");
        return pairs.ToArray();
    }
}

internal sealed class CameraLaneCatalog(GameDataManager data, Func<ulong, MapItem?> component, Func<ulong, Node?> node,
    IReadOnlyDictionary<ulong, RouteEdge[]>? permittedPrefabs = null, Action<ulong>? missing = null, bool includeAll = true, bool materialize = true)
{
    private readonly Dictionary<ulong, LaneGeometrySample[]> cache = [];

    internal IReadOnlyList<LaneGeometrySample> Lanes(ulong uid)
    {
        if (cache.TryGetValue(uid, out var lanes)) return lanes;
        lanes = component(uid) switch
        {
            Road road => LaneGeometry.RoadLanes(data, road, materialize).Where(lane => includeAll || lane.PlayerAllowed).ToArray(),
            Prefab prefab => LaneGeometry.PrefabLanes(PrefabPaths(prefab)).ToArray(),
            _ => []
        };
        cache.Add(uid, lanes);
        return lanes;
    }

    private IEnumerable<RouteEdge> PrefabPaths(Prefab prefab)
    {
        if (permittedPrefabs?.TryGetValue(prefab.Uid, out var paths) == true) return paths;
        if (!includeAll) return [];
        var source = SignAssociationMap.Resource(data, prefab);
        var ppd = data.GetPrefabNavigationDescription(prefab, source);
        return ppd is null ? [] : PrefabPathGeometry.BuildPrefabPassages(prefab, ppd);
    }

    internal IEnumerable<LaneGeometrySample> Incoming(LaneGeometrySample outgoing)
    {
        ulong start = outgoing.Passage.StartNodeUid;
        var endpoint = node(start);
        if (endpoint is null) yield break;
        foreach (var adjacent in new[] { endpoint.BackwardItem, endpoint.ForwardItem })
        {
            if (adjacent is null || adjacent.Uid == 0) continue;
            var item = component(adjacent.Uid);
            if (item is null) { missing?.Invoke(adjacent.Uid); continue; }
            if (item is not (Road or Prefab)) continue;
            foreach (var lane in Lanes(adjacent.Uid))
                if (lane.Passage.EndNodeUid == start) yield return lane;
        }
    }
}
