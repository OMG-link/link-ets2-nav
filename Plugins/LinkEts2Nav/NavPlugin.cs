using ETS2LA.Audio;
using ETS2LA.Backend.Events;
using ETS2LA.Game;
using ETS2LA.Logging;
using ETS2LA.Shared;
using ETS2LA.State;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using System.Numerics;

namespace LinkEts2Nav;

/// <summary>Read-only camera discovery and a conservatively gated warning pipeline.</summary>
public sealed class NavPlugin : Plugin
{
    private readonly object lifecycle = new();
    private CancellationTokenSource? stop;
    private Task worker = Task.CompletedTask;
    private bool shuttingDown;

    public override PluginInformation Info => new()
    {
        Id = "link.ets2.nav",
        Version = "0.2.0",
        Name = "Link ETS2 Nav",
        Description = "Navigation, speed-camera alerts and speech settings.",
        PluginPageButtonName = "导航",
        AuthorName = "Link",
    };

    public override void Init()
    {
        PlayerSettingsSession.Initialize();
        Logger.Info("[[LinkEts2Nav]] Plugin loaded. Enable it in the plugin manager. Navigation page: /link-ets2-nav");
    }

    // Own an async worker rather than restarting the host's non-joinable Tick thread.
    public override void OnEnable()
    {
        lock (lifecycle)
        {
            if (_IsRunning || shuttingDown) return;
            _IsRunning = true;
            Logger.Info("[[LinkEts2Nav]] Plugin enabled; starting the background scanner.");
            var previous = worker;
            var next = new CancellationTokenSource();
            stop = next;
            worker = Task.Run(async () =>
            {
                try
                {
                    await previous.ConfigureAwait(false);
                    next.Token.ThrowIfCancellationRequested();
                    await RunAsync(() => ApplicationState.Current.RunningGame, standalone: false, next.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (next.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    string failure="[LinkEts2Nav] FATAL Background task terminated unexpectedly: "+ex;
                    Logger.Fatal(ex,failure.Replace("[","[[").Replace("]","]]"));
                    if (!next.IsCancellationRequested)
                        NavDiagnostics.Publish(new(DateTimeOffset.UtcNow, "插件发生错误：请查看开发诊断。", "Unknown", 0, [])
                        { DiagnosticState = "Plugin failed: " + ex.Message });
                }
                finally
                {
                    lock (lifecycle)
                    {
                        if (ReferenceEquals(stop, next)) { stop = null; _IsRunning = false; }
                        next.Dispose();
                    }
                }
            });
        }
    }

    public override void OnDisable()
    {
        bool wasRunning;
        lock (lifecycle)
        {
            wasRunning = _IsRunning;
            _IsRunning = false;
            stop?.Cancel();
        }
        if (wasRunning) Logger.Info("[[LinkEts2Nav]] Plugin disabled; background scan cancellation requested.");
        NavDiagnostics.Publish(new(DateTimeOffset.UtcNow, "插件已停用。", "Unknown", 0, []) { DiagnosticState = "Plugin disabled." });
    }

    public override void Shutdown()
    {
        Task active;
        lock (lifecycle)
        {
            shuttingDown = true;
            active = worker;
        }
        try
        {
            OnDisable();
            active.GetAwaiter().GetResult();
        }
        finally { PlayerSettingsSession.CloseAsync().GetAwaiter().GetResult(); }
    }

    private static PlannedSpeechAnnouncer? CreateSpeech(NavigationLogReporter log, CancellationToken token,out ReloadableSpeech? resources,SpeechUsageCollector? usage=null)
    {
        resources=null;
        var options = SpeechOptions.Load(AppContext.BaseDirectory);
        if (!options.Enabled) return null;
        if (!File.Exists(options.WorkerPath)) log.Event(SpeechWorker.MissingMessage(options.WorkerPath), DateTimeOffset.UtcNow);
        resources=new ReloadableSpeech(options,SpeechPackSettings.Current,message=>log.Event(message,DateTimeOffset.UtcNow));
        log.Event(options.PreparedSpeechOnly
            ? "Prepared speech enabled, cache=" + options.CacheDirectory
            : "TTS enabled; preparing cues in trigger order, voice=" + options.Voice + ", cache=" + options.CacheDirectory,
            DateTimeOffset.UtcNow);
        return new(resources, path => AudioHandler.Current.Queue(path),
            message => log.Event(message, DateTimeOffset.UtcNow), token,
            resources.Fixed,usage);
    }

    /// <summary>Runs navigation with telemetry supplied by the standalone host.</summary>
    public static Task RunStandaloneAsync(Func<Installation?> currentGame, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(currentGame);
        return RunAsync(currentGame, standalone: true, token);
    }

    private static async Task RunAsync(Func<Installation?> currentGame, bool standalone, CancellationToken token)
    {
        using var source = new Ets2LaGameDataSource(Events.Current);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        bool navigationOnly = standalone || (AppContext.TryGetSwitch("LinkEts2Nav.NavigationOnly", out bool enabled) && enabled);
        (string Resource,string? Session,DateTimeOffset ReceivedAt)? lastScanSample=null;
        var logOutput = new NavigationLogReporter();
        await using var speechUsage=new SpeechUsageStore(Path.Combine(AppContext.BaseDirectory,"Cache","LinkEts2Nav","SpeechUsage"),
            message=>logOutput.Event(message,DateTimeOffset.UtcNow),
            warning:message=>logOutput.Change("speech-usage-corrupt",message,DateTimeOffset.UtcNow,isWarning:true));
        SpeechUsageReports.Attach(speechUsage);
        await using var motionTrace = navigationOnly ? null : new NavigationTraceRecorder(
            Path.Combine(AppContext.BaseDirectory, "Cache", "LinkEts2Nav", "Diagnostics"),
            message => logOutput.Event(message, DateTimeOffset.UtcNow));
        await using var speech = CreateSpeech(logOutput, token,out var speechResources,speechUsage.Collector);
        await using var playback=new GuidancePlaybackManager(speech?.Queue,new Ets2LaGuidanceAudioPlayer(),
            ()=>Ets2LaGuidanceAudioPlayer.FallbackFile(AppContext.BaseDirectory,message=>logOutput.Event(message,DateTimeOffset.UtcNow),allowCustom:speech is null),
            message=>logOutput.Event(message,DateTimeOffset.UtcNow),token,speechUsage.Collector);
        var guidance=new GuidanceCoordinator(speech?.Queue,playback,message=>logOutput.Event(message,DateTimeOffset.UtcNow));
        var pipeline = new WarningPipeline(speech,guidance);
        var navigation = new NavigationRuntime(speech?.Queue,
            message => logOutput.Event(message, DateTimeOffset.UtcNow),guidance);
        var signalOptions=TrafficLightReminderOptions.Load(AppContext.BaseDirectory);
        var trafficLightReminder=new TrafficLightReminderRuntime(guidance,signalOptions);
        void Publish(NavDiagnosticSnapshot snapshot, bool isWarning = false)
        {
            if (token.IsCancellationRequested) return;
            var fineState = source.Capture();
            if(snapshot.TrafficLight is null)
                snapshot=snapshot with{TrafficLight=trafficLightReminder.Suspend(fineState,snapshot.UpdatedAt,"Waiting for map and controlled lane data")};
            snapshot = snapshot with { LatestFine = fineState.LatestFine, LatestCameraFine = fineState.LatestCameraFine,
                FineHistory = fineState.FineHistory, DroppedFineCount = fineState.DroppedFineCount };
            if (snapshot.Navigation is null)
                snapshot = snapshot with { Navigation = navigation.Suspend("等待地图和行驶数据。", snapshot.UpdatedAt, "Waiting for map and driving data.") };
            NavDiagnostics.Publish(snapshot);
            if (isWarning) logOutput.Status(snapshot.DiagnosticState, snapshot.UpdatedAt, isWarning: true);
            else logOutput.Report(snapshot);
        }
        void PublishStatus(DateTimeOffset now, PlayerStatus status, GameDataSnapshot data, bool isWarning = false)
            => Publish(new(now, status.Text, data.RouteAvailability.ToString(), 0, []) { DiagnosticState = status.Diagnostic }, isWarning);

        var calibrations = CameraCalibrationSet.Empty;
        var calibrationPath = Path.Combine(AppContext.BaseDirectory, "Settings", "LinkEts2Nav.CameraCalibrations.json");
        var calibrationCheck = DateTimeOffset.MinValue;
        BackgroundMapScanner? mapScanner = null;
        guidance.JourneyEstimateProvider=data=>mapScanner?.Capture().Estimate(data.Route);
        string[] gameLog = [];
        long resourceVersion = 0;
        long observedScanRevision = 0;
        Installation? installation = null;
        Installation? checkedInstallation = null;
        TruckLib.ScsMap.Map? installationMap = null;
        string signature = "";
        var hostSession = new NavigationHostSession(guidance, pipeline, navigation, trafficLightReminder, source.Store);
        var mountCheck = DateTimeOffset.MinValue;
        var scanBusySince = DateTimeOffset.MinValue;
        const string sessionChangeNotice = "Vehicle session changed; reset targets and warnings (first connection, save load, teleport, etc.).";

        async ValueTask<bool> ReleaseMapAsync(DateTimeOffset now)
        {
            if (mapScanner is not { } previousScanner) return false;

            hostSession.UnloadMap(previousScanner);
            SpeechRouteSimulation.Current = null;
            mapScanner = null;
            installation = null;
            installationMap = null;
            gameLog = [];
            observedScanRevision = 0;
            scanBusySince = DateTimeOffset.MinValue;
            lastScanSample = null;
            logOutput.ResetTargets("Map unloaded; navigation and warning state reset.", now);
            await previousScanner.DisposeAsync();
            return true;
        }

        if (motionTrace is not null) ReplayCapture.Attach(motionTrace);
        try
        {
            logOutput.Event("Background scanning started; reporting unchanged status every 30 seconds.", DateTimeOffset.UtcNow);
            do
            {
                token.ThrowIfCancellationRequested();
                mapScanner?.ThrowIfFaulted();
                playback.ThrowIfFaulted();
                motionTrace?.ThrowIfFaulted();
                speechUsage.ThrowIfFaulted();
                if(speechResources is not null&&await speechResources.ApplyPendingAsync(speech!.Queue, token))
                {
                    logOutput.Event("Switched prepared speech pack: "+SpeechPackSettings.Current.Read().ActiveDirectory,DateTimeOffset.UtcNow);
                }
                var data = source.Capture();
                var now = DateTimeOffset.UtcNow;
                if (!data.IsVehicleUsable) speech?.ClearPlan();
                logOutput.ReportFines(source.Store.DrainFines(), data.DroppedFineCount, now);
                logOutput.ReportCurrentLimit(data, now);
                if (now >= calibrationCheck)
                {
                    calibrationCheck = now.AddSeconds(5);
                    calibrations = CameraCalibrationSet.Load(calibrationPath);
                    logOutput.Change("calibration", calibrations.Count == 0
                        ? "No configured non-enforcing camera exceptions. Configuration: " + calibrationPath
                        : $"Loaded {calibrations.Count} camera resource records for exception matching.", now);
                }
                var currentInstallation = currentGame();
                if (currentInstallation is null || currentInstallation.Type != GameType.EuroTruckSimulator2 || (!standalone && !currentInstallation.IsParsed))
                {
                    checkedInstallation = null;
                    if (await ReleaseMapAsync(now))
                    {
                        data = source.Capture();
                        now = DateTimeOffset.UtcNow;
                    }
                    hostSession.Observe(data, now, null, processJourney: false);
                    PublishStatus(now, standalone ? new("等待 ETS2 进入游戏。", "Waiting for ETS2 to enter gameplay.")
                        : new("等待 ETS2 当前地图就绪。", "Waiting for the current ETS2 map."), data);
                    continue;
                }
                {
                    var hostMap = standalone ? null : currentInstallation.GetMapData();
                    if (!ReferenceEquals(checkedInstallation, currentInstallation) || now >= mountCheck
                        || (mapScanner is not null && !ReferenceEquals(installationMap, hostMap)))
                    {
                        checkedInstallation = currentInstallation;
                        mountCheck = now.AddSeconds(5);
                        var log = currentInstallation.GetLogFileContents().ToArray();
                        var mount = OfficialArchiveMount.ResolveGameLog(currentInstallation.Path, log);
                        if (mount.ArchivePaths.Count == 0)
                        {
                            // The host can still report the installation while ETS2 unloads its archives.
                            if (await ReleaseMapAsync(now))
                            {
                                data = source.Capture();
                                now = DateTimeOffset.UtcNow;
                            }
                        }
                        else
                        {
                            string nextSignature = mount.Signature;
                            mapScanner ??= new BackgroundMapScanner(cancellationToken: token);
                            if (!ReferenceEquals(installation, currentInstallation) || nextSignature != signature || !ReferenceEquals(installationMap, hostMap))
                            {
                                hostSession.ChangeMapSource(mapScanner);
                                data = source.Capture();
                                now = DateTimeOffset.UtcNow;
                                lastScanSample = null;
                                observedScanRevision = 0;
                                scanBusySince = DateTimeOffset.MinValue;
                                logOutput.ResetTargets((standalone ? "Preparing navigation map: " : "Preparing to reuse the host map and load missing nearby objects: ") + currentInstallation.Path, now);
                                gameLog = log;
                                resourceVersion++;
                                installation = currentInstallation;
                                installationMap = hostMap;
                                signature = nextSignature;
                            }
                        }
                    }
                    bool sessionChanged = hostSession.Observe(data, now, mapScanner, processJourney: false);
                    if (mapScanner is null)
                    {
                        PublishStatus(now, new("等待 ETS2 加载地图资源。", "Waiting for ETS2 map resources."), data);
                        continue;
                    }
                    if (sessionChanged)
                        logOutput.ResetTargets(sessionChangeNotice, now);
                    mapScanner.ObserveRoute(data.NavigationRoute.GeometryGeneration);
                    var preparation = mapScanner.AdoptReady();
                    if (preparation.IsPrepared)
                        logOutput.Change("map-preparation", standalone?"Nearby navigation data is ready.":"Global map preparation completed.", now);
                    else if (preparation.Error is not null)
                        logOutput.Change("map-preparation", "Global map preparation failed; will retry: " + preparation.Error, now, isWarning: true);
                    if (mapScanner.Prepare(new(resourceVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        "", currentInstallation.Path, gameLog, default) { HostMap = installationMap, UseNavigationIndex = standalone }, now))
                        logOutput.Event(standalone?"Preparing nearby navigation data.":"Preparing the global map without waiting for the vehicle position.", now);
                    if (!data.CanPrepareMap(now) || data.Vehicle is not { } vehicle)
                    {
                        PlayerStatus reason = data.Vehicle switch
                        {
                            null => new("尚未收到遥测：请确认游戏已进入存档、SDK 可用，且本插件已经启用。", "No telemetry received. Waiting for an active save and SDK connection."),
                            { SdkActive: false } => new("SDK 未激活：等待游戏或玩家资料加载。", "SDK inactive; waiting for the game or profile to load."),
                            { Paused: true } => new("游戏已暂停：预警暂挂。", "Game paused; warnings suspended."),
                            { IsFinite: false } => new("遥测位置或速度无效：预警暂挂。", "Invalid telemetry position or speed; warnings suspended."),
                            _ => new("遥测已过期或 SDK 模拟时间未推进：预警暂挂。", "Telemetry is stale or SDK simulation time is not advancing; warnings suspended.")
                        };
                        if (!token.IsCancellationRequested)
                            PublishStatus(now, reason, data);
                        continue;
                    }
                    SpeechRouteSimulation.Current = new(currentInstallation.Path, gameLog,
                        new((float)vehicle.X, (float)vehicle.Y, (float)vehicle.Z));
                    // Announce after startup/session resets, before waiting for the nearby map scan.
                    hostSession.Observe(data, now, mapScanner);
                    logOutput.Change("scan-coverage", data.RouteAvailability == RouteAvailability.Available
                        ? "Map scan coverage: 1100 m nearby and "+(MapScanCoverage.LookaheadMeters/1000).ToString(System.Globalization.CultureInfo.InvariantCulture)+" km ahead on the game route; nearby map preparation has priority."
                        : "Map scan coverage: 1100 m nearby; no valid route.", now);
                    var position = new Vector3((float)vehicle.X, (float)vehicle.Y, (float)vehicle.Z);
                    var scanSample=(resourceVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),data.SessionId,vehicle.ReceivedAt);
                    if(lastScanSample!=scanSample)
                    {
                    lastScanSample=scanSample;
                    if (mapScanner.Request(new(scanSample.Item1,
                        data.SessionId, currentInstallation.Path, gameLog, position) {
                        HostMap = installationMap,
                        UseNavigationIndex = standalone,
                        Route = data.RouteAvailability == RouteAvailability.Available ? data.Route : null,
                        RouteGeneration=data.NavigationRoute.GeometryGeneration,
                        NavigationRemainingMeters = vehicle.NavigationDistanceRemainingMeters }, now))
                        logOutput.ScanStarted(position, now);
                    }
                    var scan = mapScanner.AdoptReady();
                    if (!scan.IsScanning) scanBusySince = DateTimeOffset.MinValue;
                    else if (scanBusySince == DateTimeOffset.MinValue) scanBusySince = now;
                    var nearby = scan.Map;
                    if (scan.Revision != observedScanRevision)
                    {
                        observedScanRevision = scan.Revision;
                        if (scan.Error is not null)
                            logOutput.Change("scan-error", "Background map scan failed: " + scan.Error
                                + (nearby is null ? "; will retry." : "; keeping the prepared map and retrying."), now, isWarning: true);
                        else if (nearby is not null)
                        {
                            logOutput.Change("scan-error", "The background map snapshot is ready.", now);
                            logOutput.Scanned(nearby, scan.Position, scan.Elapsed, now);
                        }
                    }
                    if (nearby is null)
                    {
                        speech?.ClearPlan();
                        PlayerStatus reason = scan.Error is not null ? new("地图暂不可用：后台地图扫描失败。", "Map unavailable: " + scan.Error)
                            : vehicle.Paused ? new("游戏已暂停：正在后台预加载附近地图，预警暂挂。", "Game paused; preloading nearby map, warnings suspended.")
                            : new("正在后台准备附近地图，等待首次扫描完成。", "Preparing nearby map; waiting for the first scan.");
                        PublishStatus(now, reason, data, isWarning: scan.Error is not null);
                        continue;
                    }
                    // Warning matching never awaits a scan. Capture current telemetry independently.
                    var latest = source.Capture();
                    if (latest.SessionId != data.SessionId)
                    {
                        var changedAt = DateTimeOffset.UtcNow;
                        if (hostSession.Observe(latest, changedAt, mapScanner, processJourney: false))
                            logOutput.ResetTargets(sessionChangeNotice, changedAt);
                        speech?.ClearPlan();
                        continue;
                    }
                    token.ThrowIfCancellationRequested();
                    mapScanner.ObserveRoute(latest.NavigationRoute.GeometryGeneration);
                    hostSession.Observe(latest, DateTimeOffset.UtcNow, mapScanner);
                    var calibrated = nearby with { Cameras = nearby.Cameras.Select(calibrations.ApplyNative).ToArray() };
                    var navigationDiagnostic=navigation.Process(latest,calibrated,DateTimeOffset.UtcNow);
                    source.Store.ExpectFerry(navigation.ExpectedFerry);
                    var diagnostic=pipeline.Process(latest,calibrated,DateTimeOffset.UtcNow,navigation.RouteLocation) with{Navigation=navigationDiagnostic,
                        TrafficLight=trafficLightReminder.Process(latest,calibrated,navigationDiagnostic,DateTimeOffset.UtcNow)};
                    guidance.Tick(latest,DateTimeOffset.UtcNow);
                    diagnostic=diagnostic with{Guidance=guidance.Diagnostic};
                    motionTrace?.Record(latest, calibrated, diagnostic, signature, currentInstallation.Path);
                    if (latest.Vehicle is { Paused: true })
                        diagnostic = diagnostic with { State = "附近地图已准备；游戏已暂停，预警暂挂。", DiagnosticState = "Nearby map ready; game paused, warnings suspended." };
                    if (scan.IsScanning && now - scanBusySince >= TimeSpan.FromSeconds(1)
                        && latest.Vehicle is not { Paused: true })
                        diagnostic = diagnostic with { State = diagnostic.State + "；地图正在后台刷新，使用已准备快照。",
                            DiagnosticState = diagnostic.DiagnosticState + " Background refresh in progress; using the prepared snapshot." };
                    Publish(diagnostic);
                }
            } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        finally
        {
            try
            {
                source.Dispose();
                logOutput.ReportFines(source.Store.DrainFines(), source.Store.Capture(DateTimeOffset.UtcNow).DroppedFineCount, DateTimeOffset.UtcNow);
            }
            finally
            {
                try
                {
                    SpeechRouteSimulation.Current = null;
                    if (motionTrace is not null) ReplayCapture.Detach(motionTrace);
                    logOutput.Event("Background scanning stopped.", DateTimeOffset.UtcNow);
                }
                finally
                {
                    if (mapScanner is not null) await mapScanner.DisposeAsync();
                }
            }
        }
    }
}
