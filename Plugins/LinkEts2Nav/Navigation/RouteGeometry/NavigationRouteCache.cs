using LinkEts2Nav.Runtime;
using NativeMap=TruckLib.ScsMap.Map;

namespace LinkEts2Nav.Map;

internal sealed record LoadedNavigationRoute(NavigationRouteState Source,NativeMap Map,RouteJourneyEstimator Estimator)
{
    internal bool Covers(NavigationRouteState requested)
        =>Covers(Source,requested);

    internal static bool Covers(NavigationRouteState source,NavigationRouteState? requested)
        =>requested?.CurrentNode is not null&&source.CurrentNodeIndex<=requested.CurrentNodeIndex
            &&source.HasSameSource(requested)&&source.GeometryGeneration==requested.GeometryGeneration
            &&ReferenceEquals(source.FullRoute,requested.FullRoute);

    internal RouteJourneyEstimate? Estimate(NavigationRouteState requested)
        =>Covers(requested)?Estimator.Estimate(requested):null;
}

/// <summary>Loads only the latest trip on a background task while local scans continue.</summary>
internal sealed class NavigationRouteCache(GameDataManager data,string indexFile,Action<long> refresh,
    Func<NavigationRouteState,CancellationToken,LoadedNavigationRoute>? readRoute=null) : IDisposable
{
    private readonly CancellationTokenSource stop=new();
    private Task<LoadedNavigationRoute>? loading;
    private CancellationTokenSource? routeStop;
    private NavigationRouteState? loadingRoute;
    private (string Session,long Version)? scope;
    private long? loadingWakeVersion;
    private LoadedNavigationRoute? loaded;
    private NavigationSectorIndex? index;
    private FerryJourneyIndex? ferries;

    // The station catalogue is available even when the SDK has not published a route.
    internal void PrepareTransport(CancellationToken token)
    {
        var files=data.SequentialMapReads();
        index??=NavigationSectorIndex.OpenOrBuild(files,data.MapPath,indexFile,token,data);
        ferries??=FerryJourneyIndex.Read(data,new GameMapData(NavigationRouteMap.ReadFerries(files,data.MapPath,index,token,data)),token);
        data.PublishFerries(ferries);
    }

    // Only the map scanner calls this method and publishes completed results.
    internal LoadedNavigationRoute? Resolve(NavigationRouteState? route,string session,long planVersion)
    {
        var requestedScope=(session,planVersion);
        if(scope!=requestedScope)
        {
            routeStop?.Cancel();
            loaded=null;
            scope=requestedScope;
        }

        if(loading is {IsCompleted:true} completed)
        {
            try
            {
                var result=completed.GetAwaiter().GetResult();
                if(routeStop?.IsCancellationRequested!=true&&LoadedNavigationRoute.Covers(result.Source,route))loaded=result;
            }
            catch(Exception error) when(routeStop?.IsCancellationRequested==true
                &&error is OperationCanceledException or IOException or UnauthorizedAccessException) { }
            finally
            {
                loading=null;
                loadingRoute=null;
                loadingWakeVersion=null;
                routeStop?.Dispose();
                routeStop=null;
            }
        }

        if(route?.CurrentNode is null)
        {
            routeStop?.Cancel();
            loaded=null;
            return null;
        }
        if(loaded is {} available&&available.Covers(route))return available;
        loaded=null;
        if(loadingRoute is {} inFlight)
        {
            if(!LoadedNavigationRoute.Covers(inFlight,route))routeStop?.Cancel();
            WakeWhenFinished(planVersion);
            return null;
        }
        var cancellation=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        routeStop=cancellation;
        loadingRoute=route;
        loading=Task.Run(()=>(readRoute??Read)(route,cancellation.Token));
        WakeWhenFinished(planVersion);
        return null;
    }

    private void WakeWhenFinished(long planVersion)
    {
        if(loadingWakeVersion==planVersion)return;
        loadingWakeVersion=planVersion;
        _=loading!.ContinueWith(_=>refresh(planVersion),CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
    }

    private LoadedNavigationRoute Read(NavigationRouteState route,CancellationToken token)
    {
        var files=data.SequentialMapReads();
        var nodes=route.FullRoute.Nodes.Skip(route.CurrentNodeIndex).ToArray();
        var map=NavigationRouteMap.ReadRoute(files,data.MapPath,index!,nodes,token,data);
        var estimator=data.CreateRouteEstimator(map,ferries!,nodes,token);
        token.ThrowIfCancellationRequested();
        return new(route,map,estimator);
    }

    public void Dispose()
    {
        stop.Cancel();
        try { loading?.GetAwaiter().GetResult(); }
        catch(OperationCanceledException) when(stop.IsCancellationRequested) { }
        catch(IOException) { }
        catch(UnauthorizedAccessException) { }
        finally
        {
            routeStop?.Dispose();
            index?.Dispose();
            stop.Dispose();
        }
    }
}
