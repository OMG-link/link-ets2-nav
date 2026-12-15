using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using LinkEts2Nav.Runtime;
using TruckLib;
using PrefabDescriptor=TruckLib.Models.Ppd.PrefabDescriptor;
using TruckLib.ScsMap;
using TruckLib.Sii;
using NativeMap=TruckLib.ScsMap.Map;

namespace LinkEts2Nav.Map;

public sealed record GameDataStatistics(long ResourceReads);
public sealed record PrefabData(Prefab Instance,GameResourceDefinition? Definition,Func<PrefabDescriptor?> ReadDescription)
{
    public PrefabDescriptor? Description=>ReadDescription();
}

/// <summary>One mounted dataset. All readers share definitions, binary resources and native-object queries.</summary>
public sealed class GameDataManager:IDisposable
{
    private sealed class Scope { public readonly Dictionary<string,GameDataManager> Managers=new(StringComparer.Ordinal); }
    private static readonly ConditionalWeakTable<IFileSystem,Scope> defaults=new();
    private readonly GameResourceStore resources;
    private readonly ConcurrentDictionary<string,Lazy<GameSiiDocument>> documents=new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ulong, NativeLaneSeam> completedLaneSeams = new();
    private readonly ConcurrentDictionary<(string Kind,string Resource),Lazy<object>> projections=new();
    private readonly Lazy<WorldDefinitionIndex> world;
    private readonly object preparation=new();
    private readonly ConditionalWeakTable<Road, Lazy<RoadNavigationData>> roadNavigation = new();
    private readonly IDisposable? owner;
    private readonly string mapPath;
    private readonly GameDatasetIdentity.FileState[]? archiveStates;
    private readonly Lazy<(GameDefinitionFileSystem FileSystem, byte[]? SourceState, byte[]? Identity)> definitions;
    private bool prepared;
    private readonly OfficialArchiveMount? mount;
    private readonly string? signCacheDirectory;
    private bool ForceSignCacheRebuild { get; init; }
    private ComponentAssociationIndex? signAssociations;
    private CameraComponentAssociations? cameraAssociations;
    private TrafficRuleDefinitionReader? trafficDefinitions;
    private CompanyPlaceReader? companies;
    private FerryJourneyIndex? ferries;
    private RouteJourneyEstimator? estimator;
    private NativeMap? loadedWindow;
    private SectorCoordinate[] loadedSectors=[];
    private readonly ConditionalWeakTable<NativeMap,MapWindowReadiness> windowReadiness=new();
    private readonly IReadOnlyList<string> mods;
    internal IFileSystem SequentialMapReads()=>resources.SequentialMapReads();
    internal string? NavigationIndexFile {get;}
    internal string MapPath=>mapPath;
    internal string GameBuild {get; init;} = "unversioned dataset";
    public GameMapData Map {get;}
    public WorldDefinitionIndex World=>world.Value;
    public IReadOnlyList<string> Diagnostics=>Array.Empty<string>();
    public GameDataStatistics Statistics=>new(resources.ResourceReads);
    public TrafficRuleDefinitionReader TrafficDefinitions=>trafficDefinitions??throw new InvalidOperationException("Dataset has not been prepared.");
    public CompanyPlaceReader Companies=>companies??throw new InvalidOperationException("Dataset has not been prepared.");
    public FerryJourneyIndex? Ferries=>ferries;
    public RouteJourneyEstimator? JourneyEstimator=>estimator;

    public GameDataManager(IFileSystem source,IReadOnlyList<string>? activeMods=null,NativeMap? map=null,string mapPath=GameDatasetIdentity.DefaultMap)
        :this(source,activeMods,map,mapPath,null) { }
    private GameDataManager(IFileSystem source,IReadOnlyList<string>? activeMods,NativeMap? map,string mapPath,IDisposable? owner,
        bool useNavigationIndex = false, OfficialArchiveMount? mount = null, string? signCacheDirectory = null)
    {
        mods = activeMods?.ToArray() ?? [];
        this.mapPath = GameResourceStore.Key(mapPath);
        this.owner = owner;
        this.mount = mount;
        archiveStates = mount?.ArchiveStates;
        definitions = new(() =>
        {
            byte[]? state = archiveStates is null ? null : GameDatasetIdentity.DefinitionSourceState(mods, default);
            var overlay = GameDefinitionFileSystem.Create(source, mods);
            if (state is not null && !state.AsSpan().SequenceEqual(GameDatasetIdentity.DefinitionSourceState(mods, default)))
                throw new InvalidDataException("Mod definition inputs changed while loading the overlay.");
            return (overlay, state, archiveStates is null ? null :
                GameDatasetIdentity.Associations(this.mapPath, archiveStates, overlay));
        });
        resources = new(this, () => definitions.Value.FileSystem, this.mapPath);
        NavigationIndexFile = useNavigationIndex ? NavigationIndexPath() : null;
        this.signCacheDirectory = signCacheDirectory;
        Map=new(map);
        world=new(()=>new WorldDefinitionIndex(this),LazyThreadSafetyMode.ExecutionAndPublication);
    }
    public static GameDataManager Open(string gamePath,IEnumerable<string> logLines,NativeMap? map=null)
        =>Open(gamePath,logLines,map,onDemand:false,CancellationToken.None);

    internal static GameDataManager OpenNavigationOnly(string gamePath,IEnumerable<string> logLines,CancellationToken token)
        =>Open(gamePath,logLines,null,onDemand:true,token);

    private static GameDataManager Open(string gamePath,IEnumerable<string> logLines,NativeMap? map,bool onDemand,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var mount=OfficialArchiveMount.FromGameLog(gamePath,logLines);
        bool transferred=false;
        try
        {
            var manager = new GameDataManager(mount.FileSystem, mount.ActiveModPaths, map,
                GameDatasetIdentity.DefaultMap, mount, onDemand, mount, DefaultSignCacheDirectory)
                {GameBuild=ReadGameVersion(gamePath)??"unversioned dataset"};
            transferred=true;
            return manager;
        }
        finally { if(!transferred)mount.Dispose(); }
    }

    private static string DefaultSignCacheDirectory =>
        Path.Combine(AppContext.BaseDirectory, "Cache", "LinkEts2Nav", "SignAssociations");

    internal static GameDataManager FromMountedArchives(OfficialArchiveMount mount, string? signCacheDirectory = null,
        bool forceSignCacheRebuild = false, string? gamePath = null)
        => new(mount.FileSystem, mount.ActiveModPaths, null, GameDatasetIdentity.DefaultMap, null,
            mount: mount, signCacheDirectory: signCacheDirectory ?? DefaultSignCacheDirectory)
        {
            ForceSignCacheRebuild = forceSignCacheRebuild,
            GameBuild = gamePath is null ? "unversioned dataset" : ReadGameVersion(gamePath) ?? "unversioned dataset"
        };

    internal GameDatasetIdentity.StrictIdentity GetStrictIdentity(CancellationToken token = default)
    {
        if (mount is null) throw new InvalidOperationException("Strict identity requires a dataset with a known archive mount.");
        return GameDatasetIdentity.Strict(GameBuild, mapPath, mount.ArchivePaths, mods, token);
    }

    internal byte[]? GetAssociationIdentity(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (mount is null) return null;
        var loaded = definitions.Value;
        if (!archiveStates!.SequenceEqual(GameDatasetIdentity.LocalArchives(mount.ArchivePaths, token)) ||
            !loaded.SourceState.AsSpan().SequenceEqual(GameDatasetIdentity.DefinitionSourceState(mods, token)))
            throw new InvalidDataException("Map inputs changed while preparing component associations.");
        return loaded.Identity?.ToArray();
    }

    internal void PrepareAssociationIndexes(CancellationToken token, Action<string>? report = null)
        => PrepareAssociationIndexes(token, report, rebuildSigns: false, rebuildCameras: false);

    internal ComponentAssociationIndex GetSignAssociations(CancellationToken token, Action<string>? report = null)
        => PrepareAssociationIndexes(token, report, rebuildSigns: false, rebuildCameras: false);

    internal void RebuildAssociations(AssociationGeometryMismatch mismatch, CancellationToken token)
    {
        System.Diagnostics.Trace.WriteLine(mismatch.Message);
        PrepareAssociationIndexes(token, null, rebuildSigns: !mismatch.Camera, rebuildCameras: mismatch.Camera);
    }

    private IReadOnlySet<ulong>? borderStations;
    internal IReadOnlySet<ulong> BorderStations => borderStations ?? BorderStationIndex.Empty;

    internal BorderStationInventory ScanBorderStations(CancellationToken token)
    {
        Prepare(token);
        return BorderStationIndex.Build(this,SignAssociationMap.Read(this,token,retainBorderSources:true).Native,token,audit:true);
    }

    private ComponentAssociationIndex PrepareAssociationIndexes(CancellationToken token, Action<string>? report,
        bool rebuildSigns, bool rebuildCameras)
    {
        lock (preparation)
        {
            if (!rebuildSigns && !rebuildCameras && signAssociations is not null && cameraAssociations is not null && borderStations is not null)
                return signAssociations;
            Prepare(token);
            report ??= message => System.Diagnostics.Trace.WriteLine(message);
            Func<byte[]>? fingerprint = mount is null ? null : () => GetAssociationIdentity(token)!;
            var existingSigns = rebuildSigns ? null : signAssociations ?? (ForceSignCacheRebuild ? null :
                ComponentAssociationIndex.TryOpen(signCacheDirectory, fingerprint, token, report));
            var existingCameras = rebuildCameras ? null : cameraAssociations;
            if (!rebuildCameras && existingCameras is null && ComponentAssociationIndex.TryOpen(signCacheDirectory, fingerprint, token, report,
                version: CameraComponentAssociations.BuildVersion, camera: true) is { } storedCameras)
                existingCameras = new(storedCameras);
            var existingBorders=borderStations??BorderStationCache.TryOpen(signCacheDirectory,fingerprint,token,report);
            var input = new Lazy<SignAssociationMap>(() =>
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var map = mount is null && !FileExists(mapPath) && !DirectoryExists(mapPath)
                    ? new SignAssociationMap(this, Map.NativeBase ?? new NativeMap())
                    : SignAssociationMap.Read(this, token, retainCameraSources: existingCameras is null,retainBorderSources:existingBorders is null);
                report($"Association map read: {clock.Elapsed.TotalSeconds:F3}s.");
                return map;
            });
            var grid = new Lazy<SignComponentGrid>(() =>
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var result = new SignComponentGrid(input.Value.ReadComponentShapes(token), token);
                report($"Association geometry and grid: {clock.Elapsed.TotalSeconds:F3}s.");
                return result;
            });
            var signs = existingSigns ?? ComponentAssociationIndex.OpenOrBuild(signCacheDirectory, fingerprint,
                () => input.Value.Build(grid, token, report), token, report, forceRebuild: true);
            var cameras = existingCameras ?? new CameraComponentAssociations(ComponentAssociationIndex.OpenOrBuild(
                signCacheDirectory, fingerprint, () => World.Cameras.Count == 0 ? [] :
                    CameraComponentAssociations.Build(this, input.Value, grid.Value, token, report),
                token, report, version: CameraComponentAssociations.BuildVersion, camera: true, forceRebuild: true));
            borderStations=existingBorders??BorderStationCache.Build(signCacheDirectory,fingerprint,token,report,
                ()=>BorderStationIndex.Build(this,input.Value.Native,token).Inside);
            cameraAssociations = cameras;
            return signAssociations = signs;
        }
    }

    internal CameraComponentAssociations PrepareCameraAssociations(CancellationToken token, Action<string>? report = null)
    {
        PrepareAssociationIndexes(token, report);
        return cameraAssociations!;
    }

    internal static string? ReadGameVersion(string gamePath)
    {
        string executable = Path.Combine(gamePath, "bin", "win_x64", "eurotrucks2.exe");
        return File.Exists(executable) ? System.Diagnostics.FileVersionInfo.GetVersionInfo(executable).FileVersion : null;
    }

    private event Action<SectorReadObservation>? SectorReadObserved;

    internal IDisposable ObserveSectorReads(Action<SectorReadObservation> observe)
    {
        SectorReadObserved += observe;
        return new SectorReadSubscription(this, observe);
    }

    private sealed class SectorReadSubscription(GameDataManager data, Action<SectorReadObservation> observe) : IDisposable
    {
        private GameDataManager? owner = data;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref owner, null) is { } subscribed) subscribed.SectorReadObserved -= observe;
        }
    }

    internal SectorReadEvidence TrackNativeSectorReads(string source)
        => new(source, observation => SectorReadObserved?.Invoke(observation));

    private void RecordSectorRead(SectorCoordinate sector, string source, SectorReadKind kind)
        => SectorReadObserved?.Invoke(new(sector, source, kind));

    internal NavigationSectorIndex OpenNavigationSectorIndex(CancellationToken token)
        => NavigationSectorIndex.OpenOrBuild(SequentialMapReads(), mapPath, NavigationIndexFile ?? NavigationIndexPath(), token, this);

    private string NavigationIndexPath()
        => Path.Combine(AppContext.BaseDirectory, "Cache", "LinkEts2Nav", "NavigationIndex",
            GameDatasetIdentity.NavigationIndex(mapPath, archiveStates!) + ".bin");

    // Also makes standalone readers and tools using the same filesystem share one dataset.
    public static GameDataManager From(IFileSystem source,IReadOnlyList<string>? mods=null)
    {
        if(source is GameResourceStore managed)
        {
            if(mods is {Count:>0}&&!managed.Owner.mods.SequenceEqual(mods))throw new ArgumentException("Use a new dataset for a different mod selection.",nameof(mods));
            return managed.Owner;
        }
        var scope=defaults.GetValue(source,_=>new());string key=string.Join('\0',mods??[]);
        lock(scope.Managers)
        {
            if(!scope.Managers.TryGetValue(key,out var data))scope.Managers[key]=data=new(source,mods);
            return data;
        }
    }
    public GameSiiDocument GetSii(string path)=>documents.GetOrAdd(GameResourceStore.Key(path),p=>new(()=>new(SiiFile.Open(p,resources)),LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    public IReadOnlyList<string> GetFiles(string path)=>Array.AsReadOnly(resources.GetFiles(path).ToArray());
    public bool FileExists(string path)=>resources.FileExists(path);
    public bool DirectoryExists(string path)=>resources.DirectoryExists(path);
    public string GetParent(string path)=>resources.GetParent(path);
    public ReadOnlyMemory<byte> GetResource(string path)=>resources.Read(path);
    // Keep the catalogue-reader API while propagating invalid data and reader
    // failures. Neither parsing nor projection has a local recovery strategy.
    internal void TryDefinitions(string path,Action<GameSiiDocument> action)=>action(GetSii(path));
    internal T Projection<T>(string kind,string key,Func<T> factory) where T:notnull
        =>(T)projections.GetOrAdd((kind,key),_=>new(()=>factory(),LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    internal IReadOnlyDictionary<string,string> SignIndex(string prefix)=>Projection("sign-index",prefix,()=>
    {
        var result=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var path in GetFiles("/def/sign/").Where(p=>GetParent(p)=="/def/sign"&&Path.GetFileName(p).StartsWith(prefix,StringComparison.Ordinal)&&p.EndsWith(".sii",StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            TryDefinitions(path,document=>
            {foreach(var unit in document.Units)
                if(unit.Attributes.ContainsKey("path"))result[unit.Name]=WorldDefinitionIndex.Text(unit,"path");});
        return (IReadOnlyDictionary<string,string>)new System.Collections.ObjectModel.ReadOnlyDictionary<string,string>(result);
    });
    /// <summary>Shared navigation data for a published road with physical endpoints.</summary>
    internal RoadNavigationData? GetRoadNavigation(Road road)
    {
        if (road.Node is not Node || road.ForwardNode is not Node) return null;
        return roadNavigation.GetValue(road, native => new(() => NavigationDefinitions.ReadNavigation(native))).Value;
    }

    private TrafficRuleDefinitionReader NavigationDefinitions
    {
        get { lock (preparation) return trafficDefinitions ??= new(this); }
    }

    internal RoadNavigationData? RoadNavigationForWindow(Road road)
        => mount is not null || NavigationDefinitions.KnowsRoadLook(road) ? GetRoadNavigation(road) : null;

    internal IEnumerable<RoadNavigationData> AuditRoadNavigation(CancellationToken token)
    {
        var input = SignAssociationMap.Read(this, token).Native;
        foreach (var road in input.MapItems.Values.OfType<Road>())
        {
            token.ThrowIfCancellationRequested();
            yield return GetRoadNavigation(road) ?? throw new LinkEts2Nav.Core.NavigationContractException(
                $"Road {road.Uid:X16} is missing physical endpoints in the complete map.");
        }
    }

    /// <summary>Native PPD passages for a published prefab, with instance corrections.</summary>
    internal PrefabInterfaceLanes? GetPrefabInterfaceLanes(ulong uid) =>
        GetPrefab(uid) is { Description: { } descriptor } prefab
            ? PrefabPathGeometry.ReadInterfaceLanes(prefab.Instance, descriptor)
            : null;

    internal SignOwnershipGeometry BuildSignOwnership(Prefab prefab, PrefabDescriptor descriptor)
        => SignOwnershipGeometry.Prefab(PrefabPathGeometry.BuildPrefabPassages(prefab, descriptor));

    internal PrefabNavigationData GetPrefabNavigation(Prefab prefab, string resource, PrefabDescriptor original,
        PrefabDescriptor permitted, string accessKey)
        => Projection("prefab-navigation-geometry", $"{prefab.Uid:X16}:{accessKey}", () =>
        {
            var continuity = PrefabNavigationOverrides.ContinuityFor(prefab, resource, original);
            var geometry = PrefabPathGeometry.BuildNavigation(prefab, permitted, continuity);
            var passages = geometry.Paths.ToDictionary(path => (path.StartNodeUid, path.EndNodeUid));
            return new PrefabNavigationData(new System.Collections.ObjectModel.ReadOnlyDictionary<
                (ulong Entry, ulong Exit), LinkEts2Nav.Core.RouteEdge>(passages), geometry.Geometry,
                Array.AsReadOnly(FreeNavigationArea.Build(prefab, original).ToArray()));
        });

    public PrefabData? GetPrefab(ulong uid)
    {
        var prefab=Map.GetItem<Prefab>(uid);if(prefab is null)return null;
        var definition=World.Prefabs.GetValueOrDefault(prefab.Model.ToString());
        return new(prefab,definition,()=>GetPrefabNavigationDescription(prefab,definition?.Descriptor));
    }
    /// <summary>Effective passage lengths after the normal player-permission projection.</summary>
    public IReadOnlyList<double> GetPrefabPassageLengths(ulong prefabUid,ulong entry,ulong exit)
    {
        var prefab=Map.GetItem<Prefab>(prefabUid);
        return prefab is null?[]:ReadPrefabPassageLengths(Map,prefab,entry,exit);
    }
    private IReadOnlyList<double> ReadPrefabPassageLengths(GameMapData map,Prefab prefab,ulong entry,ulong exit)
    {
        var resource=World.Prefabs.GetValueOrDefault(prefab.Model.ToString())?.Descriptor;
        if(GetPrefabNavigationDescription(prefab,resource) is not {} description)return [];
        var projected=PrefabPlayerAccessWindow.Build([new(prefab,description)],NavigationDefinitions,map)[prefab.Uid];
        return Projection("prefab-passage-lengths",$"{prefab.Uid:X16}:{entry:X16}:{exit:X16}:{projected.CacheKey}",
            ()=>PrefabPassageLengths.Read(prefab,projected.Descriptor,entry,exit));
    }

    internal RouteJourneyEstimator CreateRouteEstimator(NativeMap native,FerryJourneyIndex ferryIndex,
        IReadOnlyList<RouteNode> nodes,CancellationToken token)
    {
        var route=new GameMapData(native);
        var returns=new Dictionary<(ulong Prefab,ulong Interface),IReadOnlyList<double>>();
        var returnNodes=nodes.Zip(nodes.Skip(1))
            .Where(pair=>pair.First.Uid==pair.Second.Uid).Select(pair=>pair.First.Uid).Distinct();
        foreach(ulong uid in returnNodes)
        {
            token.ThrowIfCancellationRequested();
            foreach(var prefab in route.ConnectedItems(uid).OfType<Prefab>())
                returns.Add((prefab.Uid,uid),ReadPrefabPassageLengths(route,prefab,uid,uid));
        }
        var fallback = TrafficDefinitions.RouteSpeedLookup(native, token);
        return new(route, (road, forward) => RoadNavigationForWindow(road) is {} navigation
            ? NavigationDefinitions.RoadCategoryLimit(navigation, forward) : fallback(road, forward), JourneyEstimationCalibration.PrefabDistanceFactor,
            ferryIndex,(p,a,b)=>a==b?returns.GetValueOrDefault((p.Uid,a))??[]:[]);
    }

    internal double? RoadReferenceHalfWidth(Road road)
        => RoadNavigationForWindow(road) is {} navigation
            ? navigation.ReferenceHalfWidth : NavigationDefinitions.ReferenceHalfWidth(road);

    internal SpeedLimitResult RoadCategoryLimit(Road road, bool forward)
        => RoadNavigationForWindow(road) is {} navigation
            ? NavigationDefinitions.RoadCategoryLimit(navigation, forward)
            : NavigationDefinitions.RoadCategoryLimit(road, forward);

    internal void PublishFerries(FerryJourneyIndex ferryIndex)=>ferries=ferryIndex;

    internal FerryJourneyIndex ReadTransportStations(CancellationToken token)
    {
        if(Map.NativeBase is not null||mount is null)return FerryJourneyIndex.Load(this,token);
        var files=SequentialMapReads();
        using var index = OpenNavigationSectorIndex(token);
        return FerryJourneyIndex.Read(this,new GameMapData(NavigationRouteMap.ReadFerries(files,mapPath,index,token,this)),token);
    }
    public PrefabDescriptor GetPrefabDescription(string path)
    {
        string resource = GameResourceStore.Key(path);
        return Projection("ppd", resource, () =>
        {
            var descriptor = PrefabDescriptor.Open(resource, resources);
            PrefabDescriptorInput.Validate(resource, descriptor);
            return descriptor;
        });
    }
    internal NativeLaneSeamIndex LaneSeams(NativeMap window) => new(window, prefab =>
    {
        string path = World.Prefabs.GetValueOrDefault(prefab.Model.ToString())?.Descriptor
            ?? throw new LinkEts2Nav.Core.NavigationContractException($"Prefab {prefab.Uid:X16} ({prefab.Model}) has no native PPD for lane matching.");
        return GetPrefabDescription(path);
    }, completedLaneSeams);
    internal PrefabSignalResolution ResolvePrefabSignals(Prefab prefab, string resource,
        IReadOnlyDictionary<byte, string> countries, IReadOnlyList<LimitRegion> removals)
    {
        var descriptor = GetPrefabDescription(resource);
        var metadata = Projection("ppd-signal-metadata", GameResourceStore.Key(resource),
            () => PrefabSignalLocators.Read(descriptor.Semaphores.Count == 0 ? default : GetResource(resource).Span,
                descriptor.Semaphores.Count));
        return TrafficSignalMap.Resolve(prefab, resource, descriptor, metadata, World.SignalProfiles, countries, removals);
    }
    /// <summary>The effective navigation descriptor for a particular loaded instance.</summary>
    internal PrefabDescriptor? GetPrefabNavigationDescription(Prefab prefab,string? resource)
    {
        if(PrefabNavigationOverrides.Find(prefab.Uid) is not {} correction)
            return resource is null ? null : ReadForInstance(resource);
        correction.ValidateInstance(prefab,resource);
        var native = ReadForInstance(correction.Resource);
        return Projection("prefab-navigation-instance",prefab.Uid.ToString("X16"),
            ()=>correction.Apply(prefab,native));

        PrefabDescriptor ReadForInstance(string resourcePath)
        {
            var descriptor = GetPrefabDescription(resourcePath);
            PrefabDescriptorInput.ValidateInstance(resourcePath, prefab, descriptor);
            return descriptor;
        }
    }
    internal PrefabSignLocator? FindPrefabSignLocator(Prefab prefab, int ordinal)
    {
        var locator = SignAssociationMap.ReadLocators(this, prefab).ElementAtOrDefault(ordinal);
        return locator.Id.Uid == prefab.Uid ? locator : null;
    }

    /// <summary>All named model anchors and hookups, before instance variant visibility is applied.</summary>
    public IReadOnlyList<ModelLocator> GetNamedModelLocators(string descriptor)=>Projection("named-model-locators",GameResourceStore.Key(descriptor),()=>
    {using var stream=resources.Open(Path.ChangeExtension(descriptor,".pmg"));return Array.AsReadOnly(PmgLocatorReader.ReadAll(stream).ToArray());});
    public IReadOnlyList<SpeedCameraLocator> GetModelLocators(string descriptor)=>Projection("camera-locators",GameResourceStore.Key(descriptor),()=>
    {using var stream=resources.Open(Path.ChangeExtension(descriptor,".pmg"));return PmgLocatorReader.Read(stream,World.Cameras);});
    public (IReadOnlySet<int> Visible,string Fingerprint) GetModelVariant(string descriptor,string variant)
    {
        var metadata=Projection("pmd",GameResourceStore.Key(descriptor),()=>
        {
            byte[] bytes=resources.ReadAllBytes(descriptor);
            if(bytes.Length>16*1024*1024)throw new InvalidDataException("Unsupported PMD metadata stream.");
            return (Bytes:bytes,Hash:Convert.ToHexString(SHA256.HashData(bytes)));
        });
        return Projection("pmd-variant",GameResourceStore.Key(descriptor)+"\0"+variant,()=>
            (PmdVariantReader.ReadVisibleParts(metadata.Bytes,variant),metadata.Hash));
    }
    public void Prepare(CancellationToken token=default)
    {
        lock(preparation)
        {
            if(prepared)return;
            token.ThrowIfCancellationRequested();
            // Fixed catalogues are prepared before the first position-dependent scan.
            _=World;
            trafficDefinitions??=new TrafficRuleDefinitionReader(this);
            _=SignIndex("templates");_=SignIndex("boards");
            companies??=new CompanyPlaceReader(this);_=companies.ReadNames();
            if (mount is null) trafficDefinitions.PrepareHost(Map.NativeBase,token);
            if(Map.NativeBase is not null)
            {
                ferries??=FerryJourneyIndex.Load(this,token);
                estimator??=new(Map,RoadCategoryLimit,JourneyEstimationCalibration.PrefabDistanceFactor,ferries,(p,a,b)=>GetPrefabPassageLengths(p.Uid,a,b));
            }
            token.ThrowIfCancellationRequested();
            prepared=true;
        }
    }
    internal NativeMap ReadWindow(IEnumerable<SectorCoordinate> requested)
    {
        var sectors=OrderedSectors(requested);
        foreach (var sector in sectors) RecordSectorRead(sector, "window", SectorReadKind.Requested);
        if (loadedWindow is not null && sectors.SequenceEqual(loadedSectors))
        {
            foreach (var sector in sectors) RecordSectorRead(sector, "window", SectorReadKind.MemoryHit);
            return loadedWindow;
        }
        var map=ReadSupplement(sectors,regionsOnly:false);
        // Capture before merging host metadata: absent files are confirmed empty, not loaded.
        var empty=sectors.Where(s=>!map.Sectors.ContainsKey(s)).ToArray();
        foreach (var sector in empty) RecordSectorRead(sector, "window", SectorReadKind.Empty);
        Map.MergeInto(map,sectors);
        // TruckLib reserves slots for every serialized item, including the scenery filtered during the read.
        map.MapItems.TrimExcess();
        if (mount is not null)
        {
            foreach (var road in map.MapItems.Values.OfType<Road>()) _ = GetRoadNavigation(road);
            if (signAssociations is { } associations)
                foreach (var sign in LoadedMapItems.Enumerate(map.MapItems.Values).OfType<Sign>())
                    if (associations.Components(new(sign.Uid)).Any()) TrafficDefinitions.PrepareSignText(sign);
            if (cameraAssociations is { } cameras)
                foreach (var source in LoadedMapItems.Enumerate(map.MapItems.Values).Where(CameraSource.IsSource).OfType<SingleNodeItem>())
                    if (cameras.ContainsSource(source.Uid) && source.Node is Node node)
                        foreach (var _ in CameraSource.Read(this, source, node)) { }
            foreach (var prefab in map.MapItems.Values.OfType<Prefab>())
            {
                if (SignAssociationMap.Resource(this, prefab) is { } resource)
                    _ = GetPrefabDescription(resource);
            }
        }
        Map.Publish(map, map.DiscardedItems);
        map.DiscardedItems.Clear();
        windowReadiness.Add(map,new(empty));
        loadedWindow=map;loadedSectors=sectors;return map;
    }

    internal CompanyOwnershipScan ScanCompanyOwnership(CancellationToken token)
        => CompanyOwnershipEvidence.Scan(this, token);

    private readonly CompanyOwnershipEvidence companyOwnership = new();

    internal IReadOnlyList<LimitRegion> ReadLimitRegions(IEnumerable<SectorCoordinate> requested)
    {
        var sectors=OrderedSectors(requested);
        foreach (var sector in sectors) RecordSectorRead(sector, "limitRegions", SectorReadKind.Requested);
        var map=ReadSupplement(sectors,regionsOnly:true);
        foreach (var sector in sectors.Where(sector => !map.Sectors.ContainsKey(sector)))
            RecordSectorRead(sector, "limitRegions", SectorReadKind.Empty);
        Map.MergeInto(map,sectors);
        // The region values contain their own positions and rules. The temporary map
        // has no route evidence to publish and can be released after projection.
        return TrafficDefinitions.ReadRegions(map);
    }

    private static SectorCoordinate[] OrderedSectors(IEnumerable<SectorCoordinate> requested)
        =>requested.Distinct().OrderBy(s=>s.X).ThenBy(s=>s.Z).ToArray();

    private SupplementMap ReadSupplement(SectorCoordinate[] sectors,bool regionsOnly)
    {
        using var evidence=TrackNativeSectorReads(regionsOnly ? "limitRegions" : "window");
        var map=new SupplementMap(Map.NativeBase,evidence,regionsOnly);
        try{map.Read(mapPath,resources,sectors);}finally{evidence.End();}
        if(evidence.Failures.Count>0)throw new MapSectorReadException(evidence.Failures);
        if(!regionsOnly)companyOwnership.ObserveWindow(map.Ownership);
        return map;
    }

    internal MapWindowReadiness WindowReadiness(NativeMap window)=>windowReadiness.TryGetValue(window,out var value)?value:throw new InvalidOperationException("Unknown map read window.");
    public void Dispose()=>owner?.Dispose();
    internal static MapQueryIssue DescribeMissingNativeObjects(NativeMap window,ulong boundaryUid)
    {
        if(!window.Nodes.TryGetValue(boundaryUid,out var raw)||raw is not Node node)
            return new MissingMapObjects([new(MapObjectKind.Node,boundaryUid)],$"Native node {boundaryUid:X16} is not in the current window.");
        var missing=new HashSet<MapObjectKey>();
        foreach(var reference in new[]{node.BackwardItem,node.ForwardItem}.Where(i=>i is not null).DistinctBy(i=>i.Uid))
        {
            if(!window.MapItems.TryGetValue(reference.Uid,out var item))
            {missing.Add(new(MapObjectKind.Item,reference.Uid));continue;}
            foreach(var endpoint in HostMapView.NodesOf(item))
                if(!window.Nodes.TryGetValue(endpoint.Uid,out var actual)||actual is not Node)
                    missing.Add(new(MapObjectKind.Node,endpoint.Uid));
        }
        if(missing.Count>0)return new MissingMapObjects(missing,$"Boundary {boundaryUid:X16} needs missing native lookup keys."){QueryAnchor=node.Position};
        return new MapQueryFailure(MapQueryFailureKind.DefinitionUnavailable,$"Boundary {boundaryUid:X16} has no verified connection in the complete current window."){QueryAnchor=node.Position};
    }
    public MapQueryIssue DescribeMissingConnection(NativeMap window,ulong boundaryUid)
    {
        var result=DescribeMissingNativeObjects(window,boundaryUid);
        if(result is MissingMapObjects)return result;
        var node=(Node)window.Nodes[boundaryUid];
        var prefabs=new[]{node.BackwardItem,node.ForwardItem}.Where(i=>i is not null).Select(i=>i.Uid)
            .Where(uid=>window.MapItems.GetValueOrDefault(uid) is Prefab).Distinct();
        var details=new List<string>();
        foreach(var uid in prefabs)
        {
            var prefab=GetPrefab(uid);
            if(prefab?.Definition is not {} definition)continue;
            if(!FileExists(definition.Descriptor))
            {details.Add($"Prefab {uid:X16} definition {definition.Descriptor} is missing.");continue;}
            if(prefab.Description is {} description&&description.NavCurves.Count==0)
                details.Add($"Prefab {uid:X16} ({definition.Descriptor}) has no native navigation curves (NavCurves=0; SpawnPoints={description.SpawnPoints.Count}).");
        }
        return new MapQueryFailure(MapQueryFailureKind.DefinitionUnavailable,
            $"Boundary {boundaryUid:X16} has no verified connection in the complete current window."
            +(details.Count==0?"":" "+string.Join(' ',details))){QueryAnchor=node.Position};
    }

    /// <summary>Validate a requested SDK passage only when both map interfaces and their owning items are loaded.</summary>
    internal void ValidateMissingPrefabPassage(NativeMap window,CompanyPlaceIndex companies,Node entry,Node exit)
    {
        var owners=new[]{exit.BackwardItem?.Uid,exit.ForwardItem?.Uid};
        var shared=new[]{entry.BackwardItem,entry.ForwardItem}.OfType<IMapObject>()
            .Where(item=>owners.Contains(item.Uid)).Select(item=>item.Uid).Distinct();
        foreach(ulong uid in shared)
        {
            if(window.MapItems.GetValueOrDefault(uid) is not Prefab prefab)continue;
            if(prefab.Nodes.Any(n=>n is not null and not Node))continue;
            if(prefab.Ferry is not null||Ferries?.Ports.Any(port=>port.PrefabUid==uid)==true
                ||prefab.SlaveItems.Any(item=>item is Company)
                ||companies.Places.Any(company=>company.PrefabUid==uid))continue;
            var source=GetPrefab(uid);
            var resource=source?.Definition?.Descriptor;
            var description=resource is not null&&FileExists(resource)?source!.Description:null;
            // An unfiltered path can be absent from the player graph because of access rules.
            if(description is not null&&PrefabLaneTopology.Reaches(prefab,description,entry.Uid,exit.Uid))continue;
            var definition=resource is null?$"model {prefab.Model}":resource;
            throw new InvalidDataException($"Prefab {uid:X16} ({definition}) has no native lane path for SDK passage {entry.Uid:X16} to {exit.Uid:X16}.");
        }
    }

    private sealed class SupplementMap(NativeMap? basis,SectorReadEvidence evidence,bool regionsOnly):NativeMap
    {
        private SectorCoordinate sector;
        internal CompanyOwnershipEvidence Ownership { get; } = new();
        internal HashSet<ulong> DiscardedItems { get; } = [];

        protected override void OnSectorLoading(Sector sector,int current,int total)
        {
            this.sector=sector.Coordinate;
            evidence.Begin(this.sector);
            base.OnSectorLoading(sector,current,total);
        }
        protected override bool PostProcessItem(MapItem item)
        {
            if(!regionsOnly)Ownership.Record(item,sector);
            if(basis?.MapItems.ContainsKey(item.Uid)==true)return false;
            if(regionsOnly)return item is CityArea or TrafficArea;
            // TruckLib calls this after the entire native data payload is read.
            switch(item)
            {
                case Road road:
                    road.Left.Terrain=null;road.Right.Terrain=null;
                    return true;
                case Prefab prefab:
                    foreach(var node in prefab.PrefabNodes)node.Terrain=null;
                    return true;
                case TruckLib.ScsMap.Model { ModelHookups: true }:
                case Sign or Company or CityArea or TrafficArea or Ferry:
                    return true;
                case Compound compound when LoadedMapItems.RetainSupplementSources(compound):
                    return true;
                default:
                    DiscardedItems.Add(item.Uid);
                    return false;
            }
        }
    }
}

internal sealed record MapWindowReadiness(IReadOnlyList<SectorCoordinate> Empty);
