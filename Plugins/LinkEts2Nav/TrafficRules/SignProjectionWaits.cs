using LinkEts2Nav.Map;

namespace LinkEts2Nav.Runtime;

/// <summary>Owns the current window's sign projection subscriptions on the main loop.</summary>
internal sealed class SignProjectionWaits(MapRetryCoordinator retries)
{
    private readonly Dictionary<ulong, MapRetryHandle<RoadTrafficRuleData>> pending = [];
    private long scope = -1;
    private NearbyMapSnapshot? reconciled;

    internal void BeforeAdopt(NearbyMapSnapshot snapshot)
    {
        ObserveScope();
        foreach (ulong uid in pending.Keys.Where(uid => !snapshot.Map.MapItems.ContainsKey(uid)).ToArray())
            Release(uid);
    }

    internal NearbyMapSnapshot AfterAdopt(NearbyMapSnapshot snapshot)
    {
        ObserveScope();
        if (ReferenceEquals(reconciled, snapshot)) return snapshot;

        var limits = snapshot.RoadTrafficRules;
        foreach (ulong uid in pending.Keys.Where(uid => !snapshot.PendingSignProjections.ContainsKey(uid)).ToArray())
        {
            var result = pending[uid].Capture();
            if (result.Active && result.Result.IsSuccess && result.Result.Value is {} ready) limits = ready;
            Release(uid);
        }

        foreach (var (uid, missing) in snapshot.PendingSignProjections)
        {
            string key = $"sign-projection:{uid:X16}";
            if (pending.ContainsKey(uid))
            {
                retries.UpdateWait(key, missing, limits);
                continue;
            }
            pending.Add(uid, retries.WaitFor(key, missing, limits, context =>
            {
                // The worker resolved the owner's dependencies against
                // the same publication that the coordinator used for its wakeup.
                // Use that publication's complete dependency result.
                var current = context.Snapshot;
                return current.PendingSignProjections.TryGetValue(uid, out var remaining)
                    ? new MapQueryResult<RoadTrafficRuleData>(current.RoadTrafficRules, remaining)
                    : MapQueryResult<RoadTrafficRuleData>.Ready(current.RoadTrafficRules);
            }));
        }

        reconciled = ReferenceEquals(snapshot.RoadTrafficRules, limits) ? snapshot : snapshot with { RoadTrafficRules = limits };
        return reconciled;
    }

    internal void ObserveScope()
    {
        if (scope == retries.ScopeVersion) return;
        foreach (var handle in pending.Values) handle.Dispose();
        pending.Clear();
        reconciled = null;
        scope = retries.ScopeVersion;
    }

    private void Release(ulong uid)
    {
        if (pending.Remove(uid, out var handle)) handle.Dispose();
    }
}
