using System.Collections;
using System.Numerics;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;
using TruckLib.Sii;

namespace LinkEts2Nav.Map;

internal enum TollBarrierKind { Manual, Automatic }
internal sealed record TollGate(int CurveIndex, int SemaphoreId, Vector3 Position, TollBarrierKind Kind);

/// <summary>Physical barriers bound to the directed native curve that operates them.</summary>
internal sealed class TollGateMap(IEnumerable<(ulong Prefab, TollGate Gate)> gates,
    IReadOnlyDictionary<ulong, MissingMapObjects>? dependencies = null)
{
    private readonly ILookup<ulong, TollGate> byPrefab = gates.ToLookup(pair => pair.Prefab, pair => pair.Gate);
    public static TollGateMap Empty { get; } = new([]);
    public IEnumerable<TollGate> ForPrefab(ulong prefab) => byPrefab[prefab];
    public bool HasGates => byPrefab.Count != 0;
    internal bool HasDependencies => dependencies is { Count: > 0 };
    internal MissingMapObjects? Dependency(ulong prefab) => dependencies?.GetValueOrDefault(prefab);

    internal static bool IsFacility(string resource)
    {
        var asset = Path.GetFileNameWithoutExtension(resource);
        return resource.Split('/').Any(part => part is "tollgate" or "peage")
            || asset.StartsWith("toll_", StringComparison.Ordinal)
            || asset.StartsWith("tollgate_", StringComparison.Ordinal)
            || asset.StartsWith("peage_", StringComparison.Ordinal);
    }

    internal static IReadOnlyList<TollGate> Build(Prefab prefab, string resource, PrefabPlayerProjection projection,
        IReadOnlyDictionary<string, IReadOnlyList<string?>> profiles, Func<Vector3, bool>? isRemoved = null)
    {
        if (!IsFacility(resource)) return [];
        var descriptor = projection.Descriptor;
        if (!PrefabPlacement.TryCreate(prefab, descriptor, out var placement)) return [];

        var groups = descriptor.Semaphores.ToLookup(signal => (int)signal.SemaphoreId);
        var gates = new List<TollGate>();
        for (int index = 0; index < descriptor.NavCurves.Count; index++)
        {
            var curve = descriptor.NavCurves[index];
            if (curve.SemaphoreId < 0 || projection.AllowedCurves?[index] == false) continue;
            foreach (var signal in groups[curve.SemaphoreId])
            {
                string configured = prefab.SemaphoreProfile.ToString();
                string profile = string.IsNullOrEmpty(configured) ? signal.Profile.ToString() : configured;
                var kind = signal.Type switch
                {
                    SemaphoreType.BarrierManualTimed => TollBarrierKind.Manual,
                    SemaphoreType.BarrierAutomatic => TollBarrierKind.Automatic,
                    SemaphoreType.UseProfile => ProfileKind(profiles.GetValueOrDefault(profile), curve.SemaphoreId),
                    _ => null
                };
                var position = placement.ToWorld(signal.Position);
                if (kind is { } barrier && (!prefab.CustomSemaphores || isRemoved?.Invoke(position) != true))
                    gates.Add(new(index, curve.SemaphoreId, position, barrier));
            }
        }
        return gates;
    }

    private static TollBarrierKind? ProfileKind(IReadOnlyList<string?>? types, int semaphoreId)
    {
        if (types is null || types.Count == 0) return null;
        string? type = types.Count == 1 ? types[0] : semaphoreId < types.Count ? types[semaphoreId] : null;
        return type switch
        {
            "barrier_manual" => TollBarrierKind.Manual,
            "barrier_automatic" => TollBarrierKind.Automatic,
            _ => null
        };
    }

    internal static IReadOnlyList<string?> ReadTypes(Unit unit)
    {
        if (!unit.Attributes.TryGetValue("type", out var value) || value is not IList list) return [];
        return list.Cast<object?>().Select(item => item switch
        {
            LinkPointer pointer => pointer.Value,
            string token => token,
            _ => null
        }).ToArray();
    }
}
