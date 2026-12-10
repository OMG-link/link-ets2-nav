using LinkEts2Nav.Map;
﻿using System.Text.Json;
using System.Text.Json.Nodes;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Replay")]
public sealed class RandomRouteCacheTests
{
    private static readonly GameVersionHash.StrictIdentity Mount = new("1.62.3.3", GameVersionHash.DefaultMap, [new("base.scs", "A"), new("dlc.scs", "B")], []);

    [Fact]
    public void CachePreservesDuplicateSamplesInOrderAndRejectsIncompatibleData()
    {
        var token = TestContext.Current.CancellationToken;
        var land = new RandomRouteInput(1, 1, false, true, [new(1, 100, 10), new(2, 0, 0)],
            [new(3, 1, 2, "road", 0, 0, 1, 1, 100, null, true, 0, 0, null)],
            [new(0, .5, 0, 2, TimeSpan.TicksPerSecond, 0, 0, 50, .5, 12, 50)]);
        RandomRouteInput[] batch = [land, land with { Number = 2, Attempt = 3 }];
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(directory.FullName, "routes.json");
            RandomRouteCache.Write(path, Mount, 17001, batch, token);
            var (seed, read) = RandomRouteCache.Read(path, Mount, batch.Length, token);
            Assert.Equal(17001, seed);
            Assert.Equal(read[0].Key, read[1].Key);
            Assert.Equal(JsonSerializer.Serialize(batch, RandomRouteCache.Json),
                JsonSerializer.Serialize(read, RandomRouteCache.Json));

            Assert.Throws<InvalidDataException>(() => RandomRouteCache.Read(path, Mount, batch.Length + 1, token));
            Assert.Throws<InvalidDataException>(() => RandomRouteCache.Read(path, Mount with { GameBuild = "different build" }, 1, token));
            Assert.Throws<InvalidDataException>(() => RandomRouteCache.Read(path, Mount with { MapPath = "/map/custom.mbd" }, 1, token));
            Assert.Throws<InvalidDataException>(() => RandomRouteCache.Read(path, Mount with { Archives = Mount.Archives.Reverse().ToArray() }, 1, token));
            Assert.Throws<InvalidDataException>(() => RandomRouteCache.Read(path, Mount with { Mods = [new("mod.scs", "C")] }, 1, token));
            Assert.Throws<InvalidDataException>(() => RandomRouteCache.Read(path, Mount with { Archives = [new("base.scs", "A"), new("dlc.scs", "C")] }, 1, token));

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Assert.Throws<OperationCanceledException>(() => RandomRouteCache.Write(path, Mount, 42, batch, cancelled.Token));
            Assert.Equal(seed, RandomRouteCache.Read(path, Mount, 1, token).Seed);

            string intact = File.ReadAllText(path);
            var legacy = JsonNode.Parse(intact)!.AsObject();
            Assert.Equal(2, legacy["format"]!.GetValue<int>());
            Assert.Equal(Mount.MapPath, legacy["mapPath"]!.GetValue<string>());
            Assert.Equal(Mount.Sha256, legacy["mountSha256"]!.GetValue<string>());
            legacy["format"] = 1;
            legacy.Remove("mapPath");
            legacy.Remove("mountSha256");
            legacy["mount"] = JsonSerializer.SerializeToNode(new
            {
                version = Mount.GameBuild,
                archives = Mount.Archives.Select(resource => new { name = resource.Name, sha256 = resource.Sha256 }),
                mods = Array.Empty<object>()
            });
            File.WriteAllText(path, legacy.ToJsonString());
            var (legacySeed, legacyRoutes) = RandomRouteCache.Read(path, Mount, batch.Length, token);
            Assert.Equal(seed, legacySeed);
            Assert.Equal(read.Select(route => route.Key), legacyRoutes.Select(route => route.Key));
            Assert.Throws<InvalidDataException>(() => RandomRouteCache.Read(path,
                Mount with { MapPath = "/map/custom.mbd" }, 1, token));
            Assert.Throws<InvalidDataException>(() => RandomRouteCache.Read(path,
                Mount with { Archives = Mount.Archives.Reverse().ToArray() }, 1, token));
            Assert.Throws<InvalidDataException>(() => RandomRouteCache.Read(path,
                Mount with { GameBuild = "different build" }, 1, token));

            File.WriteAllText(path, intact.Replace("\"seed\":17001", "\"seed\":17002", StringComparison.Ordinal));
            Assert.Throws<InvalidDataException>(() => RandomRouteCache.Read(path, Mount, 1, token));
            File.WriteAllText(path, "{invalid");
            Assert.Throws<InvalidDataException>(() => RandomRouteCache.Read(path, Mount, 1, token));
        }
        finally { directory.Delete(recursive: true); }
    }
}
