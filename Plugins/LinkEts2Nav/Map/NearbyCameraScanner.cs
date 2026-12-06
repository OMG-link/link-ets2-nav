using System.Collections.ObjectModel;
using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Runtime;
using System.Security.Cryptography;
using System.Text;
using TruckLib;
using TruckLib.ScsMap;
using ScsMap = TruckLib.ScsMap.Map;
using ScsModel = TruckLib.ScsMap.Model;

namespace LinkEts2Nav.Map;

public sealed record NearbyMapSnapshot(ScsMap Map, IReadOnlyList<CameraObservation> Cameras,
    IReadOnlyList<string> Diagnostics, IReadOnlyList<SectorCoordinate> Sectors)
{
    public GameDataManager? Data {get;init;}
    /// <summary>Successfully evaluated derived window, including confirmed absent/empty cells.</summary>
    public IReadOnlyList<SectorCoordinate> ReadySectors {get;init;}=[];
    public IReadOnlyList<SectorCoordinate> EmptySectors {get;init;}=[];
    public MapScanCoverage? Coverage {get;init;}
    public Func<ulong,MapQueryIssue>? MissingConnection {get;init;}
    public IMapRetryScheduler? Retries {get;init;}
    public IReadOnlyList<MapQueryIssue> MapIssues {get;init;}=[];
    public IReadOnlyList<RouteEdge> PrefabPaths { get; init; } = [];
    public AuxiliaryLaneIndex? AuxiliaryLanes {get;init;}
    public NativeLaneGraph? NativeGraph {get;init;}
    public ComponentContinuityIndex? Components {get;init;}
    public IReadOnlyList<RoundaboutStructure> Roundabouts { get; init; } = [];
    public IReadOnlyDictionary<ulong, RoundaboutStructure> RoadStructures { get; init; } = ReadOnlyDictionary<ulong, RoundaboutStructure>.Empty;
    public RoadNameIndex? RoadNames {get;init;}
    public CompanyPlaceIndex Companies {get;init;}=CompanyPlaceIndex.Empty;
    public SpeedLimitData SpeedLimits { get; init; } = SpeedLimitData.Empty;
    internal PublishedMapObjects? PublishedObjects { get; init; }
    internal IReadOnlyDictionary<ulong, MissingMapObjects> PendingSignProjections { get; init; } =
        ReadOnlyDictionary<ulong, MissingMapObjects>.Empty;
    public FerryJourneyIndex? Ferries {get;init;}
    public IReadOnlyList<FreeNavigationArea> FreeNavigationAreas { get; init; } = [];
    public TrafficSignalMap TrafficSignals {get;init;}=TrafficSignalMap.Empty;
    internal TollGateMap TollGates { get; init; } = TollGateMap.Empty;
}

/// <summary>
/// Own one instance per mounted map. Call on a background worker; instances are not thread-safe.
/// Derived geometry follows the active window; shared map resources and metadata belong to the dataset.
/// </summary>
public sealed class NearbyCameraScanner
{
    private readonly RoundaboutMapIndex roundaboutIndex = new();
    private readonly GameDataManager data;
    public GameDataManager Data=>data;
    private IReadOnlyList<RouteEdge> junctionGeometry = [];
    private NativeLaneGraph? nativeGraph;
    private ComponentContinuityIndex? components;
    private IReadOnlyList<FreeNavigationArea> freeNavigationAreas = [];
    private TrafficSignalMap trafficSignals=TrafficSignalMap.Empty;
    private TollGateMap tollGates = TollGateMap.Empty;
    private string[] junctionDiagnostics = [];
    private ScsMap? map;
    private SectorCoordinate[] loadedSectors = [];
    private IReadOnlyList<SectorCoordinate> emptySectors=[];
    private IReadOnlyList<MapQueryIssue> mapIssues=[];
    private Func<ulong,MapQueryIssue>? missingConnection;
    private SpeedLimitDefinitionReader speedReader=>data.SpeedLimits;
    private SpeedLimitAreaCache? areaCache;
    private CompanyPlaceIndex companies=CompanyPlaceIndex.Empty;
    private SpeedLimitData speedLimits = SpeedLimitData.Empty;
    private PublishedMapObjects? publishedObjects;
    private IReadOnlyDictionary<ulong, MissingMapObjects> pendingSignProjections = ReadOnlyDictionary<ulong, MissingMapObjects>.Empty;
    private RoadNameIndex? roadNames;
    private IReadOnlyList<RoundaboutStructure> roundabouts = [];
    private IReadOnlyDictionary<ulong, RoundaboutStructure> roadStructures = ReadOnlyDictionary<ulong, RoundaboutStructure>.Empty;
    private List<SingleNodeItem>? cameraCandidates;

    public NearbyCameraScanner(IFileSystem fileSystem,string mapPath="/map/europe.mbd",IReadOnlyList<string>? activeModPaths=null,ScsMap? hostMap=null)
        :this(new GameDataManager(fileSystem,activeModPaths,hostMap,mapPath)) { }
    public NearbyCameraScanner(GameDataManager data)=>this.data=data;
    public RouteJourneyEstimator? JourneyEstimator=>data.JourneyEstimator;
    public FerryJourneyIndex? Ferries=>data.Ferries;
    public void Prepare(CancellationToken cancellationToken=default)=>data.PrepareSignAssociations(cancellationToken);

    public NearbyMapSnapshot ReadNearby(Vector3 playerPosition, float radiusMeters = 1000,
        CancellationToken cancellationToken = default, MapScanCoverage? coverage = null)
    {
        if (!float.IsFinite(radiusMeters) || radiusMeters <= 0 || radiusMeters > 4000)
            throw new ArgumentOutOfRangeException(nameof(radiusMeters));
        if (!float.IsFinite(playerPosition.X) || !float.IsFinite(playerPosition.Z))
            throw new ArgumentException("Player placement must be finite.", nameof(playerPosition));
        cancellationToken.ThrowIfCancellationRequested();
        Prepare(cancellationToken);
        // Halo covers references and locators on models whose origins are in an adjacent sector.
        coverage ??= MapScanCoverage.Create(playerPosition, radiusMeters, null, null, 0);
        var sectors = coverage.Sectors.ToArray();
        var objects = data.Map.CaptureObjects();
        if (map == null || !sectors.SequenceEqual(loadedSectors) || publishedObjects is not null && !ReferenceEquals(objects, publishedObjects))
        {
            var nextMap=data.ReadWindow(sectors);
            objects = data.Map.CaptureObjects();
            var signWindow = new AssociatedSignProjection.Window(data, nextMap, objects, cancellationToken);
            var typedIssues=new List<MapQueryIssue>();
            Func<ulong,MapQueryIssue> need=uid=>data.DescribeMissingConnection(nextMap,uid);
            companies=data.Companies.Build(nextMap);
            cancellationToken.ThrowIfCancellationRequested();
            var junctions = new List<RouteEdge>();
            var nativeGeometries = new List<NativeLaneGeometry>();
            var signalPrefabs = new List<(PrefabSignalResolution Signals, PrefabPlayerProjection Access)>();
            var gates = new List<(ulong Prefab, TollGate Gate)>();
            var semaphoreMasks = nextMap.MapItems.Values.OfType<TrafficArea>().Where(area => area.RemoveSemaphores).ToArray();
            var knownMasks = TrafficSignalMap.RemovalRegions(semaphoreMasks);
            bool masksReady = knownMasks.Length == semaphoreMasks.Length;
            bool IsRemoved(Vector3 position) => !masksReady || knownMasks.Any(area => area.Contains(position));
            foreach (var area in semaphoreMasks)
            {
                var missing = area.Nodes.Where(node => node is not Node).Select(node => new MapObjectKey(MapObjectKind.Node, node.Uid)).ToArray();
                if (missing.Length > 0)
                    typedIssues.Add(new MissingMapObjects(missing, $"Semaphore removal area {area.Uid:X16} needs its native polygon.")
                        { QueryAnchor = area.Nodes.OfType<Node>().FirstOrDefault()?.Position });
            }
            var areas = new List<FreeNavigationArea>();
            var issues = new List<string>();
            var nextGeometry = new Dictionary<ulong, PrefabNavigationData>();
            var prefabSources=new List<PrefabPermissionSource>();var prefabResources=new Dictionary<ulong,string>();
            foreach(var prefab in nextMap.MapItems.Values.OfType<Prefab>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var missing=prefab.Nodes.Where(n=>n is not null and not Node).Select(n=>new MapObjectKey(MapObjectKind.Node,n.Uid)).ToArray();
                if(missing.Length>0)
                {
                    typedIssues.Add(new MissingMapObjects(missing,$"Prefab {prefab.Uid:X16} needs its native interfaces before geometry is available.")
                        {QueryAnchor=prefab.Nodes.OfType<Node>().FirstOrDefault()?.Position});
                    continue;
                }
                var resource=data.World.Prefabs.GetValueOrDefault(prefab.Model.ToString())?.Descriptor;
                if(data.GetPrefabNavigationDescription(prefab,resource) is not {} descriptor)continue;
                prefabSources.Add(new(prefab,descriptor));prefabResources[prefab.Uid]=resource!;
            }
            var seams = data.LaneSeams(nextMap);
            typedIssues.AddRange(seams.Prepare(nextMap.MapItems.Values.OfType<Prefab>(), cancellationToken));
            var permissions=PrefabPlayerAccessWindow.Build(prefabSources,speedReader.RoadLanePlayerAccess,
                speedReader.RoadPlayerAccess,speedReader.RulePlayerAccess,data.Map.ConnectedItems,issues.Add,cancellationToken,seams);
            PrefabPlayerProjection AccessFor(ulong uid) => signWindow.AccessFor(uid) ?? permissions[uid];
            foreach(var source in prefabSources)
            {
                cancellationToken.ThrowIfCancellationRequested();var prefab=source.Prefab;string resource=prefabResources[prefab.Uid];
                var access=AccessFor(prefab.Uid);
                if (masksReady || !prefab.CustomSemaphores)
                    signalPrefabs.Add((data.ResolvePrefabSignals(prefab, resource, speedReader.CountryNames, knownMasks), access));
                gates.AddRange(TollGateMap.Build(prefab, resource, access, data.World.SemaphoreProfiles, IsRemoved)
                    .Select(gate => (prefab.Uid, gate)));
                roundaboutIndex.AddPrefab(prefab,access,resource);
                var geometry = data.GetPrefabNavigation(prefab, resource, source.Descriptor, access.Descriptor, access.CacheKey);
                nextGeometry.Add(prefab.Uid, geometry);
                areas.AddRange(geometry.FreeNavigationAreas);
                if (geometry.Geometry is { } nativeGeometry) nativeGeometries.Add(nativeGeometry);
            }

            foreach(var road in nextMap.MapItems.Values.OfType<Road>()) roundaboutIndex.AddRoad(road,speedReader);
            roundaboutIndex.BuildNewSectors(sectors,cancellationToken,need,seams);
            typedIssues.AddRange(roundaboutIndex.MapIssues);
            var builtRoundabouts = roundaboutIndex.Structures;
            var roundaboutMembers = builtRoundabouts.SelectMany(ring => ring.PrefabUids).ToHashSet();
            var v3=new JunctionV3Planner(prefabSources.Select(source=>source with{Descriptor=AccessFor(source.Prefab.Uid).Descriptor}),
                data.Map.ConnectedItems,node=>GameDataManager.DescribeMissingNativeObjects(nextMap,node),
                roundaboutMembers,uid=>prefabResources[uid],data.MapVersion);

            IEnumerable<RouteEdge> WithJunctionLanes(Prefab prefab, TruckLib.Models.Ppd.PrefabDescriptor descriptor,
                string resource, IReadOnlyList<RouteEdge> paths)
            {
                if (paths.Count == 0) return paths;
                (PrefabJunctionInfo Junction, JunctionLaneAnalyzer? Analyzer)? analysis = null;
                var result = new List<RouteEdge>(paths.Count);
                foreach (var approach in paths.GroupBy(path => path.StartNodeUid))
                {
                    var dependencies = new List<MapObjectKey>();
                    foreach (ulong node in approach.Select(path => path.EndNodeUid).Append(approach.Key).Distinct())
                        if (GameDataManager.DescribeMissingNativeObjects(nextMap, node) is MissingMapObjects missing)
                            dependencies.AddRange(missing.Keys);
                    if (dependencies.Count > 0)
                    {
                        var dependency = new MissingMapObjects(dependencies, $"Prefab {prefab.Uid:X16} needs native junction objects.")
                            { QueryAnchor = approach.First().EntryInterface };
                        typedIssues.Add(dependency);
                        result.AddRange(approach.Select(path => path with { JunctionLaneDependency = dependency }));
                        continue;
                    }
                    int index = Enumerable.Range(0, prefab.Nodes.Count).Single(index => prefab.Nodes[index].Uid == approach.Key);
                    analysis ??= paths[0].Junction is { CrossingCount: 0 } native
                        ? (native, null)
                        : JunctionLanePlanning.Analyze(prefab, descriptor, $"map {data.MapVersion}, {resource}");
                    bool crossing=analysis.Value.Analyzer?.ApproachCrosses(index)==true;
                    var decision=analysis.Value.Junction with
                    {
                        IsCrossingApproach=crossing,
                        IsForkApproach=!crossing&&approach.First().ForkInfo is { Branches.Count: >= 2 }
                    };
                    if(!crossing)
                    {
                        result.AddRange(approach.Select(path=>path with{Junction=decision}));
                        continue;
                    }
                    var plan=v3.Plan(prefab.Uid,approach.Key);
                    if(plan.Missing is {} componentDependency)
                    {
                        typedIssues.Add(componentDependency);
                        result.AddRange(approach.Select(path=>path with{Junction=decision,JunctionLaneDependency=componentDependency}));
                        continue;
                    }
                    if(plan.Crosses&&plan.InternalNodes is { Count:>0 })
                        result.AddRange(approach.Select(path=>path with{Junction=decision,JunctionLaneComponent=plan}));
                    else
                        result.AddRange(approach.Select(path=>path with{Junction=decision,JunctionLanes=plan.Layouts.Values.SingleOrDefault()}));
                }
                return result;
            }
            foreach (var source in prefabSources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var prefab = source.Prefab;
                var access = AccessFor(prefab.Uid);
                var paths = nextGeometry[prefab.Uid].Passages.Values.Select(edge => edge with
                {
                    LanePaths = edge.LanePaths.Select(path => path with { LaneSeams = seams }).ToArray()
                }).ToArray();
                junctions.AddRange(roundaboutMembers.Contains(prefab.Uid) ? paths
                    : WithJunctionLanes(prefab, access.Descriptor, prefabResources[prefab.Uid], paths));
            }
            areaCache ??= new(data);
            var regionData=areaCache.Update(nextMap,sectors,
                junctions.SelectMany(e=>e.Points).Concat(nextMap.MapItems.Values.OfType<Road>().Where(r=>r.Node is Node&&r.ForwardNode is Node)
                    .SelectMany(r=>Enumerable.Range(0,Math.Clamp((int)Math.Ceiling(r.Length/100),1,256)+1)
                        .Select(i=>r.InterpolateCurve((float)i/Math.Clamp((int)Math.Ceiling(r.Length/100),1,256)).Position))).Append(playerPosition),cancellationToken);
            var builtLimits = signWindow.Build(junctions,regionData,cancellationToken);
            var builtSignals = TrafficSignalMap.ForPlayer(signalPrefabs);
            tollGates = new(gates);
            // One annotated geometry graph per map version, shared with navigation consumers.
            var navigation=new RoadPathSource(nextMap,junctions,playerAccess:speedReader.RoadPlayerAccess,roadHalfWidth:data.RoadReferenceHalfWidth,missingConnection:need,reportMapIssue:typedIssues.Add)
                { RoadNavigation = data.RoadNavigationForWindow };
            var builtGraph=new NativeLaneGraph(navigation.GetNavigationGraph(), nativeGeometries);
            var builtComponents=ComponentContinuityIndex.Build(builtGraph,need,cancellationToken:cancellationToken);
            typedIssues.AddRange(navigation.MapIssues);
            // Static index diagnostics are not load demands. Only a queried route
            // passage reports its component dependencies through RoadPathSource.
            cancellationToken.ThrowIfCancellationRequested();
            var builtRoadNames = new RoadNameIndex(nextMap.MapItems.Values);
            var builtRoadStructures = roundaboutIndex.RoadAnnotations;
            junctionGeometry = junctions;
            freeNavigationAreas = areas;
            junctionDiagnostics = issues.Distinct().ToArray();
            speedLimits = builtLimits;
            publishedObjects = objects;
            pendingSignProjections = signWindow.Pending;
            trafficSignals = builtSignals;
            nativeGraph=builtGraph;components=builtComponents;
            roadNames=builtRoadNames;
            roundabouts=builtRoundabouts;
            roadStructures=builtRoadStructures;
            cameraCandidates=null;
            map = nextMap;
            loadedSectors = sectors;
            emptySectors=data.WindowReadiness(nextMap).Empty;
            missingConnection=need; mapIssues=typedIssues.Distinct().ToArray();
        }
        var diagnostics = new List<string>(data.Diagnostics);
        diagnostics.AddRange(data.Companies.Diagnostics);
        diagnostics.AddRange(junctionDiagnostics);
        diagnostics.AddRange(roundaboutIndex.Diagnostics);
        diagnostics.AddRange(speedLimits.Diagnostics);

        if(speedLimits.Error is not null) diagnostics.Add(speedLimits.Error);
        var cameras = new List<CameraObservation>();
        foreach (var item in cameraCandidates ??= FindCameraCandidates(map, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Node is not Node node) continue;
            if (!coverage.Contains(node.Position, 100)) continue;
            string? descriptor = null;
            Vector3 scale = Vector3.One;
            string variant = "default";
            if (item is ScsModel modelItem)
            {
                descriptor=data.World.Models.GetValueOrDefault(modelItem.Name.ToString())?.Descriptor;
                scale = modelItem.Scale;
                variant = modelItem.Variant.ToString();
            }
            else if (item is Sign signItem)
            {
                descriptor=data.World.Signs.GetValueOrDefault(signItem.Model.ToString())?.Descriptor;
                variant = signItem.Variant.ToString();
                if (signItem.FollowRoadDir)
                {
                    diagnostics.Add($"Sign {item.Uid:x}: runtime FollowRoadDir placement cannot be reproduced yet.");
                    continue;
                }
            }
            if (descriptor == null) continue;
            if (string.IsNullOrEmpty(variant)) variant = "default";
            var locators = data.GetModelLocators(descriptor);
            if (locators.Count == 0) continue;
            var active = data.GetModelVariant(descriptor, variant);
            foreach (var locator in locators)
            {
                if (!active.Visible.Contains(locator.PartIndex)) continue;
                Vector3 worldPosition = node.Position + Vector3.Transform(locator.Position * scale, node.Rotation);
                if (!coverage.Contains(worldPosition)) continue;
                var worldRotation = Quaternion.Normalize(node.Rotation * locator.Rotation);
                // Axis sign is deliberately unverified until in-game calibration.
                Vector3 direction = Vector3.Transform(-Vector3.UnitZ, worldRotation);
                if (locator.ReverseDirection) direction = -direction;
                cameras.Add(new CameraObservation($"{item.Uid:x}:{locator.Name}", worldPosition,
                    worldPosition, direction, false, descriptor, locator.Hookup)
                {
                    LocatorName = locator.Name,
                    ModelVariant = variant,
                    ActivePartVerified = true,
                    MetadataFingerprint = Fingerprint(descriptor, variant, locator, active.Fingerprint),
                    LocalToWorld = Matrix4x4.CreateScale(locator.Scale) * Matrix4x4.CreateFromQuaternion(locator.Rotation) * Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(node.Rotation),
                    MeasurementDistanceMeters = locator.MeasurementDistance,
                    ReverseDirection = locator.ReverseDirection,
                    LocatorRotation = worldRotation
                });
            }
        }
        return new NearbyMapSnapshot(map, cameras, diagnostics.Distinct().ToArray(), loadedSectors) { ReadySectors=loadedSectors,EmptySectors=emptySectors,Coverage=coverage,MissingConnection=missingConnection,MapIssues=mapIssues,Data=data, RoadNames=roadNames, Companies=companies, NativeGraph=nativeGraph,Components=components,RoadStructures=roadStructures,Roundabouts=roundabouts, PrefabPaths = junctionGeometry, SpeedLimits = speedLimits, PublishedObjects = publishedObjects, PendingSignProjections = pendingSignProjections, Ferries=Ferries, FreeNavigationAreas = freeNavigationAreas,TrafficSignals=trafficSignals,TollGates=tollGates };
    }

    private static List<SingleNodeItem> FindCameraCandidates(ScsMap map, CancellationToken cancellationToken)
    {
        var candidates = new List<SingleNodeItem>();
        foreach (var item in LoadedMapItems.Enumerate(map.MapItems.Values))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item is SingleNodeItem placed && item is (Sign or ScsModel { ModelHookups: true }))
                candidates.Add(placed);
        }
        return candidates;
    }

    public static SectorCoordinate[] SectorsNear(Vector3 position, float radiusMeters)
    {
        if (!float.IsFinite(radiusMeters) || radiusMeters < 0 || radiusMeters > 4100)
            throw new ArgumentOutOfRangeException(nameof(radiusMeters));
        const double maximumCoordinate = (int.MaxValue - 4d) * ScsMap.SectorSize;
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Z)
            || Math.Abs((double)position.X) > maximumCoordinate || Math.Abs((double)position.Z) > maximumCoordinate)
            throw new ArgumentOutOfRangeException(nameof(position));
        int minX = (int)MathF.Floor((position.X - radiusMeters) / ScsMap.SectorSize);
        int maxX = (int)MathF.Floor((position.X + radiusMeters) / ScsMap.SectorSize);
        int minZ = (int)MathF.Floor((position.Z - radiusMeters) / ScsMap.SectorSize);
        int maxZ = (int)MathF.Floor((position.Z + radiusMeters) / ScsMap.SectorSize);
        var result = new List<SectorCoordinate>();
        for (int x = minX; x <= maxX; x++)
            for (int z = minZ; z <= maxZ; z++) result.Add(new(x, z));
        return result.ToArray();
    }

    private static string Fingerprint(string descriptor, string variant, SpeedCameraLocator locator, string pmdHash)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(descriptor); writer.Write(variant); writer.Write(locator.Name); writer.Write(locator.Hookup);
            writer.Write(locator.Position.X); writer.Write(locator.Position.Y); writer.Write(locator.Position.Z);
            writer.Write(locator.Rotation.X); writer.Write(locator.Rotation.Y); writer.Write(locator.Rotation.Z); writer.Write(locator.Rotation.W);
            writer.Write(locator.PartIndex); writer.Write(locator.Scale); writer.Write(locator.MeasurementDistance); writer.Write(locator.ReverseDirection);
            writer.Write(pmdHash);
        }
        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))));
    }

    /// <summary>SII attributes are parsed dynamic values, not necessarily source strings.</summary>
    public static (float MeasurementDistance, bool ReverseDirection) ReadDefinitionValues(
        object? measurementDistance, object? reverseDirection)
    {
        return WorldDefinitionIndex.CameraValues(measurementDistance,reverseDirection);
    }

}
