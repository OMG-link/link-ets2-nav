using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Probe;

internal static class NativeLaneTracingAudit
{
    internal static int Run(string[] args)
    {
        if(args.Contains("--help")||args.Length<2)
        {
            Console.WriteLine("用法：audit-native-lane-tracing <ETS2 安装目录> <报告.json> [--game-log 文件] [--sector X,Z]...");
            return args.Contains("--help")?0:2;
        }
        try { return Scan(args); }
        catch(Exception error)
        {
            Console.Error.WriteLine($"原生车道追踪审计失败。{error}");
            return 1;
        }
    }

    private static int Scan(string[] args)
    {
        string root=Path.GetFullPath(args[0]);
        string? gameLog=null;
        var selected=new HashSet<SectorCoordinate>();
        for(int i=2;i<args.Length;i+=2)
        {
            if(i+1>=args.Length)throw new ArgumentException($"缺少 {args[i]} 的值。");
            if(args[i]=="--game-log"&&gameLog is null)gameLog=args[i+1];
            else if(args[i]=="--sector")
            {
                var coordinates=args[i+1].Split(',');
                if(coordinates.Length!=2)throw new ArgumentException("区块请使用 X,Z 格式。");
                selected.Add(new(int.Parse(coordinates[0],CultureInfo.InvariantCulture),int.Parse(coordinates[1],CultureInfo.InvariantCulture)));
            }
            else throw new ArgumentException($"未知参数 {args[i]}。");
        }
        var archives=gameLog is null?OfficialArchiveMount.FindInstalledArchives(root)
            :TrafficSignalAudit.MountedArchives(root,gameLog,FileVersionInfo.GetVersionInfo(Path.Combine(root,"bin","win_x64","eurotrucks2.exe")));
        using var mount=new OfficialArchiveMount(archives);
        using var data=GameDataManager.FromMountedArchives(mount,gamePath:root);
        var sectors=data.GetFiles(data.MapPath[..^4]).Where(path=>Path.GetExtension(path)==".base")
            .Select(Sector.SectorCoordsFromSectorFilePath).Distinct().Where(sector=>selected.Count==0||selected.Contains(sector))
            .OrderBy(sector=>sector.X).ThenBy(sector=>sector.Z).ToArray();
        if(sectors.Length==0||selected.Except(sectors).Any())throw new InvalidDataException("未找到指定的地图区块。");
        var failures=new HashSet<string>(StringComparer.Ordinal);
        var traced=new HashSet<ulong>();
        var traceEnds=new Dictionary<NativeLaneTraceEnd,int>();
        int traceCount=0,pendingCount=0,noPlayerPorts=0;
        data.Prepare();
        foreach(var batch in sectors.Chunk(48))
        {
            var map=data.ReadWindow(batch);
            if(batch.Except(map.Sectors.Keys).Any())throw new InvalidDataException("有地图区块未成功读取。");
            var sources=map.MapItems.Values.OfType<Prefab>().Where(prefab=>prefab.Nodes.All(node=>node is Node))
                .Select(prefab=>(Instance:prefab,Resource:data.World.Prefabs[prefab.Model.ToString()].Descriptor))
                .Select(item=>(item.Instance,item.Resource,Descriptor:data.GetPrefabNavigationDescription(item.Instance,item.Resource))).ToArray();
            var usable=sources.Where(item=>item.Descriptor is not null).ToArray();
            var seams=data.LaneSeams(map);
            var rules=data.TrafficDefinitions;
            var access=PrefabPlayerAccessWindow.Build(usable.Select(item=>new PrefabPermissionSource(item.Instance,item.Descriptor!)),
                rules.RoadLanePlayerAccess,rules.RoadPlayerAccess,rules.RulePlayerAccess,new GameMapData(map).ConnectedItems,seams:seams);
            var rings=new RoundaboutMapIndex();
            foreach(var item in usable)
            {
                var projected=access[item.Instance.Uid];
                if(!TollStationRoutePlanner.IsTollStation(item.Resource))rings.AddPrefab(item.Instance,projected,item.Resource);
                try
                {
                    var native=data.GetPrefabNavigation(item.Instance,item.Resource,item.Descriptor!,projected.Descriptor,projected.CacheKey).Geometry;
                    if(native is null||!traced.Add(item.Instance.Uid))continue;
                    if(native.Inputs.Count==0&&native.Outputs.Count==0)
                    {
                        noPlayerPorts++;
                        continue;
                    }
                    var tracer=new NativeLaneIdentityTracer(native);
                    foreach(var port in native.Inputs)Check(port,tracer.FromInput(port.NodeUid,port.Slot),native.Outputs,false);
                    foreach(var port in native.Outputs)Check(port,tracer.FromOutput(port.NodeUid,port.Slot),native.Inputs,true);

                    void Check(NativeLanePort origin,NativeLaneIdentityTrace trace,IReadOnlyList<NativeLanePort> destinations,bool reverse)
                    {
                        traceCount++;
                        traceEnds[trace.End]=traceEnds.GetValueOrDefault(trace.End)+1;
                        bool valid=trace.CurveIndices.Count>0&&trace.CurveIndices[0]==origin.CurveIndex&&trace.End switch
                        {
                            NativeLaneTraceEnd.Port=>trace.Port is {} port&&destinations.Contains(port)&&port.CurveIndex==trace.CurveIndices[^1],
                            NativeLaneTraceEnd.MergeDeath=>!reverse&&trace is { Point.Kind:LaneContinuityPointKind.Merge,Branch.Role:LaneContinuityRole.Dead }
                                &&trace.Branch.CurveIndex==trace.CurveIndices[^1],
                            NativeLaneTraceEnd.SplitBirth=>reverse&&trace is { Point.Kind:LaneContinuityPointKind.Split,Branch.Role:LaneContinuityRole.Newborn }
                                &&trace.Branch.CurveIndex==trace.CurveIndices[^1],
                            NativeLaneTraceEnd.NoMainContinuation=>trace.Point is {} point&&point.SharedCurveIndex==trace.CurveIndices[^1]
                                &&point.Branches.All(branch=>branch.Role!=LaneContinuityRole.Survivor),
                            NativeLaneTraceEnd.InternalEnd or NativeLaneTraceEnd.Cycle=>trace.Port is null,
                            _=>false
                        };
                        if(!valid)failures.Add($"Prefab {native.PrefabUid:X16}, node {origin.NodeUid:X16}, slot {origin.Slot}: inconsistent {trace.End} trace.");
                    }
                }
                catch(NavigationContractException error) { failures.Add($"Prefab {item.Instance.Uid:X16}: {error.Message}"); }
            }
            foreach(var road in map.MapItems.Values.OfType<Road>())rings.AddRoad(road,rules);
            rings.BuildNewSectors(batch,default,uid=>GameDataManager.DescribeMissingNativeObjects(map,uid),seams);
            foreach(var (owner,boundaries) in rings.PendingComponents)
            foreach(var boundary in boundaries)
            {
                pendingCount++;
                if(boundary.Issue.Keys.Any(key=>key.Kind switch
                {
                    MapObjectKind.Item=>map.MapItems.ContainsKey(key.Uid),
                    MapObjectKind.Node=>map.Nodes.TryGetValue(key.Uid,out var node)&&node is Node,
                    _=>true
                }))
                    failures.Add($"Roundabout component {owner:X16}, boundary {boundary.NodeUid:X16}: lookup keys do not identify missing native objects.");
            }
            Console.WriteLine($"已核对 {traced.Count} 个预制件、{traceCount} 条原生追踪和 {pendingCount} 条环岛待检测边界。");
        }
        string output=Path.GetFullPath(args[1]);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.WriteAllText(output,JsonSerializer.Serialize(new
        {
            GameVersion=data.GameBuild,Archives=archives.Select(Path.GetFileName),Sectors=sectors.Length,
            Prefabs=traced.Count,NoPlayerPorts=noPlayerPorts,Traces=traceCount,Ends=traceEnds,PendingBoundaries=pendingCount,
            Failures=failures.Order()
        },new JsonSerializerOptions{WriteIndented=true}));
        return failures.Count==0?0:1;
    }
}
