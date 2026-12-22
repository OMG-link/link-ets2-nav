using LinkEts2Nav.Map;

if (args is not [var archivesFile, var mapPath, .. var extraSectorSources])
{
    Console.Error.WriteLine("用法：<官方归档清单> <主地图路径> [额外区块目录...]");
    Console.Error.WriteLine("归档清单每行写一个 .scs 路径，按游戏挂载顺序排列。");
    return 2;
}

var cleanup = new Stack<Action>();
try
{
    var archives = File.ReadLines(archivesFile).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
    var driver = new ReplaySectorReadDriver(cleanup.Push);
    driver.SetMapSource((mapPath, extraSectorSources, archives));

    var sectors = driver.GetSectorCoordinates((directory, count) => Console.WriteLine($"{directory}：{count} 个区块"));
    var roads = 0;
    var prefabs = 0;
    var nodes = 0;
    var failures = 0;
    foreach (var sector in sectors)
    {
        try
        {
            var result = driver.ReadSectors([sector])[0];
            var nodeByUid = result.Nodes.ToDictionary(node => node.Uid);
            var usedNodes = new HashSet<ulong>();
            foreach (var road in result.Roads)
            {
                var start = road.StartNode;
                var end = road.EndNode;
                VerifyNode(start);
                VerifyNode(end);
                if (start.ForwardItemUid != road.Uid || start.BackwardItemUid == road.Uid ||
                    end.BackwardItemUid != road.Uid || end.ForwardItemUid == road.Uid)
                    throw new InvalidDataException($"道路 {road.Uid:X16} 的端点引用方向不一致。");
            }

            foreach (var prefab in result.Prefabs)
            {
                foreach (var port in prefab.Interfaces.Values)
                {
                    VerifyNode(port.Node);
                    if (!prefab.Description.ControlNodes.Any(control => ReferenceEquals(control, port.ControlNode)))
                        throw new InvalidDataException($"预制件 {prefab.Uid:X16} 缺少接口 {port.NodeUid:X16} 的控制节点。");
                }
            }
            if (usedNodes.Count != nodeByUid.Count)
                throw new InvalidDataException("区块结果包含地图组件未引用的节点。");

            roads += result.Roads.Count;
            prefabs += result.Prefabs.Count;
            nodes += result.Nodes.Count;

            void VerifyNode(Node node)
            {
                usedNodes.Add(node.Uid);
                if (!nodeByUid.TryGetValue(node.Uid, out var entry) || !ReferenceEquals(node, entry))
                    throw new InvalidDataException($"地图节点 {node.Uid:X16} 未使用区块内的唯一实例。");
            }
        }
        catch (Exception error)
        {
            failures++;
            for (Exception? cause = error; cause is not null; cause = cause.InnerException)
                Console.Error.WriteLine($"区块 ({sector.X}, {sector.Z})：{cause.Message}");
        }
    }

    Console.WriteLine($"扫描 {sectors.Count} 个区块，{roads} 条道路，{prefabs} 个预制件，{nodes} 个区块内节点，{failures} 个区块失败。");
    return failures == 0 ? 0 : 1;
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    return 1;
}
finally
{
    while (cleanup.TryPop(out var stop)) stop();
}
