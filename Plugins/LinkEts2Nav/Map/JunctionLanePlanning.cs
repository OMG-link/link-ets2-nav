using System.Numerics;
using LinkEts2Nav.Core;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Map;

internal sealed class JunctionLanePlanning
{
    private readonly GameDataManager data;
    private readonly LimitRegion[] semaphoreMasks;

    internal JunctionLanePlanning(GameDataManager data, IEnumerable<TrafficArea> areas)
    {
        this.data = data;
        semaphoreMasks = areas.Where(area => area.RemoveSemaphores && area.Nodes.All(node => node is Node))
            .Select(area => new LimitRegion(area.Uid.ToString("X16"), area.Nodes.Select(node => node.Position).ToArray(),
                area.Range, false)).ToArray();
    }

    internal (PrefabJunctionInfo Junction, JunctionLaneAnalyzer? Analyzer) Analyze(Prefab prefab,
        PrefabDescriptor descriptor, string resource)
    {
        var junction = PrefabJunctionClassifier.Analyze(descriptor, out var crossings);
        if (junction.InterfaceCount < 3 || junction.EntranceCount < 2 || junction.ExitCount < 2)
            return (junction, null);
        if (!PrefabPlacement.TryCreate(prefab, descriptor, out var placement))
            throw new NavigationContractException($"{data.MapVersion}, prefab {prefab.Uid:X16} ({resource}): no junction placement.");
        var groups = descriptor.Semaphores.Where(signal => IsTrafficLight(prefab, signal, data.World.SemaphoreProfiles)
            && (!prefab.CustomSemaphores || !semaphoreMasks.Any(area => area.Contains(placement.ToWorld(signal.Position)))))
            .Select(signal => (int)signal.SemaphoreId).ToHashSet();
        var signals = descriptor.NavCurves.Select((curve, index) => (curve, index))
            .Where(pair => groups.Contains(pair.curve.SemaphoreId)).Select(pair => pair.index).ToHashSet();
        var marked = descriptor.Signs.Where(sign => IsStopMark(sign.Model.ToString())).Select(sign => sign.Position).ToArray();
        if (!junction.IsJunction && signals.Count == 0 && marked.Length == 0
            && !descriptor.NavCurves.Any(curve => IsStopLineRule(curve.TrafficRule.ToString()))) return (junction, null);
        return (junction, new(prefab, descriptor, placement, crossings, signals, marked,
            $"map {data.MapVersion}, {resource}"));
    }

    internal static bool IsStopLineRule(string token) => token is "cross_line" or "cross_line_s";

    private bool IsStopMark(string model)
    {
        var definition = data.World.Signs.GetValueOrDefault(model);
        string asset = Path.GetFileNameWithoutExtension(definition?.Descriptor ?? model);
        return asset.Split('.').Any(part => part is "stop_line" or "stopline" or "give_way_line" or "yield_line");
    }

    internal static bool IsTrafficLight(Prefab prefab, TruckLib.Models.Ppd.Semaphore signal,
        IReadOnlyDictionary<string, IReadOnlyList<string?>> profiles)
    {
        if (signal.Type is SemaphoreType.TrafficLight or SemaphoreType.TrafficLightMinor
            or SemaphoreType.TrafficLightMajor or SemaphoreType.TrafficLightBlockable) return true;
        if (signal.Type != SemaphoreType.UseProfile) return false;

        string profile = prefab.SemaphoreProfile.ToString();
        if (string.IsNullOrEmpty(profile)) profile = signal.Profile.ToString();
        if (!profiles.TryGetValue(profile, out var types)) return false;
        string? type = types.Count == 1 ? types[0] : signal.SemaphoreId < types.Count ? types[(int)signal.SemaphoreId] : null;
        return type is "traffic_light" or "traffic_light_minor" or "traffic_light_major" or "traffic_light_blockable";
    }
}
