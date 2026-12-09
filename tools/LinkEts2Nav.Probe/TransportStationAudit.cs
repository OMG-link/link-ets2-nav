using System.Text.Json;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Probe;

internal static class TransportStationAudit
{
    internal static int Run(string[] args)
    {
        if (args.Length != 2 || args.Contains("--help"))
        {
            Console.WriteLine("用法：audit-transport-stations <游戏目录> <报告.json>");
            return args.Contains("--help") ? 0 : 2;
        }

        try
        {
            using var mount = new OfficialArchiveMount(OfficialArchiveMount.FindInstalledArchives(args[0]));
            using var data = GameDataManager.FromMountedArchives(mount);
            var index = data.ReadTransportStations(default);
            var results = index.DirectedLinks.Select(link =>
            {
                string? failure = null;
                try
                {
                    var source = index.StationAt(link.Source.Position, arriving: false);
                    var target = index.StationAt(link.Target.UnloadPosition, arriving: true);
                    if (source != link.Source || target != link.Target ||
                        index.MatchTransfer(link.Source.Position, link.Target.UnloadPosition) != link)
                        failure = $"Expected {link.Source.Id} -> {link.Target.Id}, resolved {source?.Id ?? "none"} -> {target?.Id ?? "none"}.";
                }
                catch (NavigationContractException error) { failure = error.Message; }
                return new
                {
                    source = link.Source.Id, target = link.Target.Id, train = link.Source.Train,
                    activation = link.Source.Position, unload = link.Target.UnloadPosition,
                    departureAreas = link.Source.Areas.Count, arrivalAreas = link.Target.Areas.Count, failure
                };
            }).ToArray();
            int failed = results.Count(result => result.failure is not null);
            string output = Path.GetFullPath(args[1]);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            using var report = File.Create(output);
            JsonSerializer.Serialize(report, new
            {
                gameVersion = GameDataManager.ReadGameVersion(args[0]),
                archives = mount.ArchivePaths.Select(Path.GetFileName).ToArray(),
                stations = index.Ports.Count, checkedConnections = results.Length,
                excludedDefinitions = index.ConnectionIssues, failed, results
            }, new JsonSerializerOptions { WriteIndented = true, IncludeFields = true });
            Console.WriteLine($"运输站点检查：{results.Length} 条有向连接，{failed} 条失败。");
            return results.Length > 0 && failed == 0 ? 0 : 1;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"运输站点检查失败：{error.Message}");
            return 1;
        }
    }
}
