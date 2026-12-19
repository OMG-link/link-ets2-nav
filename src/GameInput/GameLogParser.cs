using System.Globalization;
using System.Text.RegularExpressions;

namespace LinkEts2Nav.Input;

internal sealed record GameLogMap(string Path, IReadOnlyList<string> ExtraSectorSources);
internal sealed record GameLogArchive(string Pool, string Name, Reported<string?> ValidationId, string Path);
internal sealed record GameLogMods(int ActiveCount, IReadOnlyList<string> Paths);
internal readonly record struct GameLogConfiguration(Reported<string?> BuildRevision, Reported<GameLogMap?> Map,
    Reported<IReadOnlyList<GameLogArchive>?> OfficialArchives, Reported<GameLogMods?> Mods);
internal readonly record struct GameSaveLoaded(string Text);
internal readonly record struct GameReconnected;

internal sealed partial class GameLogParser
{
    private readonly Dictionary<string, string> validationIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<GameLogArchive> archives = [];
    private readonly Dictionary<string, HashSet<string>> mountsSinceSummary = new(StringComparer.Ordinal);
    private readonly List<string> extraSectorSources = [];
    private readonly HashSet<string> activePackages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Order, string Path)> pendingModMounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedDictionary<long, string> modPaths = [];
    private Reported<string?> buildRevision;
    private Reported<GameLogMap?> map;
    private bool archivesReported;
    private int? modCount;
    private string? loadingMap;
    private long nextModMount;
    private bool trackingMods;

    internal GameLogConfiguration Snapshot() => new(buildRevision,
        map.Value is { } loaded ? new(true, loaded with { ExtraSectorSources = Freeze(loaded.ExtraSectorSources) }) : default,
        archivesReported ? new(true, Freeze(archives)) : default,
        modCount is int count ? new(true, new(count, Freeze(modPaths.Values))) : default);

    internal GameSaveLoaded? Parse(string line)
    {
        var text = Timestamp().Replace(line.TrimStart('\uFEFF'), "", 1);
        if (text.StartsWith("Loading save.", StringComparison.Ordinal) ||
            text == "Loading game state from initial save")
            return new(text);

        if (Build().Match(text) is { Success: true } build)
        {
            buildRevision = new(true, build.Groups[1].Value);
        }
        else if (MapStart().Match(text) is { Success: true } start)
        {
            loadingMap = start.Groups[1].Value;
            extraSectorSources.Clear();
            trackingMods = false;
        }
        else if (loadingMap is not null && text.StartsWith("Loading external map sectors from: ", StringComparison.Ordinal))
        {
            extraSectorSources.Add(text["Loading external map sectors from: ".Length..]);
        }
        else if (loadingMap is not null && text == "Map loaded")
        {
            map = new(true, new(loadingMap, Freeze(extraSectorSources)));
            loadingMap = null;
        }
        else if (Validation().Match(text) is { Success: true } validation)
        {
            validationIds[validation.Groups[1].Value] = validation.Groups[2].Value;
        }
        else if (Mount().Match(text) is { Success: true } mount)
        {
            var path = mount.Groups[1].Value;
            var pool = mount.Groups[2].Value;
            if (pool == "mod")
                RecordModMount(path);
            else if (IsOfficialPool(pool) && path.EndsWith(".scs", StringComparison.OrdinalIgnoreCase))
                RecordArchive(pool, path);
        }
        else if (PoolSummary().Match(text) is { Success: true } summary && IsOfficialPool(summary.Groups[1].Value))
        {
            CompleteArchiveBatch(summary.Groups[1].Value, Count(summary.Groups[2].Value));
        }
        else if (ActiveMods().Match(text) is { Success: true } mods)
        {
            modCount = Count(mods.Groups[1].Value);
            activePackages.Clear();
            pendingModMounts.Clear();
            modPaths.Clear();
            nextModMount = 0;
            trackingMods = modCount != 0;
        }
        else if (trackingMods && ActivePackage().Match(text) is { Success: true } active)
        {
            var workshopId = active.Groups[1];
            activePackages.Add(workshopId.Success
                ? WorkshopPackage(ulong.Parse(workshopId.Value, CultureInfo.InvariantCulture))
                : active.Groups[2].Value);
        }
        else if (trackingMods && ModMounted().Match(text) is { Success: true } confirmed)
        {
            var package = confirmed.Groups[1].Value;
            if (pendingModMounts.Remove(package, out var mountEntry) && activePackages.Remove(package))
                modPaths.Add(mountEntry.Order, mountEntry.Path);
            if (modPaths.Count == modCount)
                trackingMods = false;
        }
        else if (text == "game" || text.StartsWith("game ", StringComparison.Ordinal))
        {
            trackingMods = false;
        }

        return null;
    }

    private void RecordArchive(string pool, string path)
    {
        var name = FileName(path);
        if (!mountsSinceSummary.TryGetValue(pool, out var mounted))
            mountsSinceSummary.Add(pool, mounted = new(StringComparer.OrdinalIgnoreCase));
        mounted.Add(name);
        archives.RemoveAll(archive => archive.Pool == pool &&
            name.Equals(archive.Name, StringComparison.OrdinalIgnoreCase));
        archives.Add(new(pool, name, validationIds.TryGetValue(name, out var id) ? new(true, id) : default, path));
        archivesReported = true;
    }

    private void CompleteArchiveBatch(string pool, int packs)
    {
        mountsSinceSummary.Remove(pool, out var mounted);
        archivesReported |= packs == 0;
        if (packs == (mounted?.Count ?? 0))
        {
            archives.RemoveAll(archive => archive.Pool == pool && mounted?.Contains(archive.Name) != true);
            return;
        }

        // The game mounts the base scs pool first, then lists the DLC mounts before a new pool total.
        var baseCount = archives.Count(archive => archive.Pool == pool && !IsDlc(archive.Name));
        var mountedDlcCount = mounted?.Count(IsDlc) ?? 0;
        if (packs == baseCount + mountedDlcCount)
            archives.RemoveAll(archive => archive.Pool == pool && IsDlc(archive.Name) &&
                mounted?.Contains(archive.Name) != true);
    }

    private void RecordModMount(string path)
    {
        if (!trackingMods)
            return;

        // Local package names come from the file/directory. Workshop paths contain the logged decimal ID.
        var name = FileName(path);
        var stem = Path.GetFileNameWithoutExtension(name);
        if (activePackages.Contains(name))
            pendingModMounts[name] = (nextModMount++, path);
        else if (activePackages.Contains(stem))
            pendingModMounts[stem] = (nextModMount++, path);
        else
        {
            foreach (var part in path.Split('/', '\\'))
            {
                if (!ulong.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    continue;
                var package = WorkshopPackage(id);
                if (!activePackages.Contains(package))
                    continue;
                pendingModMounts[package] = (nextModMount++, path);
                break;
            }
        }
    }

    private static int Count(string value) => int.Parse(value, CultureInfo.InvariantCulture);
    private static string WorkshopPackage(ulong id) => $"mod_workshop_package.{id:X16}";
    private static string FileName(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
    private static bool IsOfficialPool(string pool) => pool is "core" or "scs" or "dlc";
    private static bool IsDlc(string name) => name.StartsWith("dlc_", StringComparison.OrdinalIgnoreCase);
    private static IReadOnlyList<T> Freeze<T>(IEnumerable<T> values) => Array.AsReadOnly(values.ToArray());

    [GeneratedRegex(@"^\d{2,}:\d{2}:\d{2}\.\d{3} : ", RegexOptions.CultureInvariant)]
    private static partial Regex Timestamp();

    [GeneratedRegex(@"^.+ init ver\..+ \(rev\. ([^)]+)\)$", RegexOptions.CultureInvariant)]
    private static partial Regex Build();

    [GeneratedRegex(@"^Map '([^']+)' loading started(?:\s+\.+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex MapStart();

    [GeneratedRegex(@"^\[hashfs\] (.+): Created and validated, \d+ entries \(([^)]+)\)$", RegexOptions.CultureInvariant)]
    private static partial Regex Validation();

    [GeneratedRegex(@"^\[fs\] device (.+) mounted to (\w+) pool\.$", RegexOptions.CultureInvariant)]
    private static partial Regex Mount();

    [GeneratedRegex(@"^\[ufs\] (\w+) pool: (\d+) packs(?:,|$)", RegexOptions.CultureInvariant)]
    private static partial Regex PoolSummary();

    [GeneratedRegex(@"^\[mods\] Active (\d+) mods?(?: \(|$)", RegexOptions.CultureInvariant)]
    private static partial Regex ActiveMods();

    [GeneratedRegex(@"^\[mods\] Active (?:workshop mod ID (\d+)|local mod (.+?))(?: \(name:|$)", RegexOptions.CultureInvariant)]
    private static partial Regex ActivePackage();

    [GeneratedRegex(@"^\[mod_package_manager\] Mod .* has been mounted\. \(package_name: ([^,]+),", RegexOptions.CultureInvariant)]
    private static partial Regex ModMounted();
}
