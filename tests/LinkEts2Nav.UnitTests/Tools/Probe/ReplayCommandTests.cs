using System.Text.Json;
using LinkEts2Nav.Probe;
using LinkEts2Nav.Runtime;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Replay")]
public sealed class ReplayCommandTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("link-nav-replay-");

    [Fact]
    public void InspectsRotationGapsSessionAndRouteChanges()
    {
        Trace("motion.previous.jsonl", Row(7, 0, "a", Nodes(90)), Row(8, 1, "b", []));
        Trace("motion.jsonl", Row(10, 3, "b", null), Row(11, 4, "b", Nodes(60)));
        var result = Run("inspect", "--input", directory.FullName);
        Assert.Equal(0, result.Status);
        using var json = JsonDocument.Parse(result.Output);
        var recording = Assert.Single(json.RootElement.GetProperty("recordings").EnumerateArray());
        Assert.Equal(7, recording.GetProperty("fromFrame").GetInt64());
        Assert.Equal(Start.AddSeconds(4), recording.GetProperty("toTime").GetDateTimeOffset());
        var gap = Assert.Single(recording.GetProperty("dropped").EnumerateArray());
        Assert.Equal(9, gap.GetProperty("fromFrame").GetInt64());
        Assert.Equal(9, gap.GetProperty("toFrame").GetInt64());
        Assert.Equal(10, Assert.Single(recording.GetProperty("missingRouteNodes").EnumerateArray()).GetInt64());
        Assert.Equal(new[] { "a", "b", "b", "b" },
            recording.GetProperty("changes").EnumerateArray().Select(change => change.GetProperty("sessionId").GetString()));
    }

    [Fact]
    public void TimeSelectionRestoresTheLatestFullNodesEvenWhenTheRevisionIsUnchanged()
    {
        Trace("motion.jsonl", Row(7, 0, "a", Nodes(90)), Row(8, 1, "a", Nodes(60)), Row(9, 2, "a", null));
        var output = Path.Combine(directory.FullName, "fixture.json");
        var result = Fixture(output, "--from-time", Start.AddSeconds(2).ToString("O"), "--to-time", Start.AddSeconds(2).ToString("O"));
        Assert.Equal(0, result.Status);
        var fixture = JsonSerializer.Deserialize<IngressReplayFixture>(File.ReadAllText(output), ReplayFixture.Json)!;
        var frame = Assert.Single(fixture.Samples);
        Assert.Equal(9, frame.Frame);
        Assert.Equal(Start.AddSeconds(2), frame.ReceivedAt);
        Assert.Equal(60, fixture.NodeLists[frame.Nodes][0].DistanceToEndMeters);
    }

    [Fact]
    public void LegacyTraceAdvancesTheStableRoutePointerAndRestoresOmittedNodes()
    {
        RouteNode[] full = [new(3, 120, 30), .. Nodes(90)];
        Trace("motion.jsonl", Row(7, 0, "a", full), Row(8, 1, "a", Nodes(60)), Row(9, 2, "a", null));
        var cursor = new NavigationRouteCursor();
        var states = new ReplayReader(directory.FullName).Frames.Select(frame =>
            cursor.Observe(new(null, RouteSnapshot.Parse(frame.Nodes!, frame.Row.Route.ReceivedAt),
                frame.Row.RouteAvailability, frame.Row.SessionId, false))).ToArray();

        Assert.Equal(new[] { 0, 1, 1 }, states.Select(state => state.CurrentNodeIndex));
        Assert.All(states, state => Assert.Same(states[0].FullRoute, state.FullRoute));
        Assert.Equal(60, states[2].LatestDistanceToEnd(1));
        Assert.Equal(90, states[2].FullRoute.Nodes[1].DistanceToEndMeters);
    }

    [Fact]
    public void MissingFramesAndMissingPrefixAreDistinctFromMalformedInput()
    {
        Trace("motion.previous.jsonl", Row(7, 0, "a", Nodes(90)));
        Trace("motion.jsonl", Row(9, 2, "a", null), Row(10, 3, "a", Nodes(60)));
        var output = Path.Combine(directory.FullName, "fixture.json");
        var missing = Fixture(output, "--frame", "9");
        Assert.Equal(3, missing.Status);
        Assert.Contains("preceding full node list", missing.Error);
        var dropped = Fixture(output, "--from-frame", "7", "--to-frame", "10");
        Assert.Equal(3, dropped.Status);
        using var error = JsonDocument.Parse(dropped.Error);
        var gap = Assert.Single(error.RootElement.GetProperty("details").GetProperty("dropped").EnumerateArray());
        Assert.Equal(8, gap.GetProperty("toFrame").GetInt64());
        Assert.False(File.Exists(output));
        File.WriteAllText(Path.Combine(directory.FullName, "motion.jsonl"), "{");
        Assert.Equal(4, Fixture(output, "--frame", "9").Status);
        Assert.Equal(2, Fixture(output, "--frame", "9", "--to-frame", "9").Status);
    }

    [Fact]
    public void RestartedRecorderRequiresAnUnambiguousFrameSelection()
    {
        Trace("motion.previous.jsonl", Row(1, 0, "a", Nodes(90)));
        Trace("motion.jsonl", Row(1, 1, "b", Nodes(60)));
        var output = Path.Combine(directory.FullName, "fixture.json");
        Assert.Equal(3, Fixture(output, "--frame", "1").Status);
        Assert.Equal(0, Fixture(output, "--recording", "2", "--frame", "1").Status);
        Assert.Equal(4, Fixture(output, "--recording", "2", "--frame", "1").Status);
        Assert.Equal(0, Run("fixture", "--help").Status);
    }

    [Fact]
    public void GuidanceIncludesRecordedTimingAndIdentifiesOlderFramesWithoutEvidence()
    {
        Trace("motion.jsonl", Row(7, 0, "a", Nodes(90)),
            Row(8, 1, "a", null, new { Actions = new[] { new { FirstStageMeters = 500, SpokenPreviewMeters = 350 } } }));
        var result = Run("guidance", "--input", directory.FullName, "--from-frame", "7", "--to-frame", "8");
        Assert.Equal(0, result.Status);
        using var json = JsonDocument.Parse(result.Output);
        var frames = json.RootElement.GetProperty("frames").EnumerateArray().ToArray();
        Assert.Equal(JsonValueKind.Null, frames[0].GetProperty("guidance").ValueKind);
        var action = Assert.Single(frames[1].GetProperty("guidance").GetProperty("Actions").EnumerateArray());
        Assert.Equal(500, action.GetProperty("FirstStageMeters").GetInt32());
        Assert.Equal(350, action.GetProperty("SpokenPreviewMeters").GetInt32());
    }

    private static RouteNode[] Nodes(float remaining) => [new(1, remaining, 15), new(2, 0, 0)];

    private static object Row(int frame, int seconds, string session, RouteNode[]? nodes, object? guidance = null) => new
    {
        Schema = 1, Sequence = frame, UpdatedAt = Start.AddSeconds(seconds), SessionId = session,
        ResourceId = "test-resource", RouteAvailability = nodes is { Length: 0 } ? RouteAvailability.None : RouteAvailability.Available,
        Route = new { Revision = "unchanged-revision", Availability = RouteAvailability.Available, ReceivedAt = Start.AddSeconds(seconds), Nodes = nodes },
        Guidance = guidance
    };

    private void Trace(string name, params object[] rows)
        => File.WriteAllLines(Path.Combine(directory.FullName, name), rows.Select(row => JsonSerializer.Serialize(row)));

    private (int Status, string Output, string Error) Fixture(string destination, params string[] selection)
        => Run(["fixture", "--input", directory.FullName, "--component", ReplayFixture.Ingress, "--output", destination, .. selection]);

    private static (int Status, string Output, string Error) Run(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        int status = ReplayCommand.Run(args, output, error);
        return (status, output.ToString(), error.ToString());
    }

    public void Dispose()
    {
        foreach (var file in directory.EnumerateFiles()) file.Delete();
        directory.Delete();
    }
}
