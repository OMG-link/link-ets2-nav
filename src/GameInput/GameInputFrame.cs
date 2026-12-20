using System.Collections.ObjectModel;

namespace LinkEts2Nav.Input;

internal sealed record GameLightGroup(GameLightId Id, IReadOnlyList<GameLight> Lights);

internal sealed partial class GameInputFrame
{
    private readonly IReadOnlyDictionary<byte, GameConfiguration?>? vehicles;
    private readonly IReadOnlyDictionary<GameLightId, IReadOnlyList<GameLight>>? lightsById;

    internal GameInputFrame(GameState state, GameLogConfiguration profileConfiguration)
    {
        Telemetry = state.Telemetry with
        {
            Channels = new ReadOnlyDictionary<GameChannelKey, object?>(new Dictionary<GameChannelKey, object?>(state.Telemetry.Channels!))
        };
        DuringCopy();
        if (state.Vehicles is { } configuration)
        {
            vehicles = new ReadOnlyDictionary<byte, GameConfiguration?>(
                configuration.ToDictionary(entry => entry.Key, entry => CopyConfiguration(entry.Value)));
        }
        Game = state.Game is { } game ? game with { } : null;
        ProfileConfiguration = profileConfiguration;
        Job = new(state.Job.Known, CopyConfiguration(state.Job.Value));
        Route = CopyList(state.Route);
        Lights = CopyList(state.Lights);
        if (Lights.Value is { } lights)
        {
            var groups = lights.Where(light => light.Identity.HasValue).GroupBy(light => light.Identity!.Value)
                .Select(group => new GameLightGroup(group.Key, Array.AsReadOnly(group.ToArray()))).ToArray();
            LightGroups = new(true, Array.AsReadOnly(groups));
            lightsById = groups.ToDictionary(group => group.Id, group => group.Lights);
        }
        else
        {
            LightGroups = new(Lights.Known, null);
        }
    }

    internal IReadOnlyDictionary<byte, GameConfiguration?>? Vehicles => vehicles;
    internal GameTelemetry Telemetry { get; }
    internal GameInformation? Game { get; }
    internal GameLogConfiguration ProfileConfiguration { get; }
    internal Reported<GameConfiguration?> Truck => Vehicle(GameProtocolFields.Truck);
    internal Reported<GameConfiguration?> Controls => Vehicle(GameProtocolFields.Controls);
    internal Reported<GameConfiguration?> Shifter => Vehicle(GameProtocolFields.Shifter);
    internal Reported<GameConfiguration?> Job { get; }
    internal Reported<IReadOnlyList<GameRouteNode>?> Route { get; }
    internal Reported<IReadOnlyList<GameLight>?> Lights { get; }
    internal Reported<IReadOnlyList<GameLightGroup>?> LightGroups { get; }

    internal Reported<GameConfiguration?> Trailer(int trailer)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(trailer);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(trailer, GameProtocolFields.Trailers);
        return Vehicle((byte)(GameProtocolFields.FirstTrailer + trailer));
    }

    internal Reported<IReadOnlyList<GameLight>?> GetLights(GameLightId id) =>
        lightsById is { } groups ? new(true, groups.TryGetValue(id, out var lights) ? lights : []) : Lights;

    private Reported<GameConfiguration?> Vehicle(byte id) =>
        vehicles is not null && vehicles.TryGetValue(id, out var value) ? new(true, value) : default;

    private static GameConfiguration? CopyConfiguration(GameConfiguration? configuration) =>
        configuration is null ? null : new(new ReadOnlyDictionary<GameAttributeKey, object>(new Dictionary<GameAttributeKey, object>(configuration.Attributes)));

    private static Reported<IReadOnlyList<T>?> CopyList<T>(Reported<IReadOnlyList<T>?> list) =>
        new(list.Known, list.Value is { } values ? Array.AsReadOnly(values.ToArray()) : null);

    partial void DuringCopy();
}
