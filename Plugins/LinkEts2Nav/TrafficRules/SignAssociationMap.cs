using System.Diagnostics;
using System.Numerics;
using LinkEts2Nav.Core;
using TruckLib.ScsMap;
using NativeMap = TruckLib.ScsMap.Map;

namespace LinkEts2Nav.Map;

internal readonly record struct PrefabSignLocator(SignIdentity Id, Vector3 Position, Vector3 Direction, string Model);

/// <summary>Physical sign placements and unfiltered reference geometry from the mounted native map.</summary>
internal sealed class SignAssociationMap(GameDataManager data, NativeMap map)
{
    internal NativeMap Native => map;

    internal static SignAssociationMap Read(GameDataManager data, CancellationToken token, bool retainCameraSources = false, bool retainBorderSources = false)
    {
        using var evidence = data.TrackNativeSectorReads("associationIndex");
        var map = new InputMap(evidence, token, model => retainCameraSources && CameraSource.HasLocators(data, model), retainBorderSources);
        var files = data.SequentialMapReads();
        if (!files.FileExists(data.MapPath) && !files.DirectoryExists(data.MapPath))
            throw new FileNotFoundException($"The mounted map {data.MapPath} is missing.", data.MapPath);
        try { map.Read(data.MapPath, files); }
        finally { evidence.End(); }
        token.ThrowIfCancellationRequested();
        if (evidence.Failures.Count != 0) throw new MapSectorReadException(evidence.Failures);
        map.MapItems.TrimExcess();
        return new(data, map);
    }

    internal SignComponentPair[] Build(Lazy<SignComponentGrid> grid, CancellationToken token, Action<string> report)
    {
        var signs = ReadSignPositions(token);
        var index = grid.Value;
        var clock = Stopwatch.StartNew();
        var pairs = index.Match(signs, token);
        report($"Sign association match: {signs.Length} placements, {pairs.Length} pairs in {clock.Elapsed.TotalSeconds:F3}s.");
        return pairs;
    }

    internal SignPosition[] ReadSignPositions(CancellationToken token)
    {
        var positions = new List<SignPosition>();
        foreach (var item in LoadedMapItems.Enumerate(map.MapItems.Values))
        {
            token.ThrowIfCancellationRequested();
            switch (item)
            {
                case Sign sign:
                    RequireNode(sign, sign.Node);
                    positions.Add(new(new(sign.Uid), sign.Node.Position, Vector3.Transform(-Vector3.UnitZ, sign.Node.Rotation)));
                    break;
                case Prefab prefab:
                    foreach (var locator in ReadLocators(data, prefab))
                        positions.Add(new(locator.Id, locator.Position, locator.Direction));
                    break;
            }
        }
        return positions.ToArray();
    }

    internal IEnumerable<SignComponentShape> ReadComponentShapes(CancellationToken token)
    {
        foreach (var item in map.MapItems.Values)
        {
            token.ThrowIfCancellationRequested();
            switch (item)
            {
                case Road road:
                    RequireNode(road, road.Node);
                    RequireNode(road, road.ForwardNode);
                    var navigation = data.GetRoadNavigation(road)!;
                    var geometry = SignOwnershipGeometry.Road(navigation);
                    yield return new(road.Uid, geometry.Lines.DistinctBy(line => line.Forward).SelectMany(line => new[] { line.Left!, line.Right! }),
                        () => geometry, geometry.WithinRoadRadius);
                    break;
                case Prefab prefab:
                    string resource = RequireResource(data, prefab);
                    foreach (var node in prefab.Nodes) RequireNode(prefab, node);
                    var descriptor = data.GetPrefabNavigationDescription(prefab, resource)!;
                    if (descriptor.NavCurves.Count == 0) continue;
                    yield return PrefabShape(prefab, descriptor, () => data.BuildSignOwnership(prefab, descriptor));
                    break;
            }
        }
    }

    internal static SignComponentShape PrefabShape(Prefab prefab, TruckLib.Models.Ppd.PrefabDescriptor descriptor,
        Func<SignOwnershipGeometry> ownership)
    {
        PrefabPlacement.TryCreate(prefab, descriptor, out var placement);
        return new(prefab.Uid, descriptor.NavCurves.Select(curve => PrefabPathGeometry.SampleCurve(curve, placement)), ownership);
    }

    internal static string? Resource(GameDataManager data, Prefab prefab)
        => data.World.Prefabs.GetValueOrDefault(prefab.Model.ToString())?.Descriptor;

    internal static IEnumerable<PrefabSignLocator> ReadLocators(GameDataManager data, Prefab prefab)
    {
        string resource = RequireResource(data, prefab);
        var descriptor = data.GetPrefabDescription(resource);
        if (descriptor.Signs.Count == 0) return [];
        foreach (var node in prefab.Nodes) RequireNode(prefab, node);
        PrefabDescriptorInput.ValidateInstance(resource, prefab, descriptor);
        return ReadLocators(prefab, descriptor);
    }

    internal static IEnumerable<PrefabSignLocator> ReadLocators(Prefab prefab, TruckLib.Models.Ppd.PrefabDescriptor descriptor)
    {
        PrefabPlacement.TryCreate(prefab, descriptor, out var placement);
        for (int index = 0; index < descriptor.Signs.Count; index++)
        {
            var raw = descriptor.Signs[index];
            yield return new(new(prefab.Uid, index), placement.ToWorld(raw.Position),
                placement.ToWorldDirection(Vector3.Transform(-Vector3.UnitZ, raw.Rotation)), raw.Model.ToString());
        }
    }

    private static string RequireResource(GameDataManager data, Prefab prefab)
        => Resource(data, prefab) ?? throw new NavigationContractException(
            $"Prefab {prefab.Uid:X16} ({prefab.Model}) has no PPD definition for sign association.");

    private static void RequireNode(MapItem item, INode? node)
    {
        if (node is not Node)
            throw new NavigationContractException($"Sign association input {item.Uid:X16} needs physical node {node?.Uid:X16}.");
    }

    private sealed class InputMap(SectorReadEvidence evidence, CancellationToken token, Func<Model, bool> keepCamera, bool keepGates) : NativeMap
    {
        protected override void OnSectorLoading(Sector sector, int index, int total)
        {
            evidence.Begin(sector.Coordinate);
            token.ThrowIfCancellationRequested();
        }

        protected override bool PostProcessItem(MapItem item)
        {
            switch (item)
            {
                case Road road:
                    road.Left.Terrain = road.Right.Terrain = null;
                    road.CenterVegetation = null;
                    road.VegetationSpheres = null;
                    return true;
                case Prefab prefab:
                    prefab.PrefabNodes = [];
                    prefab.AdditionalParts = null;
                    prefab.VegetationParts = null;
                    prefab.VegetationSpheres = null;
                    return true;
                case Compound compound:
                    return LoadedMapItems.RetainSupplementSources(compound, keepCamera, keepGates);
                case Model { ModelHookups: true } model:
                    return keepCamera(model);
                default:
                    return item is Sign || keepGates && item is Gate;
            }
        }
    }
}
