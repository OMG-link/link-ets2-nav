using System.Numerics;
using System.Text;
using TruckLib.HashFs;
using TruckLib.Models.Ppd;
using NativeMap = TruckLib.ScsMap.Map;
using NativePrefab = TruckLib.ScsMap.Prefab;
using NativeRoad = TruckLib.ScsMap.Road;

namespace GameDataManager.Tests;

internal sealed class MapFixture : IDisposable
{
    internal DirectoryInfo Directory { get; } = System.IO.Directory.CreateTempSubdirectory("gdm-map-");
    internal const string MapPath = "/map/test.mbd";
    internal const string ExtraPath = "/map/extra";
    internal const string PpdPath = "/prefab/test.ppd";

    internal (string MapPath, IReadOnlyList<string> ExtraSectorSources, IReadOnlyList<string> OfficialArchivePaths)
        Source(params string[] archives) => (MapPath, [ExtraPath], archives);

    internal string CreateMap(string name, bool corruptSecond = false, bool duplicate = false,
        bool corruptPrefab = false, bool alternate = false, bool corruptFirst = false)
    {
        var scratch = Directory.CreateSubdirectory(name);
        WriteMap(scratch.FullName, "test", 0, "first", alternate);
        WriteMap(scratch.FullName, "extra", duplicate ? 0 : 4000, "second", alternate);

        var writer = new HashFsV2Writer();
        foreach (var file in scratch.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            var path = "/map/" + Path.GetRelativePath(scratch.FullName, file.FullName).Replace('\\', '/');
            var bytes = File.ReadAllBytes(file.FullName);
            if (corruptFirst && path == "/map/test/sec+0000+0000.aux") bytes = [1, 2];
            if (corruptSecond && path == "/map/extra/sec+0001+0000.aux") bytes = [1, 2];
            writer.Add(bytes, path);
        }
        writer.Add(Encoding.UTF8.GetBytes("""
            SiiNunit
            {
                prefab_model : prefab.first { prefab_desc: "/prefab/test.ppd" }
                prefab_model : prefab.second { prefab_desc: "/prefab/sub/../test.ppd" }
            }
            """), "/def/world/prefab.sii");
        writer.Add(corruptPrefab ? [1, 2] : File.ReadAllBytes(PrefabFile()), PpdPath);
        var archive = Path.Combine(Directory.FullName, name + ".scs");
        using var stream = File.Create(archive);
        writer.Save(stream);
        return archive;
    }

    private static string PrefabFile() => Path.Combine(AppContext.BaseDirectory, "test.ppd");

    private static void WriteMap(string folder, string name, int x, string model, bool alternate)
    {
        var map = new NativeMap();
        var offset = alternate ? 20 : 0;
        var prefab = NativePrefab.Add(map, new Vector3(x + 50, 4, 50 + offset), model, PrefabDescriptor.Open(PrefabFile()));
        var road = NativeRoad.Add(map, new Vector3(x + 50, 3, 70 + offset), new Vector3(x + 55, 4, 55 + offset), "ger1");
        prefab.Nodes[0].Merge(road.ForwardNode);
        road.Layer = 1;
        TruckLib.ScsMap.Model.Add(map, new Vector3(x + 75, 0, 50), "scenery", "", "");
        if (name == "test")
            TruckLib.ScsMap.Model.Add(map, new Vector3(8050, 0, 50), "scenery", "", "");
        map.Save(folder, name);
    }

    public void Dispose() => Directory.Delete(recursive: true);
}
