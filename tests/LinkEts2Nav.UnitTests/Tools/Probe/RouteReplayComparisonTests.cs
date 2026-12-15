using LinkEts2Nav.Probe;
using LinkEts2Nav.Runtime;
using static LinkEts2Nav.Probe.RouteReplayComparison;

namespace LinkEts2Nav.UnitTests;

public sealed class RouteReplayComparisonTests
{
    private static readonly RandomRouteInput Input = new(1, 1, false, false, [],
        [new(0xAB, 1, 2, "prefab", 0, 1, 1, 1, 40, null, null, null, null, null)],
        [new(0, .2, 0, 2, 0, 100, 0, 55, 0, 12, 40), new(0, .8, 0, 2, 10, 100, 0, 79, 0, 12, 16)]);

    [Fact]
    public void IdenticalResultsAndSubCentimeterVariationMatch()
    {
        var left = Result("location", new Row(Field.Meters("along", 0)));
        var right = Result("location", new Row(Field.Meters("along", PositionToleranceMeters)));
        Assert.Null(FirstDifference(Input, [left, left], [left, right]));
    }

    [Fact]
    public void ReportsAllDifferencesOnTheFirstFrameThatDeviates()
    {
        var full = new Frame(new Dictionary<string, IReadOnlyList<Row>>
        {
            ["location"] = [new(Field.Exact("visit", 2), Field.Meters("along", 13))],
            ["upcoming"] = [new(Field.Exact("kind", "TurnLeft"), Field.Meters("start", 25))]
        });
        var route = new Frame(new Dictionary<string, IReadOnlyList<Row>>
        {
            ["location"] = [new(Field.Exact("visit", 3), Field.Meters("along", 13.02))],
            ["upcoming"] = [new(Field.Exact("kind", "TurnRight"), Field.Meters("start", 25.002))]
        });

        var report = Assert.IsType<Divergence>(FirstDifference(Input, [full, full], [full, route]));
        Assert.Equal(2, report.FrameNumber);
        Assert.Equal((100, 0, 79), (report.X, report.Y, report.Z));
        Assert.Equal("00000000000000AB", report.ComponentUid);
        Assert.Equal("0000000000000001", report.StartNodeUid);
        Assert.Equal("0000000000000002", report.EndNodeUid);
        Assert.Equal(new[] { "visit", "along", "kind" }, report.Differences.Select(d => d.Field));
        var along = report.Differences[1];
        Assert.Equal(13, along.FullMap!.Value.GetDouble());
        Assert.Equal(13.02, along.PerRoute!.Value.GetDouble());
        Assert.Equal(PositionToleranceMeters, along.ToleranceMeters);
    }

    [Fact]
    public void ProjectionPointUsesWorldDistanceInThreeDimensions()
    {
        var full = Result("location", new Row(Field.Point("point", 0, 0, 0)));
        var route = Result("location", new Row(Field.Point("point", .009, .009, 0)));
        var report = Assert.IsType<Divergence>(FirstDifference(Input, [full, full], [full, route]));
        Assert.Equal(2, report.FrameNumber);
        Assert.Equal("point", Assert.Single(report.Differences).Field);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("reordered")]
    [InlineData("late")]
    public void SpeechIsComparedInTriggerFrameAndPlaybackOrder(string change)
    {
        var a = new Row(Field.Exact("text", "A"));
        var b = new Row(Field.Exact("text", "B"));
        var full = Result("speech.played", a, b);
        var empty = Result("speech.played");
        var partial = change switch
        {
            "missing" => new[] { Result("speech.played", a), empty },
            "reordered" => new[] { Result("speech.played", b, a), empty },
            "late" => new[] { Result("speech.played", a), Result("speech.played", b) },
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };

        var report = Assert.IsType<Divergence>(FirstDifference(Input, [full, empty], partial));
        Assert.Equal(1, report.FrameNumber);
        Assert.All(report.Differences, difference => Assert.Equal("speech.played", difference.Observation));
        Assert.Equal(change == "reordered" ? 1 : 2, report.Differences[0].FrameOrder);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void StopsAreReportedAtTheFirstMissingFrame(int completed)
    {
        var frame = Result("location");
        var report = Assert.IsType<Divergence>(FirstDifference(Input, [frame, frame], Enumerable.Repeat(frame, completed).ToArray()));
        Assert.Equal(completed + 1, report.FrameNumber);
        var difference = Assert.Single(report.Differences);
        Assert.Equal("frame", difference.Observation);
        Assert.True(difference.FullMap!.Value.GetBoolean());
        Assert.False(difference.PerRoute!.Value.GetBoolean());
    }

    private static Frame Result(string group, params Row[] rows)
        => new(new Dictionary<string, IReadOnlyList<Row>> { [group] = rows });
}
