using System.Collections;
using TruckLib;
using TruckLib.Models.Ppd;
using TruckLib.Sii;

namespace LinkEts2Nav.Map;

public sealed record SemaphoreModelEvidence(string Unit, string Resource, string Asset);
public sealed record SemaphoreConfiguration(string Unit, string Resource, string Source, SemaphoreType Type,
    string TypeUnit, int? TypeSlot, uint? SynchronizationGroup, string? SynchronizationUnit, int? SynchronizationSlot,
    SemaphoreModelEvidence? TimingModel);

internal sealed class SemaphoreProfileIndex
{
    private readonly IReadOnlyDictionary<string, (Unit Unit, string Path)> definitions;
    private readonly IReadOnlyDictionary<string, (Unit Unit, string Path)> models;

    internal SemaphoreProfileIndex(IReadOnlyDictionary<string, (Unit Unit, string Path)> definitions,
        IReadOnlyDictionary<string, (Unit Unit, string Path)> models)
    {
        this.definitions = definitions;
        this.models = models;
    }

    internal SemaphoreConfiguration Resolve(string instance, string locator, string? country, uint group, string model = "")
    {
        string? replacement = Find(definitions, "tr_sem_prof.", instance, country);
        string name = replacement ?? Find(definitions, "tr_sem_prof.", locator, country)
            ?? throw new InvalidDataException($"No instance or locator semaphore profile for '{instance}' / '{locator}' in '{country}'.");
        var chain = new List<(Unit Unit, string Path)>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string parent = name;
        while (parent.Length != 0)
        {
            if (!visited.Add(parent) || !definitions.TryGetValue(parent, out var entry))
                throw new InvalidDataException($"Broken semaphore inheritance {string.Join(" -> ", visited)} -> {parent}.");
            chain.Add(entry);
            parent = WorldDefinitionIndex.Text(entry.Unit, "inherited");
        }

        var offsets = new uint[chain.Count];
        uint effectiveOffset = 0;
        for (int index = chain.Count - 1; index >= 0; index--)
        {
            var unit = chain[index].Unit;
            if (unit.Attributes.TryGetValue("id_offset", out var value))
                effectiveOffset = (object?)value switch
                {
                    int offset when offset >= 0 => (uint)offset,
                    uint offset when offset < uint.MaxValue => offset,
                    -1 or uint.MaxValue => effectiveOffset,
                    _ => throw new InvalidDataException($"Profile {unit.Name} declares an invalid id_offset.")
                };
            offsets[index] = effectiveOffset;
        }

        var typeSlot = ReadSlot("type");
        var timing = typeSlot.Unit is null ? ReadSlot("interval") : default;
        SemaphoreModelEvidence? timingModel = null;
        if (timing.Value is System.Numerics.Quaternion)
        {
            // Official timing-only profiles attach the physical signal model in the PPD locator.
            string modelToken = model.Length != 0 ? model : Text(ReadSlot("model").Value);
            if (Find(models, "tr_sem_mdl.", modelToken, country) is { } modelName)
            {
                var (unit, path) = models[modelName];
                string asset = WorldDefinitionIndex.Text(unit, "model_desc");
                if (asset.StartsWith("/model/traffic_light/", StringComparison.Ordinal))
                    timingModel = new(unit.Name, path, asset);
            }
        }
        SemaphoreType type = typeSlot.Value switch
        {
            not null => ParseType(Text(typeSlot.Value)),
            null when timingModel is not null => SemaphoreType.TrafficLight,
            _ => throw new InvalidDataException($"Profile {name} has no valid type at group {group} ({typeSlot.Unit}, slot {typeSlot.Index}).")
        };

        // Native id_map reads an exact slot, falling through to the parent or the original group.
        var map = ReadSlot("id_map", clamp: false);
        uint target = map.Value switch
        {
            null when map.Unit is null => group,
            int id when id >= 0 => checked((uint)id + map.Offset),
            uint id when id != uint.MaxValue => checked(id + map.Offset),
            -1 or uint.MaxValue => group,
            _ => throw new InvalidDataException($"Profile {name} has invalid id_map at group {group} ({map.Unit}, slot {map.Index}, value {map.Value}).")
        };
        return new(name, chain[0].Path, replacement is null ? "LocatorProfile" : "InstanceOverride", type,
            typeSlot.Unit ?? timing.Unit!, typeSlot.Index ?? timing.Index,
            target == group ? null : target, map.Unit, map.Index, timingModel);

        (object? Value, string? Unit, int? Index, uint Offset) ReadSlot(string key, bool clamp = true)
        {
            uint index = group;
            uint cumulativeOffset = 0;
            for (int entry = 0; entry < chain.Count; entry++)
            {
                var unit = chain[entry].Unit;
                index = unchecked(index - offsets[entry]);
                cumulativeOffset = unchecked(cumulativeOffset + offsets[entry]);
                if (!unit.Attributes.TryGetValue(key, out var value)) continue;
                if ((object?)value is not IList slots)
                    throw new InvalidDataException($"Profile {unit.Name} declares an invalid {key} array.");
                if (slots.Count == 0 || (!clamp && index >= (uint)slots.Count)) continue;
                int slot = (int)Math.Min(index, (uint)slots.Count - 1);
                return (slots[slot], unit.Name, slot, cumulativeOffset);
            }
            return default;
        }
    }

    private static string? Find(IReadOnlyDictionary<string, (Unit Unit, string Path)> catalog, string prefix,
        string token, string? country)
    {
        if (token.Length == 0) return null;
        string generic = prefix + token;
        string qualified = generic + "." + country;
        if (country is not null && catalog.ContainsKey(qualified)) return qualified;
        return catalog.ContainsKey(generic) ? generic : null;
    }

    private static string Text(object? value) => value switch
    {
        LinkPointer pointer => pointer.Value,
        Token token => token.ToString(),
        string text => text,
        _ => ""
    };

    private static SemaphoreType ParseType(string type) => type switch
    {
        "traffic_light" => SemaphoreType.TrafficLight,
        "traffic_light_minor" => SemaphoreType.TrafficLightMinor,
        "traffic_light_major" => SemaphoreType.TrafficLightMajor,
        "traffic_light_blockable" => SemaphoreType.TrafficLightBlockable,
        "traffic_light_virtual" => SemaphoreType.TrafficLightVirtual,
        "model_only" => SemaphoreType.ModelOnly,
        "barrier_manual" => SemaphoreType.BarrierManualTimed,
        "barrier_distance" => SemaphoreType.BarrierDistanceActivated,
        "barrier_gas" => SemaphoreType.BarrierGas,
        "barrier_automatic" => SemaphoreType.BarrierAutomatic,
        _ => throw new InvalidDataException($"Unrecognized semaphore profile type '{type}'.")
    };
}
