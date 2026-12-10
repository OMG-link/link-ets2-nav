using System.Diagnostics;
using System.Text.Json;
using LinkEts2Nav.Map;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Probe;

internal static class TollStationAudit
{
    internal static int Run(string[] args)
    {
        if (args.Contains("--help") || args.Length is < 2 or > 3)
        {
            Console.WriteLine("用法：audit-toll-stations <ETS2 安装目录> <报告.json> [game.log.txt]");
            return args.Contains("--help") ? 0 : 2;
        }
        try { return Scan(args); }
        catch (Exception error)
        {
            Console.Error.WriteLine($"收费站预制件检查失败。{error}");
            return 1;
        }
    }

    private static int Scan(string[] args)
    {
        string root = Path.GetFullPath(args[0]);
        var version = FileVersionInfo.GetVersionInfo(Path.Combine(root,"bin","win_x64","eurotrucks2.exe"));
        var archives = args.Length==3?TrafficSignalAudit.MountedArchives(root,args[2],version):OfficialArchiveMount.FindInstalledArchives(root);
        using var mount = new OfficialArchiveMount(archives);
        using var data = new GameDataManager(mount.FileSystem);
        using var evidence = new SectorReadEvidence();
        var sectors = mount.FileSystem.GetFiles("/map/europe").Where(path=>Path.GetExtension(path)==".base")
            .Select(Sector.SectorCoordsFromSectorFilePath).Distinct().ToArray();
        if (sectors.Length==0) throw new InvalidDataException("The mounted archives do not contain the European map.");
        var map = new InventoryMap(evidence);
        map.Read("/map/europe.mbd",mount.FileSystem,sectors);
        evidence.End();
        var prefabs = LoadedMapItems.Enumerate(map.MapItems.Values).OfType<Prefab>().DistinctBy(prefab=>prefab.Uid).OrderBy(prefab=>prefab.Uid).ToArray();
        var missing = new List<string>();
        var named = new List<Placement>();
        var directoryOnly = new List<Placement>();
        foreach(var prefab in prefabs)
        {
            string uid=prefab.Uid.ToString("X16");
            string model=prefab.Model.ToString();
            var resource=data.World.Prefabs.GetValueOrDefault(model)?.Descriptor;
            if(string.IsNullOrWhiteSpace(resource)){missing.Add($"{uid} ({model})");continue;}
            var record=new Placement(uid,model,resource);
            if(TollStationRoutePlanner.IsTollStation(resource))named.Add(record);
            else if(resource.Split('/').SkipLast(1).Any(part=>part.Equals("tollgate",StringComparison.OrdinalIgnoreCase)))
                directoryOnly.Add(record);
        }

        var failures=evidence.Failures.Select(pair=>$"{pair.Key}: {pair.Value}")
            .Concat(sectors.Except(map.Sectors.Keys).Select(sector=>$"Unread sector {sector}")).ToList();
        foreach(string resource in new[]{"tollgate_storebaeltsbroen_poc.ppd","weigh_station_small_tr_blke.ppd","weigh_station_tr_blke.ppd"})
        {
            bool toll=resource=="tollgate_storebaeltsbroen_poc.ppd";
            var expected=toll?named:directoryOnly;
            if(!expected.Any(item=>Path.GetFileName(item.Resource)==resource))
                failures.Add($"Expected {resource} in {(toll?"toll station":"directory-only")} findings.");
        }
        var report=new
        {
            GameVersion=version.FileVersion, Archives=archives.Select(Path.GetFileName), SectorCount=sectors.Length,
            PrefabCount=prefabs.Length, NamedPlacements=named, DirectoryOnlyPlacements=directoryOnly, MissingDefinitions=missing, Failures=failures
        };
        string output=Path.GetFullPath(args[1]);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.WriteAllText(output,JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine($"检查 {prefabs.Length} 个预制件，名称命中 {named.Count} 个，仅目录命中 {directoryOnly.Count} 个，缺定义或失败 {missing.Count+failures.Count} 个。");
        return missing.Count==0&&failures.Count==0?0:1;
    }

    private sealed record Placement(string Uid,string Model,string Resource);

    private sealed class InventoryMap(SectorReadEvidence evidence) : TruckLib.ScsMap.Map
    {
        protected override void OnSectorLoading(Sector sector,int index,int total)=>evidence.Begin(sector.Coordinate);

        protected override bool PostProcessItem(MapItem item)
        {
            if(item is Prefab prefab)
            {
                foreach(var node in prefab.PrefabNodes)node.Terrain=null;
                return true;
            }
            return item is Compound;
        }
    }
}
