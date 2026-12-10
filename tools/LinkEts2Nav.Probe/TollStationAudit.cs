using System.Diagnostics;
using System.Text.Json;
using LinkEts2Nav.Map;
using TruckLib;
using TruckLib.HashFs;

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
        var prefabs = ReadPrefabPaths(archives);
        if (prefabs.Length == 0)
            throw new InvalidDataException("The selected archives contain no PPD files.");

        var named = new List<string>();
        var directoryOnly = new List<string>();
        foreach (string resource in prefabs)
        {
            if (TollStationRoutePlanner.IsTollStation(resource))
                named.Add(resource);
            else if (resource.Split('/').SkipLast(1).Any(part => part.Equals("tollgate",StringComparison.OrdinalIgnoreCase)))
                directoryOnly.Add(resource);
        }

        var failures = new List<string>();
        foreach(string resource in new[]{"tollgate_storebaeltsbroen_poc.ppd","weigh_station_small_tr_blke.ppd","weigh_station_tr_blke.ppd"})
        {
            bool toll=resource=="tollgate_storebaeltsbroen_poc.ppd";
            var expected=toll?named:directoryOnly;
            if(!expected.Any(item=>Path.GetFileName(item)==resource))
                failures.Add($"Expected {resource} in {(toll?"toll station":"directory-only")} findings.");
        }
        var report=new
        {
            GameVersion=version.FileVersion, Archives=archives.Select(Path.GetFileName), PrefabResourceCount=prefabs.Length,
            NamedResources=named, DirectoryOnlyResources=directoryOnly, Failures=failures
        };
        string output=Path.GetFullPath(args[1]);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.WriteAllText(output,JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine($"检查 {prefabs.Length} 份 PPD，名称命中 {named.Count} 份，仅目录命中 {directoryOnly.Count} 份，验收失败 {failures.Count} 项。");
        return failures.Count==0?0:1;
    }

    private static string[] ReadPrefabPaths(IReadOnlyList<string> archives)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (string archive in archives)
        {
            using var reader = HashFsReader.Open(archive);
            if (!((IFileSystem)reader).DirectoryExists("/")) continue;
            var pending = new Stack<string>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            pending.Push("/");
            while (pending.TryPop(out string? directory))
            {
                if (!visited.Add(directory)) continue;
                var listing = reader.GetDirectoryListing(directory);
                foreach (string file in listing.Files)
                    if (file.EndsWith(".ppd",StringComparison.OrdinalIgnoreCase)) paths.Add(file);
                foreach (string child in listing.Subdirectories) pending.Push(child);
            }
        }
        return paths.Order(StringComparer.Ordinal).ToArray();
    }
}
