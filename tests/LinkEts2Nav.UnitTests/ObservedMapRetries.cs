using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

internal sealed class ObservedMapRetries : IMapRetryScheduler
{
    public MapRetryCoordinator Owner { get; } = new();
    public long ScopeVersion => Owner.ScopeVersion;
    public int Waits { get; private set; }
    public int CompletedReads { get; private set; }
    public List<(long Revision,IReadOnlyList<MapObjectKey> Missing)> RouteReads { get; } = [];
    public MapQueryOperation<T> Query<T>(string key,Func<MapRetryContext,MapQueryResult<T>> query,
        CancellationToken cancellationToken=default) => Owner.Query(key,context=>
        {
            var result=query(context);
            if(key.StartsWith("route-components:",StringComparison.Ordinal))
                RouteReads.Add((context.Revision,(result.Issue as MissingMapObjects)?.Keys??[]));
            return result;
        },cancellationToken);
    public MapRetryHandle<T> WaitFor<T>(string key,MissingMapObjects missing,T localValue,
        Func<MapRetryContext,MapQueryResult<T>> query)
    {
        Waits++;
        return Owner.WaitFor(key,missing,localValue,context=>
        {
            var result = query(context);
            if (result.IsSuccess) CompletedReads++;
            return result;
        });
    }
}
