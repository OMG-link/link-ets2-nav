using System.Numerics;
using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using TruckLib.ScsMap;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Runtime")]
public sealed class NavigationLogReporterTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 6, 12, 0, 0, TimeSpan.Zero);
    private static CameraDiagnostic Camera(string decision = "Uncalibrated", bool verified = false, double distance = 400)
        => new("camera-1", "speedcam.20", distance, verified, decision);
    private static NavDiagnosticSnapshot Snapshot(DateTimeOffset time, params CameraDiagnostic[] cameras)
        => new(time, "Scan active", "Available", cameras.Length, cameras, VehiclePosition: "100, 0, 200");

    [Fact]
    public void UnchangedStateLogsImmediatelyThenOnlyEveryThirtySeconds()
    {
        var messages = new List<string>();
        var reporter = new NavigationLogReporter(messages.Add, messages.Add);
        for (int i = 0; i < 150; i++) reporter.Status("Waiting for telemetry", Now.AddMilliseconds(i * 200));
        Assert.Single(messages);
        reporter.Status("Waiting for telemetry", Now.AddSeconds(30));
        Assert.Equal(2, messages.Count);
        Assert.NotEqual(messages[0], messages[1]); // Host logger must not collapse heartbeats.
    }

    [Fact]
    public void ChangedStateLogsImmediatelyWithoutWaitingForHeartbeat()
    {
        var messages = new List<string>();
        var reporter = new NavigationLogReporter(messages.Add);
        reporter.Status("Waiting for map", Now);
        reporter.Status("Scan active", Now.AddSeconds(1));
        Assert.Equal(2, messages.Count);
    }

    [Fact]
    public void RepeatedMapFailureIsVisibleWithoutFiveSecondRetrySpam()
    {
        var warnings = new List<string>();
        var reporter = new NavigationLogReporter(_ => { }, warnings.Add);
        for (int i = 0; i <= 6; i++)
            reporter.Status("Map unavailable: radar coverage resources", Now.AddSeconds(i * 5), isWarning: true);
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, text => Assert.Contains("radar", text));
    }

    [Fact]
    public void DistanceUpdatesDoNotRepeatCameraDiscovery()
    {
        var messages = new List<string>();
        var reporter = new NavigationLogReporter(messages.Add);
        reporter.Report(Snapshot(Now, Camera()));
        reporter.Report(Snapshot(Now.AddMilliseconds(200), Camera(distance: 395)));
        Assert.Single(messages, text => text.Contains("Camera detected"));
    }

    [Fact]
    public void CalibrationOrDecisionChangesAreLoggedImmediately()
    {
        var messages = new List<string>();
        var reporter = new NavigationLogReporter(messages.Add);
        reporter.Report(Snapshot(Now, Camera()));
        reporter.Report(Snapshot(Now.AddSeconds(1), Camera("Ahead on the route", true)));
        Assert.Single(messages, text => text.Contains("Target decision changed") && text.Contains("Ahead on the route"));
    }

    [Fact]
    public void PausedSnapshotsDoNotPretendCameraDisappeared()
    {
        var messages = new List<string>();
        var reporter = new NavigationLogReporter(messages.Add);
        reporter.Report(Snapshot(Now, Camera()));
        reporter.Report(new(Now.AddSeconds(1), "Paused", "Available", 0, []));
        reporter.Report(Snapshot(Now.AddSeconds(2), Camera()));
        Assert.DoesNotContain(messages, text => text.Contains("Target left"));
        Assert.Single(messages, text => text.Contains("Camera detected"));
    }

    [Fact]
    public void LeavingActiveScanIsLoggedOnceWithoutClaimingCameraWasPassed()
    {
        var messages = new List<string>();
        var reporter = new NavigationLogReporter(messages.Add);
        reporter.Report(Snapshot(Now, Camera()));
        reporter.Report(Snapshot(Now.AddSeconds(1)));
        reporter.Report(Snapshot(Now.AddSeconds(2)));
        Assert.Single(messages, text => text.Contains("Target left") && text.Contains("does not indicate"));
    }

    [Fact]
    public void RepeatedEncountersAlwaysLogTheirActualWarningEvent()
    {
        var messages = new List<string>();
        var reporter = new NavigationLogReporter(messages.Add);
        var warning = new CameraWarning("camera-1", 300, WarningDistanceKind.Road);
        reporter.Triggered(warning, Now);
        reporter.Triggered(warning, Now.AddMinutes(1));
        Assert.Equal(2, messages.Count);
        Assert.All(messages, text => Assert.Contains("requesting warning audio playback", text));
    }

    [Fact]
    public void UnchangedScanResultsAreSummarizedWithoutLoggingEveryMovement()
    {
        var messages = new List<string>();
        var reporter = new NavigationLogReporter(messages.Add);
        var nearby = new NearbyMapSnapshot(new TruckLib.ScsMap.Map(), [], [], [new SectorCoordinate(0, 0)]);
        reporter.Scanned(nearby, Vector3.Zero, TimeSpan.FromMilliseconds(12), Now);
        reporter.Scanned(nearby, Vector3.UnitX * 25, TimeSpan.FromMilliseconds(15), Now.AddSeconds(1));
        Assert.Single(messages);
        reporter.Scanned(nearby, Vector3.UnitX * 500, TimeSpan.FromMilliseconds(10), Now.AddSeconds(30));
        Assert.Equal(2, messages.Count);
    }

    [Fact]
    public void CalibrationReloadLogsOnlyWhenItsOutcomeChanges()
    {
        var messages = new List<string>();
        var reporter = new NavigationLogReporter(messages.Add, messages.Add);
        reporter.Change("calibration", "No calibration", Now);
        reporter.Change("calibration", "No calibration", Now.AddSeconds(5));
        reporter.Change("calibration", "Invalid configuration format", Now.AddSeconds(10), true);
        reporter.Change("calibration", "Loaded one entry", Now.AddSeconds(15));
        Assert.Equal(3, messages.Count);
    }

    [Fact]
    public void FineBatchLogsCameraAndLaterFatigueSeparately()
    {
        var messages = new List<string>();
        var reporter = new NavigationLogReporter(messages.Add);
        var pose = new VehicleSnapshot(123, 4, 567, .25, 20, 1000, true, false, 100, Now);
        FineObservation[] observations =
        [
            new("speeding_camera", 550, pose, Now) { Sequence = 1, EventFlag = true },
            new("avoid_sleeping", 150, pose, Now.AddMilliseconds(20)) { Sequence = 2, EventFlag = false }
        ];
        reporter.ReportFines(observations, 0, Now.AddSeconds(5));
        Assert.Equal(2, messages.Count);
        Assert.Contains("speeding_camera", messages[0]);
        Assert.Contains("avoid_sleeping", messages[1]);
        Assert.Contains("flag=False", messages[1]);
        Assert.Contains("heading=", messages[0]);
    }

    [Fact]
    public void FineQueueOverflowIsVisibleWithoutRepeatingSameWarning()
    {
        var warnings = new List<string>();
        var reporter = new NavigationLogReporter(_ => { }, warnings.Add);
        reporter.ReportFines([], 1, Now);
        reporter.ReportFines([], 1, Now.AddSeconds(1));
        reporter.ReportFines([], 2, Now.AddSeconds(2));
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, message => Assert.Contains("overflowed", message));
    }
}
