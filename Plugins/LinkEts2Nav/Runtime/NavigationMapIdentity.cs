using LinkEts2Nav.Map;

namespace LinkEts2Nav.Runtime;

/// <summary>Snapshot wrappers and camera distances change every scan; navigation map facts do not.</summary>
internal sealed class NavigationMapIdentity(NearbyMapSnapshot snapshot)
{
    public bool Matches(NearbyMapSnapshot value)
        => ReferenceEquals(snapshot.Map,value.Map)
        && ReferenceEquals(snapshot.PrefabPaths,value.PrefabPaths)
        && ReferenceEquals(snapshot.NativeGraph,value.NativeGraph)
        && ReferenceEquals(snapshot.Components,value.Components)
        && ReferenceEquals(snapshot.CameraProjections,value.CameraProjections)
        && ReferenceEquals(snapshot.PublishedObjects,value.PublishedObjects)
        && ReferenceEquals(snapshot.Companies,value.Companies)
        && ReferenceEquals(snapshot.Ferries,value.Ferries)
        && ReferenceEquals(snapshot.BorderStations,value.BorderStations)
        && ReferenceEquals(snapshot.PendingRoundabouts,value.PendingRoundabouts)
        && ReferenceEquals(snapshot.TollStations,value.TollStations)
        && ReferenceEquals(snapshot.FreeNavigationAreas,value.FreeNavigationAreas)
        && (ReferenceEquals(snapshot.RoadStructures,value.RoadStructures)
            || snapshot.RoadStructures.Count==value.RoadStructures.Count
            && snapshot.RoadStructures.All(p=>value.RoadStructures.TryGetValue(p.Key,out var other)&&ReferenceEquals(p.Value,other)));
}
