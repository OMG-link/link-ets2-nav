using LinkEts2Nav.Runtime;
using NativeMap=TruckLib.ScsMap.Map;

namespace LinkEts2Nav.Map;

internal sealed record LoadedNavigationRoute(RouteSnapshot Source,NativeMap Map,RouteJourneyEstimator Estimator)
{
    internal static bool Covers(RouteSnapshot loaded,RouteSnapshot requested)
    {
        return requested.Availability == RouteAvailability.Available
            && RouteContinuity.ExactSuffixOffset(loaded, requested) >= 0;
    }

    internal RouteJourneyEstimate? Estimate(RouteSnapshot requested)
        =>Covers(Source,requested)?Estimator.Estimate(requested):null;
}

/// <summary>Loads only the latest trip on a background task while local scans continue.</summary>
internal sealed class NavigationRouteCache(GameDataManager data,string indexFile,Action<long> refresh) : IDisposable
{
    private readonly CancellationTokenSource stop=new();
    private Task<LoadedNavigationRoute>? loading;
    private CancellationTokenSource? routeStop;
    private RouteSnapshot? loadingRoute;
    private long? loadedPlanVersion;
    private LoadedNavigationRoute? loaded;
    private NavigationSectorIndex? index;
    private FerryJourneyIndex? ferries;

    // The station catalogue is available even when the SDK has not published a route.
    internal void PrepareTransport(CancellationToken token)
    {
        var files=data.SequentialMapReads();
        index??=NavigationSectorIndex.OpenOrBuild(files,data.MapPath,indexFile,token);
        ferries??=FerryJourneyIndex.Read(data,new GameMapData(NavigationRouteMap.ReadFerries(files,data.MapPath,index,token)),token);
        data.PublishFerries(ferries);
    }

    // Only the map scanner calls this method and publishes completed results.
    internal LoadedNavigationRoute? Resolve(RouteSnapshot? route,long planVersion)
    {
        bool changedPlan = loadedPlanVersion != planVersion;
        if(changedPlan)
        {
            routeStop?.Cancel();
            loaded = null;
            loadedPlanVersion = planVersion;
        }
        if(loading is {IsCompleted:true} completed)
        {
            try
            {
                var result=completed.GetAwaiter().GetResult();
                if(!changedPlan && routeStop?.IsCancellationRequested!=true && route is not null&&LoadedNavigationRoute.Covers(result.Source,route))loaded=result;
            }
            catch(OperationCanceledException) when(routeStop?.IsCancellationRequested==true) { }
            finally
            {
                loading=null;
                loadingRoute=null;
                routeStop?.Dispose();
                routeStop=null;
            }
        }
        if(route is not {Availability:RouteAvailability.Available})
        {
            routeStop?.Cancel();
            loaded=null;
            return null;
        }
        if(loaded is {} available&&LoadedNavigationRoute.Covers(available.Source,route))return available;
        loaded=null;
        if(loadingRoute is {} inFlight)
        {
            if(!LoadedNavigationRoute.Covers(inFlight,route))routeStop?.Cancel();
            if(changedPlan)
                _=loading!.ContinueWith(_=>refresh(planVersion),CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
            return null;
        }
        var cancellation=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        routeStop=cancellation;
        loadingRoute=route;
        loading=Task.Run(()=>Read(route,cancellation.Token));
        _=loading.ContinueWith(_=>refresh(planVersion),CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        return null;
    }

    private LoadedNavigationRoute Read(RouteSnapshot route,CancellationToken token)
    {
        var files=data.SequentialMapReads();
        var map=NavigationRouteMap.ReadRoute(files,data.MapPath,index!,route,token);
        var estimator=data.CreateRouteEstimator(map,ferries!,route,token);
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
