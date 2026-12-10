using System.Numerics;
using LinkEts2Nav.Core;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Map;

internal readonly record struct CameraActionPoint(Vector3 Position, double Along, int Segment, double Fraction)
{
    internal static CameraActionPoint AtEntry(CameraCrossing entry)
        => new(entry.Position, entry.Along, entry.Segment, entry.Fraction);
}

internal sealed record CameraPassageEvent(CameraObservation Camera, CameraCrossing Entry, CameraActionPoint ActionPoint);

internal sealed record CameraPassageProjection(RouteEdge Reference, IReadOnlyList<CameraPassageEvent> Events);

internal sealed class CameraProjectionIndex
{
    private readonly Dictionary<LimitEdgeKey, CameraPassageProjection> passages = [];
    internal Dictionary<ulong, MissingMapObjects> Pending { get; } = [];
    internal Dictionary<string, CameraObservation> Observations { get; } = new(StringComparer.Ordinal);

    internal CameraPassageProjection? For(RouteEdge edge) => passages.GetValueOrDefault(LimitEdgeKey.Of(edge));
    internal void Add(CameraPassageProjection passage) => passages.Add(LimitEdgeKey.Of(passage.Reference), passage);

    internal static CameraProjectionIndex Build(GameDataManager data, TruckLib.ScsMap.Map window, PublishedMapObjects objects,
        IReadOnlyList<RouteEdge> prefabPaths, IReadOnlyDictionary<ulong, MapObjectKey[]> prefabDependencies, CancellationToken token)
    {
        var index = new CameraProjectionIndex();
        var associated = data.PrepareCameraAssociations(token);
        var permitted = prefabPaths.GroupBy(ProjectedSignBuilder.ComponentOf).ToDictionary(group => group.Key, group => group.ToArray());
        var currentSources = new Dictionary<ulong, CameraObservation[]>();

        foreach (var owner in window.MapItems.Values.Where(item => item is Road or Prefab))
        {
            token.ThrowIfCancellationRequested();
            var missing = new HashSet<MapObjectKey>();
            var identities = associated.Cameras(owner.Uid).ToArray();
            if (prefabDependencies.TryGetValue(owner.Uid, out var dependencies)) missing.UnionWith(dependencies);
            var item = objects.Component(owner.Uid, missing);
            var cameras = new List<CameraObservation>();
            foreach (var identity in identities)
            {
                if (objects.Item(identity.Source) is not { } source)
                {
                    if (objects.KnowsItem(identity.Source))
                        throw new NavigationContractException($"Camera source {identity} was discarded by the map reader.");
                    missing.Add(new(MapObjectKind.PublishedItem, identity.Source));
                    continue;
                }
                if (source is not SingleNodeItem placed || !CameraSource.IsSource(placed))
                    throw new AssociationGeometryMismatch(true, $"Invalid source type for camera {identity}.");
                if (objects.ResolveNode(placed.Node, missing) is not { } node) continue;
                if (!currentSources.TryGetValue(placed.Uid, out var candidates))
                    currentSources.Add(placed.Uid, candidates = CameraSource.Read(data, placed, node).ToArray());
                var camera = candidates.SingleOrDefault(candidate => candidate.Id == identity.ToString());
                cameras.Add(camera ?? throw new AssociationGeometryMismatch(true, $"Cached camera locator {identity} is absent."));
            }

            if (missing.Count != 0 || item is null)
            {
                if (identities.Length > 0) AddPending();
                continue;
            }

            var raw = new CameraLaneCatalog(data, uid =>
                uid == owner.Uid ? item : objects.Item(uid) is Road or Prefab ? objects.Component(uid, missing) : objects.Item(uid),
                uid => objects.Node(uid), missing: uid =>
                {
                    if (!objects.KnowsItem(uid)) missing.Add(new(MapObjectKind.PublishedItem, uid));
                }, materialize: cameras.Count != 0);
            LaneGeometrySample[] lanes = item switch
            {
                Road road => raw.Lanes(road.Uid).Where(lane => lane.PlayerAllowed).ToArray(),
                Prefab prefab => LaneGeometry.PrefabLanes(permitted.GetValueOrDefault(prefab.Uid) ?? []).ToArray(),
                _ => []
            };
            foreach (var camera in cameras)
                if (raw.Lanes(owner.Uid).Select(lane => CameraCoverage.FirstEntry(camera, lane, raw.Incoming))
                    .Count(entry => entry.HasValue) == 0 &&
                    missing.Count == 0)
                    throw new AssociationGeometryMismatch(true, $"Camera cache and window disagree for {camera.Id}, component {owner.Uid:X16}.");
            var prepared = lanes.GroupBy(lane => LimitEdgeKey.Of(lane.Passage))
                .Select(group => BuildPassage(group.ToArray(), cameras, raw.Incoming)).ToArray();
            if (missing.Count != 0) { AddPending(); continue; }
            foreach (var passage in prepared) index.Add(passage);
            foreach (var camera in cameras) index.Observations.TryAdd(camera.Id, camera);

            void AddPending() => index.Pending.Add(owner.Uid, new MissingMapObjects(missing.ToArray(),
                $"Camera projection for component {owner.Uid:X16} needs published native objects."));
        }
        return index;
    }

    internal static CameraPassageProjection BuildPassage(LaneGeometrySample[] lanes, IReadOnlyList<CameraObservation> cameras,
        Func<LaneGeometrySample, IEnumerable<LaneGeometrySample>>? predecessors = null)
    {
        bool prefab = lanes[0].Passage.Id.StartsWith("prefab:", StringComparison.Ordinal);
        var reference = prefab ? lanes.MinBy(lane => lane.Length)! : lanes[0];
        var passage = reference.Passage;
        var geometry = ReferenceEquals(passage.Points, reference.ReferencePoints) &&
            passage.SegmentStarts.SequenceEqual(reference.Breaks) && passage.ObservedLane is null
            ? passage : passage with { Points = reference.ReferencePoints, SegmentStarts = reference.Breaks, ObservedLane = null };
        if (cameras.Count == 0) return new(geometry, []);
        var samples = lanes.ToDictionary(lane => lane, lane => lane with { Points = SampledGeometry.Expand(lane.Points) },
            (IEqualityComparer<LaneGeometrySample>)ReferenceEqualityComparer.Instance);
        var sampledReference = geometry with { Points = samples[reference].Points };
        var events = new List<CameraPassageEvent>();
        foreach (var camera in cameras.DistinctBy(camera => camera.Id))
        {
            CameraCrossing? referenceEntry = null;
            CameraCrossing? shortestEntry = null;
            double shortestLength = double.PositiveInfinity;
            foreach (var lane in lanes)
            {
                if (CameraCoverage.FirstEntry(camera, samples[lane], _ => predecessors?.Invoke(lane) ?? []) is not { } entry) continue;
                if (ReferenceEquals(lane, reference))
                {
                    referenceEntry = entry;
                    continue;
                }
                double length = lane.Length;
                if (length >= shortestLength) continue;
                shortestLength = length;
                shortestEntry = entry;
            }

            if (referenceEntry is { } hit)
            {
                events.Add(new(camera, hit, CameraActionPoint.AtEntry(hit)));
                continue;
            }
            if (shortestEntry is not { } otherEntry) continue;
            if (RouteGeometry.ProjectOnEdge(sampledReference, otherEntry.Position) is not { } point)
                throw new NavigationContractException($"Camera {camera.Id}: passage {geometry.Id} has no reference segment.");
            var position = Vector3.Lerp(sampledReference.Points[point.Segment], sampledReference.Points[point.Segment + 1], (float)point.Fraction);
            events.Add(new(camera, otherEntry, new(position, point.Along, point.Segment, point.Fraction)));
        }
        return new(geometry, events.OrderBy(entry => entry.ActionPoint.Along)
            .ThenBy(entry => entry.Camera.Id, StringComparer.Ordinal).ToArray());
    }
}
