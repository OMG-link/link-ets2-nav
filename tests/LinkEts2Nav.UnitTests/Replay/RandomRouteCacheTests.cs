using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.HashFs;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Replay")]
public sealed class RandomRouteCacheTests
{
    private static readonly GameDatasetIdentity.StrictIdentity Mount = new("1.62.3.3", GameDatasetIdentity.DefaultMap, [new("base.scs", "A"), new("dlc.scs", "B")], []);

    [Fact]
    public void SameNamedModsWithDifferentLinkedSpeedDefinitionsRejectTheOldRouteCache()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("route-cache-links-");
        string first = Path.Combine(root.FullName, "first", "limits");
        string second = Path.Combine(root.FullName, "second", "limits");
        string plain = Path.Combine(root.FullName, "plain", "limits");
        string firstLink = Path.Combine(first, "def"), secondLink = Path.Combine(second, "def");
        string nestedLink = Path.Combine(firstLink, "nested");
        const string resource = "/def/country/sample/speed_limits.sii";
        try
        {
            string archive = Path.Combine(root.FullName, "base.scs");
            new HashFsV1Writer().Save(archive);
            string firstTarget = WriteDefinition(Path.Combine(root.FullName, "seventy"), 70);
            string secondTarget = WriteDefinition(Path.Combine(root.FullName, "ninety"), 90);
            WriteDefinition(Path.Combine(plain, "def"), 70);
            CreateDirectoryLink(firstLink, firstTarget);
            CreateDirectoryLink(secondLink, secondTarget);
            CreateDirectoryLink(nestedLink, secondTarget);

            GameDatasetIdentity.StrictIdentity Identify(string mod, int speed, bool linked)
            {
                using var mount = OfficialArchiveMount.FromGameLog(root.FullName,
                    [$"[fs] device {archive} mounted to scs pool.", $"[fs] device {mod} mounted to mod pool."]);
                using var data = GameDataManager.FromMountedArchives(mount);
                Assert.Contains($"limit[]: {speed}", Encoding.UTF8.GetString(data.GetResource(resource).Span));
                if (linked) Assert.False(data.FileExists("/def/nested/country/sample/speed_limits.sii"));
                return data.GetStrictIdentity(token);
            }

            var seventy = Identify(first, 70, linked: true);
            var ninety = Identify(second, 90, linked: true);
            Assert.Equal(seventy.Sha256, Identify(plain, 70, linked: false).Sha256);
            Assert.NotEqual(seventy.Sha256, ninety.Sha256);

            string path = Path.Combine(root.FullName, "routes.json");
            var route = new RandomRouteInput(1, 1, false, true, [new(1, 100, 10), new(2, 0, 0)],
                [new(3, 1, 2, "road", 0, 0, 1, 1, 100, null, true, 0, 0, null)],
                [new(0, .5, 0, 2, TimeSpan.TicksPerSecond, 0, 0, 50, .5, 12, 50)]);
            RandomRouteCache.Write(path, seventy, 17001, [route], token);
            Assert.Equal(route.Key, Assert.Single(RandomRouteCache.Read(path, seventy, 1, token).Routes).Key);
            Assert.Throws<InvalidDataException>(() => RandomRouteCache.Read(path, ninety, 1, token));
        }
        finally
        {
            foreach (string link in new[] { nestedLink, firstLink, secondLink })
                if (Directory.Exists(link)) Directory.Delete(link);
            root.Delete(recursive: true);
        }

        static string WriteDefinition(string target, int speed)
        {
            string directory = Path.Combine(target, "country", "sample");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "speed_limits.sii"), $$"""
                SiiNunit
                {
                  country_speed_limit : .sample.truck {
                    vehicle_speed_class: truck
                    lane_speed_class[]: local_road
                    limit[]: {{speed}}
                    urban_limit[]: 50
                  }
                }
                """);
            return target;
        }
    }

    private static void CreateDirectoryLink(string link, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        static string Quote(string path) => "'" + path.Replace("'", "''", StringComparison.Ordinal) + "'";
        string command = $"$ErrorActionPreference = 'Stop'; New-Item -ItemType Junction -Path {Quote(link)} -Target {Quote(target)} | Out-Null";
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(command)));
        using var process = Process.Start(start)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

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
