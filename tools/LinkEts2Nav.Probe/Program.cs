using System.Globalization;
using System.Numerics;
using System.Text.Json;
using LinkEts2Nav.Map;
using LinkEts2Nav.Probe;
using LinkEts2Nav.Runtime;
using TruckLib.Sii;

if (args.FirstOrDefault() == "replay")
    return ReplayCommand.Run(args[1..], Console.Out, Console.Error);
if (args.FirstOrDefault() == "audit-road-navigation")
    return RoadNavigationAudit.Run(args[1..]);
if (args.FirstOrDefault() == "audit-camera-associations")
    return CameraAssociationAudit.Run(args[1..]);
if (args.FirstOrDefault() == "audit-sign-associations")
    return SignAssociationAudit.Run(args[1..]);
if (args.FirstOrDefault() == "audit-border-stations")
    return BorderStationAudit.Run(args[1..]);
if (args.FirstOrDefault() == "audit-company-ownership")
    return CompanyOwnershipAudit.Run(args[1..]);
if (args.FirstOrDefault() == "audit-native-lane-tracing")
    return NativeLaneTracingAudit.Run(args[1..]);
if (args.FirstOrDefault() == "audit-toll-stations")
    return TollStationAudit.Run(args[1..]);
if (args.FirstOrDefault() == "audit-traffic-signals")
    return TrafficSignalAudit.Run(args[1..]);
if (args.FirstOrDefault() == "audit-local-merge-paths")
    return LocalMergePathAudit.Run(args[1..]);
if (args.FirstOrDefault() == "audit-prefab-lane-seams")
    return PrefabLaneSeamAudit.Run(args[1..]);
if (args.FirstOrDefault() == "audit-transport-stations")
    return TransportStationAudit.Run(args[1..]);

if (args.FirstOrDefault() == "audit-junction-lanes")
    return JunctionV3Audit.Run(args.Skip(1).ToArray(), Console.Out, Console.Error);
if (args.FirstOrDefault() == "audit-junction-lanes-v21")
    return JunctionLaneAudit.Run(args[1..], Console.Out, Console.Error);

if (args.Length == 0 || args.Contains("--help"))
{
    Console.WriteLine("\u6d4b\u901f\u63a2\u5934\u8986\u76d6\u5ba1\u8ba1\uff1aaudit-camera-associations --help");
    Console.WriteLine("Usage: LinkEts2Nav.Probe --game-path <ETS2 directory> --x <world X> --z <world Z> [--radius 1000] [--game-log <game.log.txt>] [--archive <name.scs> ...] [--inspect-model <virtual PMG path>]");
    Console.WriteLine("City names: --game-path <ETS2 directory> --export-city-names <UTF8 file> [--country iceland] [--game-log <game.log.txt>].");
    Console.WriteLine("Map place-name inventory: --game-path <directory> --export-map-names <output directory> [--game-log <game.log.txt>].");
    Console.WriteLine("Company definitions only: --game-path <directory> --export-company-names <output directory> [--game-log <game.log.txt>].");
    Console.WriteLine("Mileage target definitions only: --game-path <directory> --export-mileage-targets <output directory> [--game-log <game.log.txt>].");
    Console.WriteLine("SVG: --game-path <ETS2 directory> --prefab-svg <virtual .ppd path> --output <file.svg> [--game-log <game.log.txt>]");
    Console.WriteLine("路线检查：--game-path <目录> --check-routes <条数> --output <报告.json>");
    Console.WriteLine("抽样时指定 --seed <整数>，可用 --write-route-cache <文件> 保存本次回放输入。");
    Console.WriteLine("用 --read-route-cache <文件> 复跑现有输入，省略 --seed。缓存与报告必须使用不同路径。");
    Console.WriteLine("用 --verify-station-start 对含运输的路线额外从出发站点开始回放，省略 SDK 运输事件。");
    Console.WriteLine("地图加载对照：--check-routes <条数> --compare-map-loading --read-route-cache <文件> --output <报告.json>。");
    Console.WriteLine("语音预合成 V2：--speech-v2-budget 字或单词数 [--speech-v2-pack DIR|default --speech-v2-host DIR --speech-v2-config FILE --speech-v2-keys FILE --speech-v2-confirm yes --speech-v2-existing reuse|replace --speech-v2-overwrite-unknown yes]。");
    Console.WriteLine("Speech V1: --speech-v1-budget <max characters/words> [--speech-v1-pack DIR|default --speech-v1-host DIR --speech-v1-config FILE --speech-v1-keys FILE --speech-v1-confirm yes --speech-v1-existing reuse|replace --speech-v1-overwrite-unknown yes].");
    Console.WriteLine("Replay regression fixtures: replay --help");
    Console.WriteLine("Official map junction lane audit: audit-junction-lanes --help");
    Console.WriteLine("局部合流路径检查：audit-local-merge-paths --help");
    Console.WriteLine("标牌组件关联审计：audit-sign-associations --help");
    Console.WriteLine("道路导航数据审计：audit-road-navigation --help");
    Console.WriteLine("公司归属区块审计：audit-company-ownership --help");
    Console.WriteLine("运输站点审计：audit-transport-stations --help");
    Console.WriteLine("--no-sign-cache 跳过现有标牌关联缓存，强制重建并写入新缓存。");
    Console.WriteLine("Reads local game archives only; does not start ETS2 or ETS2LA. Default mounts installed official archives, not the active profile. Explicit --archive order is highest priority first.");
    return 0;
}

OfficialArchiveMount? mounted = null;
try
{
    var options = new Dictionary<string, string>(StringComparer.Ordinal);
    var archives = new List<string>();
    bool noSignCache = false;
    bool verifyStationStart = false;
    bool compareMapLoading = false;
    bool speechV2 = args.Any(arg => arg.StartsWith("--speech-v2-", StringComparison.Ordinal));
    if (speechV2 && args.Any(arg => arg.StartsWith("--speech-v1-", StringComparison.Ordinal)))
        throw new ArgumentException("Use one speech generation version per invocation.");
    for (int i = 0; i < args.Length;)
    {
        string option = args[i++];
        if (option.StartsWith("--speech-v2-", StringComparison.Ordinal))
            option = "--speech-v1-" + option["--speech-v2-".Length..];
        if (option == "--no-sign-cache")
        {
            if (noSignCache) throw new ArgumentException($"Repeated option {option}");
            noSignCache = true;
            continue;
        }
        if (option == "--compare-map-loading")
        {
            if (compareMapLoading) throw new ArgumentException($"参数 {option} 重复。");
            compareMapLoading = true;
            continue;
        }
        if (option == "--verify-station-start")
        {
            if (verifyStationStart) throw new ArgumentException($"Repeated option {option}");
            verifyStationStart = true;
            continue;
        }
        if (i == args.Length) throw new ArgumentException($"Missing value after {option}");
        string value = args[i++];
        if (option == "--archive") archives.Add(value);
        else if (option is "--game-path" or "--x" or "--z" or "--radius" or "--game-log" or "--inspect-model" or "--prefab-svg" or "--output" or "--export-city-names" or "--country" or "--export-map-names" or "--export-company-names" or "--export-mileage-targets" or "--check-routes" or "--seed"
            or "--write-route-cache" or "--read-route-cache" or "--speech-v1-budget" or "--speech-v1-pack" or "--speech-v1-keys" or "--speech-v1-host" or "--speech-v1-config" or "--speech-v1-confirm" or "--speech-v1-existing" or "--speech-v1-overwrite-unknown")
        {
            if (!options.TryAdd(option, value)) throw new ArgumentException($"Repeated option {option}");
        }
        else throw new ArgumentException($"Unknown option {option}");
    }
    string Required(string key) => options.TryGetValue(key, out var value) ? value : throw new ArgumentException($"Missing {key}");
    float Number(string text) => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
        && float.IsFinite(value) ? value : throw new ArgumentException($"Invalid coordinate/distance: {text}");
    string root = Path.GetFullPath(Required("--game-path"));
    bool inventoryMode = options.ContainsKey("--export-map-names")||options.ContainsKey("--export-company-names")||options.ContainsKey("--export-mileage-targets");
    bool cityMode = options.TryGetValue("--export-city-names", out string? cityOutput);
    bool svgMode = options.TryGetValue("--prefab-svg", out string? prefabSvg);
    bool inspectModel = options.TryGetValue("--inspect-model", out string? modelPath);
    bool fixedRouteCount = options.TryGetValue("--check-routes", out var routeCount);
    if (verifyStationStart && !fixedRouteCount) throw new ArgumentException("--verify-station-start 需要 --check-routes。");
    string? readCache = options.GetValueOrDefault("--read-route-cache");
    string? writeCache = options.GetValueOrDefault("--write-route-cache");
    string? cachePath = readCache ?? writeCache;
    if (compareMapLoading && (!fixedRouteCount || readCache is null || verifyStationStart))
        throw new ArgumentException("--compare-map-loading 需要 --check-routes、--read-route-cache 和 --output，且不支持 --verify-station-start。");
    if (cachePath is not null && !fixedRouteCount) throw new ArgumentException("路线缓存选项仅用于 --check-routes。");
    if (readCache is not null && writeCache is not null) throw new ArgumentException("请选择读取路线缓存或写入路线缓存。");
    if (readCache is not null && options.ContainsKey("--seed")) throw new ArgumentException("读取路线缓存时使用缓存中的种子，请省略 --seed。");
    if (cachePath is not null && string.Equals(Path.GetFullPath(cachePath), Path.GetFullPath(Required("--output")),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        throw new ArgumentException("路线缓存和检查报告必须使用不同路径。");
    bool speechV1 = options.ContainsKey("--speech-v1-budget");
    bool routeMode = fixedRouteCount || speechV1;
    if (fixedRouteCount && speechV1) throw new ArgumentException("Choose either --check-routes or --speech-v1-budget.");
    if (options.Keys.Any(key => key.StartsWith("--speech-v1-", StringComparison.Ordinal)) && !speechV1)
        throw new ArgumentException("Speech V1 options require --speech-v1-budget.");
    if (!options.ContainsKey("--speech-v1-pack") && options.Keys.Any(key => key.StartsWith("--speech-v1-", StringComparison.Ordinal)
        && key != "--speech-v1-budget"))
        throw new ArgumentException("Speech pack options require --speech-v1-pack DIR|default.");
    if(options.ContainsKey("--seed") && !routeMode) throw new ArgumentException("--seed requires a route sampling mode.");
    if(new[]{cityMode,svgMode,inspectModel,routeMode,options.ContainsKey("--export-map-names"),options.ContainsKey("--export-company-names"),options.ContainsKey("--export-mileage-targets")}.Count(v=>v)>1)
        throw new ArgumentException("Choose one geometry, model or name-export mode.");
    if(options.ContainsKey("--country")&&!cityMode)throw new ArgumentException("--country is only for city-name export.");
    if (routeMode && new[] { "--x", "--z", "--radius" }.Any(options.ContainsKey))
        throw new ArgumentException("Random route sampling uses the entire mounted map; omit --x, --z and --radius.");
    float x = Number(routeMode || inspectModel || svgMode || cityMode || inventoryMode ? options.GetValueOrDefault("--x", "0") : Required("--x"));
    float z = Number(routeMode || inspectModel || svgMode || cityMode || inventoryMode ? options.GetValueOrDefault("--z", "0") : Required("--z"));
    float radius = Number(options.GetValueOrDefault("--radius", "1000"));
    if (radius <= 0 || radius > 4000) throw new ArgumentException("Radius must be greater than 0 and at most 4000 metres.");
    if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
    if (options.TryGetValue("--game-log", out string? logPath))
    {
        if (archives.Count > 0) throw new ArgumentException("--game-log and --archive are mutually exclusive.");
        using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        mounted = OfficialArchiveMount.FromGameLog(root, reader.ReadToEnd().Split('\n'));
    }
    else
    {
        if (archives.Count == 0) archives.AddRange(OfficialArchiveMount.FindInstalledArchives(root));
        else for (int i = 0; i < archives.Count; i++) archives[i] = Path.GetFullPath(archives[i], root);
        mounted = new OfficialArchiveMount(archives);
    }
    var fs = mounted.FileSystem;
    GameDataManager CreateScanData() => GameDataManager.FromMountedArchives(mounted, forceSignCacheRebuild: noSignCache, gamePath: root);
    if (compareMapLoading)
    {
        int count = int.Parse(routeCount!, CultureInfo.InvariantCulture);
        if (count <= 0) throw new ArgumentException("--check-routes 必须大于零。");
        RouteCacheRequest input;
        using (var data = CreateScanData())
            input = new(readCache!, data.GetStrictIdentity(), Read: true);
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, signal) =>
        {
            signal.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            return RouteMapLoadingAudit.Run(
                () => GameDataManager.FromMountedArchives(mounted, gamePath: root), CreateScanData,
                input, count, Required("--output"), stop.Token);
        }
        finally { Console.CancelKeyPress -= cancel; }
    }
    if (routeMode)
    {
        int seed = readCache is null ? int.Parse(Required("--seed"), CultureInfo.InvariantCulture) : 0;
        using var data = CreateScanData();
        string version = data.GameBuild;
        var mount = new RandomRouteAudit.Mount(version, mounted.ArchivePaths.Select(Path.GetFileName).ToArray()!,
            mounted.ActiveModPaths.Select(Path.GetFileName).ToArray()!);
        if (speechV1) return SpeechV1Audit.Run(new MapWindowScanner(data), mount, seed, Required("--output"), options, speechV2);
        int count = int.Parse(routeCount!, CultureInfo.InvariantCulture);
        if (count <= 0) throw new ArgumentException("--check-routes must be positive.");
        var cache = cachePath is null ? null : new RouteCacheRequest(cachePath,
            data.GetStrictIdentity(), readCache is not null);
        return RandomRouteAudit.Run(new MapWindowScanner(data), mount, count, seed, Required("--output"), cache: cache,
            verifyStationStart: verifyStationStart);
    }
    if(options.TryGetValue("--export-mileage-targets",out var mileageOutput)){MapNameExporter.ExportMileageTargets(fs,mileageOutput);return 0;}
    if(options.TryGetValue("--export-company-names",out var companyOutput)){MapNameExporter.ExportCompanies(fs,companyOutput);return 0;}
    if(inventoryMode) { MapNameExporter.Export(fs,options["--export-map-names"]); return 0; }
    if (cityMode)
    {
        if (svgMode || inspectModel) throw new ArgumentException("City export cannot be combined with geometry modes.");
        CityNameExporter.Export(fs, cityOutput!, options.GetValueOrDefault("--country"));
        return 0;
    }
    if (options.ContainsKey("--country")) throw new ArgumentException("--country is only for city-name export.");
    if (svgMode)
    {
        if(inspectModel)throw new ArgumentException("--prefab-svg and --inspect-model are mutually exclusive.");
        string svgOutput=Path.GetFullPath(Required("--output"));
        var descriptor=TruckLib.Models.Ppd.PrefabDescriptor.Open(prefabSvg!,fs);
        Directory.CreateDirectory(Path.GetDirectoryName(svgOutput)!);
        PrefabSvgExporter.Write(descriptor,prefabSvg!,svgOutput);
        Console.WriteLine($"SVG saved: {svgOutput} ({descriptor.Nodes.Count} control nodes, {descriptor.NavCurves.Count} curves)");
        return 0;
    }
    if (inspectModel)
    {
        var definitions = new Dictionary<string, (float MeasurementDistance, bool ReverseDirection)>();
        foreach (var path in fs.GetFiles("/unit/hookup/").Where(p => p.EndsWith(".sii", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var unit in SiiFile.Open(path, fs).Units)
            {
                if (unit.Class != "speed_camera") continue;
                float distance = unit.Attributes.TryGetValue("measurement_distance", out var value)
                    ? Convert.ToSingle((object)value, CultureInfo.InvariantCulture) : 0;
                bool reverse = unit.Attributes.TryGetValue("reverse_direction", out var reversed) && Convert.ToBoolean((object)reversed, CultureInfo.InvariantCulture);
                definitions[unit.Name] = (distance, reverse);
            }
        }
        using var stream = fs.Open(modelPath!);
        var locators = PmgLocatorReader.Read(stream, definitions);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            modelPath, profileResolved = mounted.ProfileResolved,
            locators = locators.Select(l => new
            {
                l.Name, l.Hookup, l.MeasurementDistance, l.ReverseDirection, l.PartIndex, l.Scale,
                position = new { l.Position.X, l.Position.Y, l.Position.Z },
                rotation = new { l.Rotation.X, l.Rotation.Y, l.Rotation.Z, l.Rotation.W }
            })
        }, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }
    using var scanData = CreateScanData();
    var scanner = new MapWindowScanner(scanData);
    // TruckLib emits sector diagnostics to stdout. Keep machine-readable results clean.
    var output = Console.Out;
    NearbyMapSnapshot snapshot;
    try
    {
        Console.SetOut(Console.Error);
        scanData.PrepareAssociationIndexes(CancellationToken.None, Console.Error.WriteLine);
        snapshot = scanner.ReadNearby(new Vector3(x, 0, z), radius);
    }
    finally { Console.SetOut(output); }
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        profileResolved = mounted.ProfileResolved,
        archivePriority = mounted.ArchivePaths.Select(Path.GetFileName),
        position = new { x, z }, radiusMeters = radius,
        sectors = snapshot.Sectors.Select(s => new { s.X, s.Z }),
        items = snapshot.Map.MapItems.Count,
        companies = snapshot.Companies.Places,
        cameras = snapshot.Cameras.Select(c => new
        {
            c.Id, c.Hookup, c.SourceDescriptor, c.DirectionVerified, c.MeasurementDistanceMeters, c.ReverseDirection,
            c.LocatorName, c.ModelVariant, c.MetadataFingerprint, c.ActivePartVerified,
            locatorRotation = new { c.LocatorRotation.X, c.LocatorRotation.Y, c.LocatorRotation.Z, c.LocatorRotation.W },
            locator = new { c.LocatorPosition.X, c.LocatorPosition.Y, c.LocatorPosition.Z },
            monitoredPosition = new { c.MonitoredPosition.X, c.MonitoredPosition.Y, c.MonitoredPosition.Z },
            travelDirection = new { c.TravelDirection.X, c.TravelDirection.Y, c.TravelDirection.Z }
        }),
        diagnostics = snapshot.Diagnostics
    }, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Probe failed: {ex}");
    return 1;
}
finally
{
    mounted?.Dispose();
}
