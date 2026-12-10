using System.Numerics;
using System.Text.Json;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Probe;

internal static class TransportStationAudit
{
    private sealed record ConnectionResult(string Source,string Target,bool? Train,Vector3? Activation,Vector3? Unload,
        int? DepartureAreas,int? ArrivalAreas,string? Failure);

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
            var definitions = FerryJourneyIndex.ReadOfficialConnections(data, default);
            var index = data.ReadTransportStations(default);
            return Run(index, definitions, args[1], GameDataManager.ReadGameVersion(args[0]),
                mount.ArchivePaths.Select(Path.GetFileName).ToArray());
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"运输站点检查失败：{error.Message}");
            return 1;
        }
    }

    internal static int Run(FerryJourneyIndex index,IReadOnlyList<(string From,string To)> definitions,
        string output,string gameVersion,IReadOnlyList<string?> archives)
    {
        var directed=index.DirectedLinks.ToDictionary(link=>(link.Source.Id,link.Target.Id));
        var results=definitions.Select(definition=>
        {
            if(!directed.TryGetValue(definition,out var link))
                return new ConnectionResult(definition.From,definition.To,null,null,null,null,null,
                    index.ConnectionIssues.FirstOrDefault(issue=>issue.StartsWith($"{definition.From} -> {definition.To}:",StringComparison.Ordinal))
                    ??"Official connection is missing from the position confirmation index.");
            string? failure=null;
            try
            {
                var source=index.StationAt(link.Source.Position,arriving:false);
                var target=index.StationAt(link.Target.UnloadPosition,arriving:true);
                if(source!=link.Source||target!=link.Target||
                    index.MatchTransfer(link.Source.Position,link.Target.UnloadPosition)!=link)
                    failure=$"Expected {definition.From} -> {definition.To}, resolved {source?.Id??"none"} -> {target?.Id??"none"}.";
            }
            catch(NavigationContractException error){failure=error.Message;}
            return new ConnectionResult(definition.From,definition.To,link.Source.Train,link.Source.Position,link.Target.UnloadPosition,
                link.Source.Areas.Count,link.Target.Areas.Count,failure);
        }).ToArray();
        int failed=results.Count(result=>result.Failure is not null);
        output=Path.GetFullPath(output);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        using var report=File.Create(output);
        JsonSerializer.Serialize(report,new
        {
            gameVersion,archives,stations=index.Ports.Count,checkedConnections=results.Length,failed,results
        },new JsonSerializerOptions{WriteIndented=true,IncludeFields=true,PropertyNamingPolicy=JsonNamingPolicy.CamelCase});
        Console.WriteLine($"运输站点检查：{results.Length} 条有向连接，{failed} 条失败。");
        return results.Length>0&&failed==0?0:1;
    }
}
