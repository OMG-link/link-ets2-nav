using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using LinkEts2Nav.Map;
using TruckLib;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Probe;

internal static class TrafficSignalAudit
{
    private sealed record NativeLocator(int Index, uint Group, SemaphoreType Type, string Profile, string Model, ulong Variant);
    private sealed record NativeCurve(int Index, int Group);
    private sealed record Inventory(NativeLocator[] Locators, NativeCurve[] Curves);
    private sealed record Finding(string PrefabUid, string Model, string? Resource, string Selector,
        Inventory? Native, PrefabSignalResolution? Resolved, string? Failure);

    internal static int Run(string[] args)
    {
        if (args.Length is < 2 or > 3)
        {
            Console.Error.WriteLine("Usage: audit-traffic-signals <ETS2 directory> <report.json> [game.log.txt]");
            return 2;
        }

        string root = Path.GetFullPath(args[0]);
        var version = FileVersionInfo.GetVersionInfo(Path.Combine(root, "bin", "win_x64", "eurotrucks2.exe"));
        var archives = args.Length == 3 ? MountedArchives(root, args[2], version) : OfficialArchiveMount.FindInstalledArchives(root);
        if (!HasBaseMap(archives)) throw new InvalidDataException("The archive list is missing the base map.");
        using var mount = new OfficialArchiveMount(archives);
        using var data = new GameDataManager(mount.FileSystem);
        var countries = new Lazy<IReadOnlyDictionary<byte, string>>(() => new TrafficRuleDefinitionReader(data).CountryNames);
        var prefabDefinitions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string path in data.GetFiles("/def/world/").Where(path =>
            Path.GetFileName(path).StartsWith("prefab.", StringComparison.Ordinal) && Path.GetExtension(path) == ".sii"))
        foreach (var unit in data.GetSii(path).OfClass("prefab_model"))
            if (unit.Attributes.TryGetValue("prefab_desc", out var value) && (object?)value is string resource)
                prefabDefinitions[unit.Name.Split('.').Last()] = resource;
        using var evidence = new SectorReadEvidence();
        var map = new SignalAuditMap(evidence);
        var sectors = mount.FileSystem.GetFiles("/map/europe")
            .Where(path => Path.GetExtension(path) == ".base")
            .Select(Sector.SectorCoordsFromSectorFilePath).Distinct().OrderBy(s => s.X).ThenBy(s => s.Z).ToArray();
        if (sectors.Length == 0) throw new InvalidDataException("No European map sectors were found.");
        map.Read("/map/europe.mbd", mount.FileSystem, sectors);
        evidence.End();

        var items = LoadedMapItems.Enumerate(map.MapItems.Values).ToArray();
        var prefabs = items.OfType<Prefab>().OrderBy(prefab => prefab.Uid).ToArray();
        var areas = items.OfType<TrafficArea>().Where(area => area.RemoveSemaphores).ToArray();
        var removals = TrafficSignalMap.RemovalRegions(areas);
        var failures = evidence.Failures.Select(pair => $"Sector {pair.Key}: {pair.Value}")
            .Concat(sectors.Except(map.Sectors.Keys).Select(sector => $"Unread sector {sector}"))
            .Concat(areas.Where(area => area.Nodes.Any(node => node is not Node) || area.Nodes.Count < 3)
                .Select(area => $"Removal area {area.Uid:X16} has missing polygon geometry.")).ToList();
        var raw = new Dictionary<string, (Inventory? Inventory, string? Failure)>(StringComparer.Ordinal);
        int expectedLocators = 0, expectedCurves = 0, matchedLocators = 0, matchedCurves = 0;
        int unreadPrefabs = 0, failedPrefabs = 0, contractExceptions = 0;
        Console.WriteLine($"Read {map.Sectors.Count}/{sectors.Length} sectors and found {prefabs.Length} placed prefabs.");

        var json = new JsonSerializerOptions { IncludeFields = true, Converters = { new JsonStringEnumConverter() } };
        string output = Path.GetFullPath(args[1]);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        using var stream = File.Create(output);
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartObject();
        writer.WriteString("GameVersion", version.FileVersion);
        writer.WriteString("ArchiveSource", args.Length == 3 ? "GameLog" : "Installed");
        writer.WritePropertyName("Archives");
        JsonSerializer.Serialize(writer, archives.Select(Path.GetFileName), json);
        writer.WritePropertyName("Findings");
        writer.WriteStartArray();
        foreach (var prefab in prefabs)
        {
            string uid = prefab.Uid.ToString("X16");
            string model = prefab.Model.ToString();
            string selector = prefab.SemaphoreProfile.Value.ToString("X16");
            string? resource = null;
            Inventory? native = null;
            PrefabSignalResolution? resolved = null;
            string? failure = null;
            try
            {
                resource = prefabDefinitions.GetValueOrDefault(model)
                    ?? throw new InvalidDataException("The placed model has no prefab definition.");
                if (!raw.TryGetValue(resource, out var entry))
                {
                    try
                    {
                        entry = (ReadNative(resource, mount.FileSystem), null);
                    }
                    catch (Exception exception) { entry = (null, exception.ToString()); }
                    raw.Add(resource, entry);
                }
                native = entry.Inventory ?? throw new InvalidDataException(entry.Failure);
                expectedLocators += native.Locators.Length;
                expectedCurves += native.Curves.Length;
                if (native.Locators.Length == 0 && native.Curves.Length == 0) continue;

                resolved = data.ResolvePrefabSignals(prefab, resource, countries.Value, removals);
                var actualLocators = resolved.Locators.Select(lamp =>
                    new NativeLocator(lamp.Index, lamp.SignalId, lamp.NativeType, lamp.NativeProfile,
                        lamp.NativeModel, lamp.Variant)).ToArray();
                var actualCurves = resolved.Curves.Select(curve => new NativeCurve(curve.CurveIndex, curve.SignalId)).ToArray();
                matchedLocators += native.Locators.Intersect(actualLocators).Count();
                matchedCurves += native.Curves.Intersect(actualCurves).Count();
                if (!native.Locators.SequenceEqual(actualLocators) || !native.Curves.SequenceEqual(actualCurves)
                    || resolved.PrefabUid != prefab.Uid)
                    throw new InvalidDataException("Production result differs from the native reference inventory.");

                const ulong variantBit = 0x8000000000000000;
                ulong selectorValue = prefab.SemaphoreProfile.Value;
                ulong variant = (selectorValue & variantBit) == 0 ? 0 : selectorValue & ~variantBit;
                if (resolved.Variant != variant)
                    throw new InvalidDataException("Production result selected a different variant than the placed prefab.");
                foreach (var lamp in resolved.Locators)
                {
                    var expectedState = native.Locators[lamp.Index].Variant != variant ? SignalLocatorState.OtherVariant
                        : prefab.CustomSemaphores && removals.Any(area => area.Contains(lamp.Pose.Position))
                            ? SignalLocatorState.Removed : SignalLocatorState.Active;
                    if (lamp.State != expectedState || expectedState == SignalLocatorState.Active && lamp.Kind == TrafficSignalKind.None)
                        throw new InvalidDataException($"Locator {lamp.Index}, group {lamp.SignalId} has no matching map disposition.");
                }
            }
            catch (Exception exception)
            {
                if (native is null) unreadPrefabs++;
                if (exception is LinkEts2Nav.Core.NavigationContractException) contractExceptions++;
                failedPrefabs++;
                failure = exception.ToString();
            }
            JsonSerializer.Serialize(writer, new Finding(uid, model, resource, selector, native, resolved, failure), json);
        }
        writer.WriteEndArray();
        writer.WritePropertyName("ProfileCatalog");
        writer.WriteStartArray();
        foreach (string path in data.GetFiles("/def/world/").Where(path =>
            Path.GetFileName(path).StartsWith("semaphore_profile.", StringComparison.Ordinal) && Path.GetExtension(path) == ".sii"))
        {
            try
            {
                foreach (var unit in data.GetSii(path).OfClass("tr_semaphore_profile"))
                    JsonSerializer.Serialize(writer, new { Unit = unit.Name, Resource = path }, json);
            }
            catch (Exception exception) { failures.Add($"Profile catalog {path}: {exception.Message}"); }
        }
        writer.WriteEndArray();
        writer.WritePropertyName("InventoryFailures");
        JsonSerializer.Serialize(writer, failures, json);
        var summary = new { Prefabs = prefabs.Length, Resources = raw.Count, Sectors = sectors.Length,
            RemovalAreas = areas.Length, ExpectedLocators = expectedLocators, MatchedLocators = matchedLocators,
            ExpectedCurves = expectedCurves, MatchedCurves = matchedCurves, UnreadPrefabs = unreadPrefabs,
            FailedPrefabs = failedPrefabs, ContractExceptions = contractExceptions, InventoryFailures = failures.Count };
        writer.WritePropertyName("Summary");
        JsonSerializer.Serialize(writer, summary, json);
        writer.WriteEndObject();
        Console.WriteLine(JsonSerializer.Serialize(summary));
        return failures.Count == 0 && failedPrefabs == 0 && expectedLocators == matchedLocators
            && expectedCurves == matchedCurves ? 0 : 1;
    }

    private static bool HasBaseMap(IReadOnlyList<string> paths)
        => paths.Any(path => Path.GetFileName(path) is "base_map.scs" or "base.scs");

    internal static IReadOnlyList<string> MountedArchives(string root, string gameLog, FileVersionInfo version)
    {
        var lines = File.ReadAllLines(gameLog);
        var build = ReplaySpeedExport.ReadBuild(lines);
        if (build is null || build.Groups["version"].Value != version.ProductVersion
            || version.FileVersion?.Contains(build.Groups["revision"].Value, StringComparison.OrdinalIgnoreCase) != true)
            throw new InvalidDataException("The game log does not identify the installed game version and revision.");

        var paths = OfficialArchiveMount.ResolveGameLog(root, lines).ArchivePaths;
        if (HasBaseMap(paths)) return paths;
        // A closed game log records core and DLC unmounts after the final quit.
        int quit = Array.FindLastIndex(lines, line => line.TrimEnd().EndsWith(" : quit", StringComparison.Ordinal));
        return quit < 0 ? paths : OfficialArchiveMount.ResolveGameLog(root, lines.Take(quit)).ArchivePaths;
    }

    private static Inventory ReadNative(string resource, IFileSystem files)
    {
        using var stream = files.Open(resource);
        using var reader = new BinaryReader(stream);
        var descriptor = PrefabDescriptor.Open(resource, files);
        var locators = new NativeLocator[descriptor.Semaphores.Count];
        if (locators.Length != 0)
        {
            if (reader.ReadInt32() != 25) throw new InvalidDataException("The raw locator inventory requires PPD v25.");
            stream.Position = 0x3c;
            int table = reader.ReadInt32();
            for (int index = 0; index < locators.Length; index++)
            {
                var lamp = descriptor.Semaphores[index];
                stream.Position = table + 84L * index + 0x40;
                var model = new Token { Value = reader.ReadUInt64() };
                ulong variant = reader.ReadUInt64() & 0x7fffffffffffffff;
                locators[index] = new(index, lamp.SemaphoreId, lamp.Type, lamp.Profile.ToString(), model.ToString(), variant);
            }
        }
        return new(locators, descriptor.NavCurves.Select((curve, index) => new NativeCurve(index, curve.SemaphoreId))
            .Where(curve => curve.Group >= 0).ToArray());
    }

    private sealed class SignalAuditMap(SectorReadEvidence evidence) : TruckLib.ScsMap.Map
    {
        protected override void OnSectorLoading(Sector sector, int index, int total) => evidence.Begin(sector.Coordinate);

        protected override bool PostProcessItem(MapItem item)
        {
            if (item is Prefab prefab)
            {
                foreach (var node in prefab.PrefabNodes) node.Terrain = null;
                return true;
            }
            return item is Compound or TrafficArea { RemoveSemaphores: true };
        }
    }
}
