using LinkEts2Nav.Map;

namespace LinkEts2Nav.Runtime;

internal sealed class CameraProjectionWaits(MapRetryCoordinator retries)
{
    private readonly Dictionary<ulong, MapRetryHandle<CameraProjectionIndex>> waits = [];
    private long scope = -1;

    internal void BeforeAdopt(NearbyMapSnapshot snapshot)
    {
        ObserveScope();
        foreach (ulong uid in waits.Keys.Where(uid => !snapshot.Map.MapItems.ContainsKey(uid)).ToArray())
            Release(uid);
    }

    internal void AfterAdopt(NearbyMapSnapshot snapshot)
    {
        ObserveScope();
        var index = snapshot.CameraProjections;
        foreach (ulong uid in waits.Keys.Where(uid => index?.Pending.ContainsKey(uid) != true).ToArray())
            Release(uid);
        if (index is null) return;
        foreach (var (uid, missing) in index.Pending)
        {
            string key = $"camera-projection:{uid:X16}";
            if (waits.ContainsKey(uid)) retries.UpdateWait(key, missing, index);
            else waits.Add(uid, retries.WaitFor(key, missing, index, context =>
            {
                var current = context.Snapshot.CameraProjections;
                if (current is null) return new(index, missing);
                return current.Pending.TryGetValue(uid, out var remaining)
                    ? new(current, remaining) : MapQueryResult<CameraProjectionIndex>.Ready(current);
            }));
        }
    }

    private void ObserveScope()
    {
        if (scope == retries.ScopeVersion) return;
        foreach (var wait in waits.Values) wait.Dispose();
        waits.Clear();
        scope = retries.ScopeVersion;
    }

    private void Release(ulong uid)
    {
        if (waits.Remove(uid, out var wait)) wait.Dispose();
    }
}
