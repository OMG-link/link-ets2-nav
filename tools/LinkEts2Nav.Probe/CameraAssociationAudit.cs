using System.Text.Json;
using LinkEts2Nav.Map;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Probe;

internal static class CameraAssociationAudit
{
    internal static int Run(string[] args)
    {
        if (args is ["--help"])
        {
            Console.WriteLine("用法：audit-camera-associations <ETS2 安装目录> [报告文件]");
            return 0;
        }
        try
        {
            if (args.Length is < 1 or > 2) throw new ArgumentException("Expected an ETS2 directory and optional report path.");
            AppContext.SetSwitch("LinkEts2Nav.NavigationOnly", true);
            var token = CancellationToken.None;
            using var mount = new OfficialArchiveMount(OfficialArchiveMount.FindInstalledArchives(args[0]));
            using var data = GameDataManager.FromMountedArchives(mount);
            data.Prepare(token);
            var map = SignAssociationMap.Read(data, token, retainCameraSources: true);
            var grid = new SignComponentGrid(map.ReadComponentShapes(token), token);
            var issues = new List<object>();
            var permissions = new Dictionary<ulong, PrefabPlayerProjection>();
            var playerLanes = new Dictionary<ulong, LaneGeometrySample[]>();
            int groups = 0;
            var pairs = CameraComponentAssociations.Build(data, map, grid, token, Console.WriteLine, Inspect);
            var report = new { Map = GameDataManager.ReadGameVersion(args[0]), Sectors = map.Native.Sectors.Count,
                Pairs = pairs.Length, GroupsWithCamera = groups, PartialCoverage = issues.Count, Issues = issues };
            string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, IncludeFields = true });
            if (args.Length == 2) File.WriteAllText(args[1], json);
            else Console.WriteLine(json);
            Console.WriteLine($"Reported partial lane coverage for {issues.Count} of {groups} player passage/camera groups.");
            return 0;

            void Inspect(CameraIdentity identity, CameraObservation camera, MapItem item, CameraLaneCatalog raw)
            {
                if (!playerLanes.TryGetValue(item.Uid, out var candidates))
                {
                    if (item is Prefab prefab)
                    {
                        if (!permissions.ContainsKey(prefab.Uid))
                            foreach (var pair in AssociatedSignProjection.BuildPrefabAccess(data, map.Native.MapItems, [prefab.Uid], token))
                                permissions.TryAdd(pair.Key, pair.Value);
                        candidates = LaneGeometry.PrefabLanes(
                            PrefabPathGeometry.BuildPrefabPassages(prefab, permissions[prefab.Uid].Descriptor)).ToArray();
                    }
                    else candidates = raw.Lanes(item.Uid).Where(lane => lane.PlayerAllowed).ToArray();
                    playerLanes.Add(item.Uid, candidates);
                }
                foreach (var group in candidates.GroupBy(lane => (lane.Passage.StartNodeUid, lane.Passage.EndNodeUid)))
                {
                    var crossings = group.Select(lane => (Lane: lane, Hit: CameraCoverage.FirstEntry(camera, lane, raw.Incoming))).ToArray();
                    if (!crossings.Any(item => item.Hit.HasValue)) continue;
                    groups++;
                    if (crossings.All(item => item.Hit.HasValue)) continue;
                    issues.Add(new
                    {
                        Camera = identity.ToString(), Component = item.Uid.ToString("X16"), Type = item.ItemType.ToString(),
                        Entry = group.Key.StartNodeUid.ToString("X16"), Exit = group.Key.EndNodeUid.ToString("X16"),
                        Center = camera.MonitoredPosition, Radius = camera.TriggerDistanceMeters, Direction = camera.TravelDirection,
                        Hit = crossings.Where(item => item.Hit.HasValue).Select(item => new { item.Lane.Slot, Crossing = item.Hit }),
                        Miss = crossings.Where(item => !item.Hit.HasValue).Select(item => item.Lane.Slot)
                    });
                }
            }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"测速探头覆盖扫描失败。{exception}");
            return 2;
        }
    }
}
