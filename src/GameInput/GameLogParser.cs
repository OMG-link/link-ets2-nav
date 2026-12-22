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
    private enum ArchiveCheck : byte { Waiting, Matched, Mismatched }

    private readonly Dictionary<string, string> validationIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<GameLogArchive> archives = [];
    private readonly Dictionary<string, HashSet<string>> mountsSinceSummary = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ArchiveCheck> archiveChecks = new(StringComparer.Ordinal);
    private readonly List<string> extraSectorSources = [];
    private readonly List<string> modPaths = [];
    private Reported<string?> buildRevision;
    private Reported<GameLogMap?> map;
    private bool archivesReported;
    private int? modCount;
    private string? loadingMap;

    internal bool OfficialMapReady => loadingMap is null && map.Known && archives.Count != 0 &&
        archiveChecks.Values.All(check => check == ArchiveCheck.Matched);

    internal GameLogConfiguration Snapshot() => new(buildRevision,
        map.Value is { } loaded ? new(true, loaded with { ExtraSectorSources = Freeze(loaded.ExtraSectorSources) }) : default,
        archivesReported ? new(true, Freeze(archives)) : default,
        modCount is int count ? new(true, new(count, Freeze(modPaths))) : default);

    internal GameSaveLoaded? Parse(string line, Action<string, int, int> reportArchiveMismatch)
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
            if (pool == "mod" && modCount is int count && modPaths.Count < count)
                modPaths.Add(path);
            else if (IsOfficialPool(pool) && path.EndsWith(".scs", StringComparison.OrdinalIgnoreCase))
                RecordArchive(pool, path);
        }
        else if (PoolSummary().Match(text) is { Success: true } summary && IsOfficialPool(summary.Groups[1].Value))
        {
            var pool = summary.Groups[1].Value;
            var packs = Count(summary.Groups[2].Value);
            CompleteArchiveBatch(pool, packs);
            var retained = archives.Count(archive => archive.Pool == pool);
            archiveChecks[pool] = retained == packs ? ArchiveCheck.Matched : ArchiveCheck.Mismatched;
            if (retained != packs)
                reportArchiveMismatch(pool, packs, retained);
        }
        else if (ActiveMods().Match(text) is { Success: true } mods)
        {
            modCount = Count(mods.Groups[1].Value);
            modPaths.Clear();
        }

        return null;
    }

    private void RecordArchive(string pool, string path)
    {
        archiveChecks[pool] = ArchiveCheck.Waiting;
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

    private static int Count(string value) => int.Parse(value, CultureInfo.InvariantCulture);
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
}
