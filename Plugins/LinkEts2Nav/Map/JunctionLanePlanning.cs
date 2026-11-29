using LinkEts2Nav.Core;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Map;

internal static class JunctionLanePlanning
{
    internal static (PrefabJunctionInfo Junction, JunctionLaneAnalyzer? Analyzer) Analyze(Prefab prefab,
        PrefabDescriptor descriptor, string context)
    {
        var junction = PrefabJunctionClassifier.Analyze(descriptor, out var crossings);
        if (crossings.Count == 0) return (junction, null);
        if (!PrefabPlacement.TryCreate(prefab, descriptor, out var placement))
            throw new NavigationContractException($"{context}, prefab {prefab.Uid:X16}: no native junction placement.");
        return (junction, new(prefab, descriptor, placement, crossings, context));
    }

    internal static (PrefabJunctionInfo Junction, JunctionLaneLayout? Layout) PlanApproach(
        PrefabJunctionInfo junction, JunctionLaneAnalyzer? analyzer, int index, bool hasFork)
    {
        bool crosses = analyzer?.ApproachCrosses(index) == true;
        var layout = crosses ? analyzer!.ForApproach(index) ?? throw analyzer.MissingLayout(index) : null;
        return (junction with { IsCrossingApproach = crosses, IsForkApproach = !crosses && hasFork }, layout);
    }
}
