using LinkEts2Nav.Core;
using TruckLib.ScsMap;
using NativeMap = TruckLib.ScsMap.Map;

namespace LinkEts2Nav.Map;

internal sealed record CompanyOwnershipFailure(ulong CompanyUid, SectorCoordinate CompanySector,
    ulong? PrefabUid, SectorCoordinate? PrefabSector)
{
    public override string ToString() =>
        $"Company {CompanyUid:X16} in sector {Sector(CompanySector)} has parent prefab "
        + $"{(PrefabUid is {} uid ? $"{uid:X16}" : "(no UID)")} in sector {Sector(PrefabSector)}.";

    internal static string Sector(SectorCoordinate? sector) =>
        sector is {} coordinate ? $"({coordinate.X}, {coordinate.Z})" : "(unknown)";
}

internal sealed record CompanyOwnershipScan(int Sectors, int Relationships, IReadOnlyList<CompanyOwnershipFailure> Failures);

/// <summary>Records the sector that serialized each item, independent of its position and resolved references.</summary>
internal sealed class CompanyOwnershipEvidence
{
    private readonly Dictionary<ulong, SectorCoordinate> prefabs = [];
    private readonly Dictionary<ulong, (ulong? PrefabUid, SectorCoordinate Sector)> companies = [];

    internal void Record(MapItem item, SectorCoordinate sector)
    {
        switch (item)
        {
            case Prefab prefab:
                prefabs.Add(prefab.Uid, sector);
                break;
            case Company company:
                companies.Add(company.Uid, (company.Prefab is { Uid: > 0 } parent ? parent.Uid : null, sector));
                break;
            case Compound compound:
                foreach (var child in compound.MapItems.Values)
                    Record(child, sector);
                break;
        }
    }

    internal void ObserveWindow(CompanyOwnershipEvidence window)
    {
        var failure = window.Failures(complete: false, prefabs).FirstOrDefault()
            ?? Failures(complete: false, window.prefabs).FirstOrDefault();
        if (failure is not null)
            throw new NavigationContractException($"Company ownership sector contract failed. {failure} "
                + "Reproduce with LinkEts2Nav.Probe audit-company-ownership.");
        foreach (var (uid, sector) in window.prefabs) prefabs.TryAdd(uid, sector);
        foreach (var (uid, relationship) in window.companies) companies.TryAdd(uid, relationship);
    }

    internal static CompanyOwnershipScan Scan(GameDataManager data, CancellationToken token)
    {
        using var evidence = data.TrackNativeSectorReads("companyOwnership");
        var map = new InventoryMap(evidence, token);
        try { map.Read(data.MapPath, data.SequentialMapReads()); }
        finally { evidence.End(); }
        if (evidence.Failures.Count != 0) throw new MapSectorReadException(evidence.Failures);
        return new(map.Sectors.Count, map.Ownership.companies.Count, map.Ownership.Failures(complete: true).ToArray());
    }

    private IEnumerable<CompanyOwnershipFailure> Failures(bool complete,
        IReadOnlyDictionary<ulong, SectorCoordinate>? otherPrefabs = null)
    {
        foreach (var (uid, (parent, sector)) in companies)
        {
            if (parent is {} prefab && (prefabs.TryGetValue(prefab, out var prefabSector)
                || otherPrefabs?.TryGetValue(prefab, out prefabSector) == true))
            {
                if (sector != prefabSector) yield return new(uid, sector, parent, prefabSector);
            }
            else if (complete || parent is null)
                yield return new(uid, sector, parent, null);
        }
    }

    private sealed class InventoryMap(SectorReadEvidence evidence, CancellationToken token) : NativeMap
    {
        private SectorCoordinate sector;
        internal CompanyOwnershipEvidence Ownership { get; } = new();

        protected override void OnSectorLoading(Sector current, int index, int total)
        {
            token.ThrowIfCancellationRequested();
            Nodes.Clear();
            sector = current.Coordinate;
            evidence.Begin(sector);
        }

        protected override bool PostProcessItem(MapItem item)
        {
            Ownership.Record(item, sector);
            return false;
        }
    }
}
