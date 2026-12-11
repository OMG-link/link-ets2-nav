using System.Diagnostics;
using System.Text.Json;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Probe;

internal static class CompanyOwnershipAudit
{
    internal static int Run(string[] args)
    {
        if (args.Contains("--help") || args.Length != 2 && args.Length != 4)
        {
            Console.WriteLine("用法：audit-company-ownership <ETS2 安装目录> <报告.json> [--game-log 文件]");
            return args.Contains("--help") ? 0 : 2;
        }
        try
        {
            string game = Path.GetFullPath(args[0]);
            var archives = args.Length == 2
                ? OfficialArchiveMount.FindInstalledArchives(game)
                : args[2] == "--game-log"
                    ? TrafficSignalAudit.MountedArchives(game, args[3],
                        FileVersionInfo.GetVersionInfo(Path.Combine(game, "bin", "win_x64", "eurotrucks2.exe")))
                    : throw new ArgumentException($"未知参数 {args[2]}。");
            using var mount = new OfficialArchiveMount(archives);
            using var data = GameDataManager.FromMountedArchives(mount, gamePath: game);
            var scan = data.ScanCompanyOwnership(CancellationToken.None);
            var report = new
            {
                GameVersion = data.GameBuild,
                Archives = mount.ArchivePaths.Select(Path.GetFileName),
                scan.Sectors,
                scan.Relationships,
                Failures = scan.Failures.Select(failure => new
                {
                    CompanyUid = $"{failure.CompanyUid:X16}",
                    CompanySector = CompanyOwnershipFailure.Sector(failure.CompanySector),
                    PrefabUid = failure.PrefabUid is {} uid ? $"{uid:X16}" : null,
                    PrefabSector = CompanyOwnershipFailure.Sector(failure.PrefabSector)
                })
            };
            string output = Path.GetFullPath(args[1]);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllText(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"扫描 {scan.Sectors} 个区块、{scan.Relationships} 条公司归属，发现 {scan.Failures.Count} 条异常。");
            foreach (var failure in scan.Failures) Console.Error.WriteLine(failure);
            return scan.Failures.Count == 0 ? 0 : 1;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"公司归属离线检查失败。{error}");
            return 1;
        }
    }
}
