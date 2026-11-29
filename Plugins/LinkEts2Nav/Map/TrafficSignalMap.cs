using System.Numerics;
using LinkEts2Nav.Core;
using TruckLib.Models.Ppd;
using TruckLib.ScsMap;

namespace LinkEts2Nav.Map;

[Flags]
public enum TrafficSignalKind { None = 0, TrafficLight = 1, Barrier = 2, ModelOnly = 4 }
public enum SignalLocatorState { Active, OtherVariant, Removed }

public sealed record TrafficSignalLamp(Vector3 Position,Quaternion Rotation);
public sealed record TrafficSignalControl(ulong PrefabUid,int CurveIndex,int SignalId,Vector3 StopPoint,Vector3 Forward,
    IReadOnlyList<TrafficSignalLamp> Lamps)
{
    public string Id=>$"{PrefabUid:X16}:{SignalId}";
    public TrafficSignalKind Kind { get; init; } = TrafficSignalKind.TrafficLight;
    public IReadOnlyList<int> ControllerLocators { get; init; } = [];
    public IReadOnlyList<int> NativeLocators { get; init; } = [];
}

public sealed record SignalLocator(int Index, uint SignalId, ulong Variant, string NativeProfile, string NativeModel, SemaphoreType NativeType,
    SignalLocatorState State, TrafficSignalKind Kind, TrafficSignalLamp Pose, string? Country, byte CountryId,
    ulong? CountryNode, string? RemovalArea, SemaphoreConfiguration? Configuration);

public sealed record PrefabSignalResolution(ulong PrefabUid, string Resource, ulong Variant, string Override,
    IReadOnlyList<SignalLocator> Locators, IReadOnlyList<TrafficSignalControl> Curves);

/// <summary>Map-resolved controls of directed PPD curves, with world-space poses for SDK binding.</summary>
public sealed class TrafficSignalMap
{
    private readonly IReadOnlyDictionary<(ulong,int),TrafficSignalControl> curves;
    private readonly IReadOnlyDictionary<ulong, PrefabSignalResolution> prefabs;
    public static TrafficSignalMap Empty {get;}=new([]);
    public TrafficSignalMap(IEnumerable<TrafficSignalControl> controls) : this(controls, []) { }

    private TrafficSignalMap(IEnumerable<TrafficSignalControl> controls, IEnumerable<PrefabSignalResolution> resolved)
    {
        curves = controls.ToDictionary(c => (c.PrefabUid, c.CurveIndex));
        prefabs = resolved.ToDictionary(p => p.PrefabUid);
    }

    public TrafficSignalControl? Find(ulong prefab,int curve)=>curves.GetValueOrDefault((prefab,curve));
    public int Count=>curves.Count;
    public PrefabSignalResolution? FindPrefab(ulong uid) => prefabs.GetValueOrDefault(uid);

    internal static TrafficSignalMap ForPlayer(IEnumerable<(PrefabSignalResolution Signals, PrefabPlayerProjection Access)> prefabs)
    {
        var entries = prefabs.Where(p => p.Signals.Curves.Count != 0 || p.Signals.Locators.Count != 0).ToArray();
        return new(entries.SelectMany(p => p.Signals.Curves.Where(c => p.Access.AllowedCurves?[c.CurveIndex] != false)),
            entries.Select(p => p.Signals));
    }

    internal static PrefabSignalResolution Resolve(Prefab prefab, string resource, PrefabDescriptor descriptor,
        IReadOnlyList<PrefabSignalMetadata> metadata, SemaphoreProfileIndex profiles, IReadOnlyDictionary<byte, string> countries,
        IReadOnlyList<LimitRegion> removals)
    {
        var (variant, instanceOverride) = PrefabSignalLocators.Selection(prefab.SemaphoreProfile);
        var curveRefs = descriptor.NavCurves.Select((curve, index) => (curve, index))
            .Where(item => item.curve.SemaphoreId >= 0).ToArray();
        if (descriptor.Semaphores.Count == 0 && curveRefs.Length == 0)
            return new(prefab.Uid, resource, variant, instanceOverride, [], []);

        string context = $"Prefab {prefab.Uid:X16}, {resource}, selector {prefab.SemaphoreProfile.Value:X16}";
        if (metadata.Count != descriptor.Semaphores.Count)
            throw new NavigationContractException($"{context}: semaphore table count differs from the descriptor.");
        if (!PrefabPlacement.TryCreate(prefab, descriptor, out var placement))
            throw new NavigationContractException($"{context}: cannot place native semaphore references.");
        var axis = placement.ToWorldDirection(Vector3.UnitZ);
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(axis.X, axis.Z));
        var locators = new SignalLocator[metadata.Count];
        for (int index = 0; index < locators.Length; index++)
        {
            var native = descriptor.Semaphores[index];
            var (locatorVariant, model) = metadata[index];
            uint group = native.SemaphoreId;
            var pose = new TrafficSignalLamp(placement.ToWorld(native.Position), Quaternion.Normalize(rotation * native.Rotation));
            string profile = native.Profile.ToString();
            var (country, countryId, countryNode) = CountryAt(prefab, pose.Position, countries);
            string? removal = prefab.CustomSemaphores ? removals.FirstOrDefault(area => area.Contains(pose.Position))?.Id : null;
            var state = locatorVariant != variant ? SignalLocatorState.OtherVariant
                : removal is not null ? SignalLocatorState.Removed : SignalLocatorState.Active;
            SemaphoreConfiguration? configuration = null;
            var kind = TrafficSignalKind.None;
            if (state == SignalLocatorState.Active)
            {
                try
                {
                    configuration = native.Type == SemaphoreType.UseProfile
                        ? profiles.Resolve(instanceOverride, profile, country, group, model) : null;
                    kind = Classify(configuration?.Type ?? native.Type);
                }
                catch (InvalidDataException exception)
                {
                    throw new NavigationContractException($"{context}, override '{instanceOverride}', locator {index}, native type {native.Type}, profile '{profile}', model '{model}', "
                        + $"country '{country}' ({countryId}, node {countryNode:X16}), group {group}, curves "
                        + $"[{string.Join(',', curveRefs.Where(item => item.curve.SemaphoreId == group).Select(item => item.index))}]: {exception.Message}");
                }
            }
            locators[index] = new(index, group, locatorVariant, profile, model, native.Type, state, kind, pose,
                country, countryId, countryNode, removal, configuration);
        }

        // UINT32_MAX denotes a standalone locator. Navigation curves only refer to nonnegative IDs.
        var nativeGroups = locators.ToLookup(lamp => lamp.SignalId);
        var groups = locators.Where(lamp => lamp.State == SignalLocatorState.Active && lamp.SignalId != uint.MaxValue)
            .ToLookup(lamp => lamp.SignalId);
        var controllersByGroup = curveRefs.Select(item => (uint)item.curve.SemaphoreId).Distinct()
            .ToDictionary(group => group, group => Controllers(groups, group));
        var controls = new List<TrafficSignalControl>(curveRefs.Length);
        foreach (var (curve, index) in curveRefs)
        {
            int group = curve.SemaphoreId;
            var lamps = groups[(uint)group];
            var controllers = controllersByGroup[(uint)group];
            var kind = controllers.Aggregate(TrafficSignalKind.None, (kinds, lamp) => kinds | lamp.Kind);
            if (kind == TrafficSignalKind.None && lamps.Any()) kind = TrafficSignalKind.ModelOnly;
            var forward = placement.ToWorldDirection(Vector3.Transform(-Vector3.UnitZ, curve.StartRotation));
            forward.Y = 0;
            if ((kind & TrafficSignalKind.TrafficLight) != 0 && (!float.IsFinite(forward.LengthSquared()) || forward.LengthSquared() < .001f))
                throw new NavigationContractException($"{context}, curve {index}, group {group}: invalid stop direction.");
            controls.Add(new(prefab.Uid, index, group, placement.ToWorld(curve.StartPosition),
                forward.LengthSquared() >= .001f ? Vector3.Normalize(forward) : Vector3.Zero,
                controllers.Where(lamp => lamp.Kind == TrafficSignalKind.TrafficLight).Select(lamp => lamp.Pose).ToArray())
            {
                Kind = kind,
                ControllerLocators = controllers.Select(lamp => lamp.Index).ToArray(),
                NativeLocators = nativeGroups[(uint)group].Select(lamp => lamp.Index).ToArray()
            });
        }
        return new(prefab.Uid, resource, variant, instanceOverride, locators, controls);
    }

    private static IReadOnlyList<SignalLocator> Controllers(ILookup<uint, SignalLocator> groups, uint nativeGroup)
    {
        var found = new List<SignalLocator>();
        var visited = new HashSet<uint>();
        var pending = new Stack<uint>();
        pending.Push(nativeGroup);
        while (pending.TryPop(out uint group))
        {
            if (!visited.Add(group)) continue;
            foreach (var lamp in groups[group])
            {
                if (lamp.Kind != TrafficSignalKind.ModelOnly) found.Add(lamp);
                else if (lamp.Configuration?.SynchronizationGroup is uint target) pending.Push(target);
            }
        }
        return found;
    }

    internal static LimitRegion[] RemovalRegions(IEnumerable<TrafficArea> areas)
        => areas.Where(area => area.RemoveSemaphores && area.Nodes.Count >= 3 && area.Nodes.All(node => node is Node))
            .Select(area => new LimitRegion(area.Uid.ToString("X16"), area.Nodes.Select(node => node.Position).ToArray(),
                area.Range, false)).ToArray();

    private static (string? Name, byte Id, ulong? Node) CountryAt(Prefab prefab, Vector3 position,
        IReadOnlyDictionary<byte, string> countries)
    {
        var nodes = prefab.Nodes.OfType<Node>().OrderBy(node => Vector3.DistanceSquared(node.Position, position)).ToArray();
        foreach (var node in nodes)
        {
            byte id = node.ForwardItem?.Uid == prefab.Uid ? node.ForwardCountry
                : node.BackwardItem?.Uid == prefab.Uid ? node.BackwardCountry : (byte)0;
            if (countries.TryGetValue(id, out string? country)) return (country, id, node.Uid);
        }
        foreach (var node in nodes)
        {
            byte id = node.ForwardCountry != 0 ? node.ForwardCountry : node.BackwardCountry;
            if (countries.TryGetValue(id, out string? country)) return (country, id, node.Uid);
        }
        return default;
    }

    private static TrafficSignalKind Classify(SemaphoreType type) => type switch
    {
        SemaphoreType.TrafficLight or SemaphoreType.TrafficLightMajor or SemaphoreType.TrafficLightMinor
            or SemaphoreType.TrafficLightBlockable or SemaphoreType.TrafficLightVirtual => TrafficSignalKind.TrafficLight,
        SemaphoreType.BarrierManualTimed or SemaphoreType.BarrierDistanceActivated
            or SemaphoreType.BarrierGas or SemaphoreType.BarrierAutomatic => TrafficSignalKind.Barrier,
        SemaphoreType.ModelOnly => TrafficSignalKind.ModelOnly,
        _ => throw new InvalidDataException($"Unrecognized PPD semaphore type {(int)type}.")
    };
}
