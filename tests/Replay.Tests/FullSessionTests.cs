using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Replay;
using static Replay.Tests.RecorderTestTools;
using static Replay.Tests.ReplaySegmentTests;

namespace Replay.Tests;

public sealed class FullSessionTests
{
    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public void NonPositiveBudgetsFailBeforeAccessingTheDestination(long budget)
    {
        using var temp = new TestDirectory();
        var diagnostics = new TestDiagnostics();
        var folder = temp.At("missing");
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ReplayRecorder.StartRolling(folder, budget, default, () => 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ReplayRecorder.StartFullSession(Path.Combine(folder, "sample.log"), budget, default, () => 0, diagnostics));
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Path));
        Assert.Empty(diagnostics.Registrations);
    }

    [Fact]
    public void FullFileMatchesTheRollingSegmentsInOrderAndPreservesOtherFiles()
    {
        using var temp = new TestDirectory();
        var rollingPath = temp.At("rolling");
        var fullPath = temp.At("sample.log");
        File.WriteAllBytes(temp.At("replay.log"), [1, 2, 3]);
        File.WriteAllBytes(temp.At("part-00000001.lnr"), [4, 5, 6]);
        var session = Guid.NewGuid();
        var diagnostics = new TestDiagnostics();
        long frame = 0;
        var rolling = ReplayRecorder.StartRolling(rollingPath, 100_000_000, session, () => frame);
        var full = ReplayRecorder.StartFullSession(fullPath, 22_000_000, session, () => frame, diagnostics);
        try
        {
            Assert.Equal(0, new FileInfo(fullPath).Length);
            foreach (var size in new[] { 20_000_000, 1_000_000, 1_000_000 })
            {
                var state = new (string, ReadOnlyMemory<byte>)[] { ("Driver", Bytes(size)) };
                rolling.SaveKeyframe(state);
                full.SaveKeyframe(state);
                frame++;
            }

            Assert.Equal(21_000_000, new FileInfo(fullPath).Length);
        }
        finally
        {
            rolling.Stop();
            full.Stop();
        }

        var parts = Directory.GetFiles(rollingPath, "*.lnr").Order().ToArray();
        Assert.Equal([21_000_000L, 1_000_000], parts.Select(path => new FileInfo(path).Length));
        Assert.Equal(22_000_000, new FileInfo(fullPath).Length);
        Assert.Equal(parts.SelectMany(File.ReadAllBytes).ToArray(), File.ReadAllBytes(fullPath));
        Assert.Equal([0L, 1, 2], ReplayReader.Read(fullPath).Select(row => row.Frame));
        Assert.Equal(["Replay"], diagnostics.Registrations);
        Assert.Empty(diagnostics.Warnings);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(temp.At("replay.log")));
        Assert.Equal(new byte[] { 4, 5, 6 }, File.ReadAllBytes(temp.At("part-00000001.lnr")));
        Assert.Equal(3, Directory.GetFiles(temp.Path).Length);
        Assert.Throws<IOException>(() => ReplayRecorder.StartFullSession(fullPath, 1, session, () => 0, diagnostics));
        Assert.Equal(22_000_000, new FileInfo(fullPath).Length);
    }

    [Theory]
    [InlineData(false, 299L)]
    [InlineData(false, 300L)]
    [InlineData(true, 299L)]
    [InlineData(true, 300L)]
    public void FullBudgetAllowsAnExactUnitAndDropsOneByteOver(bool atStop, long budget)
    {
        using var temp = new TestDirectory();
        var diagnostics = new TestDiagnostics();
        long frame = 0;
        var file = temp.At("sample.log");
        var recorder = ReplayRecorder.StartFullSession(file, budget, Guid.NewGuid(), () => frame, diagnostics);
        recorder.SaveKeyframe([("Driver", Bytes(100))]);
        frame = 50;
        recorder.SaveKeyframe([("Driver", Bytes(200))]);
        Assert.Equal(100, new FileInfo(file).Length);
        if (!atStop)
        {
            frame = 100;
            recorder.Key();
            Assert.Equal(budget == 300 ? 300 : 100, new FileInfo(file).Length);
        }
        recorder.Stop();
        recorder.Stop();
        Assert.Equal(budget == 300 ? [0L, 50] : new long[] { 0 }, ReplayReader.Read(file).Select(row => row.Frame));
        if (budget == 299)
            AssertWarning(diagnostics, 50, 300, budget);
        else if (!atStop)
            AssertWarning(diagnostics, 100, 300 + new ReplayRecord(new[] { ("Driver", (ReadOnlyMemory<byte>)Value) }).Size, budget);
        else
            Assert.Empty(diagnostics.Warnings);
    }

    [Fact]
    public void OnceAUnitExhaustsTheBudgetEvenSmallerSubmissionsAreIgnored()
    {
        using var temp = new TestDirectory();
        var diagnostics = new TestDiagnostics();
        long frame = 0;
        var reads = 0;
        var file = temp.At("sample.log");
        var recorder = ReplayRecorder.StartFullSession(file, 5_000_000, Guid.NewGuid(), () =>
        {
            reads++;
            return frame;
        }, diagnostics);
        recorder.SaveKeyframe([("Driver", Bytes(2_000_000))]);
        frame = 50;
        recorder.SaveKeyframe([("Driver", Bytes(5_000_000))]);
        frame = 100;
        recorder.SaveKeyframe([("Driver", Bytes(1_000_000))]);
        recorder.SaveKeyframe(null!);
        recorder.AppendData(null!, []);
        recorder.AppendPluginRestart();
        recorder.Stop();

        Assert.Equal(3, reads);
        Assert.Equal(0, Assert.Single(ReplayReader.Read(file)).Frame);
        AssertWarning(diagnostics, 50, 7_000_000, 5_000_000);
        var next = ReplayRecorder.StartFullSession(temp.At("next.log"), 1_000_000, Guid.NewGuid(), () => frame, diagnostics);
        next.Key();
        next.Stop();
        Assert.Equal(100, Assert.Single(ReplayReader.Read(temp.At("next.log"))).Frame);
        Assert.Single(diagnostics.Warnings);
    }

    private static void AssertWarning(TestDiagnostics diagnostics, long frame, long total, long budget)
    {
        var warning = Assert.Single(diagnostics.Warnings);
        Assert.Contains("舍弃单元", warning.Template);
        Assert.Equal(new object?[] { frame, total, budget }, warning.Values);
    }

    private sealed class TestDiagnostics : IModuleLoggerRegistry, IModuleLogger
    {
        internal List<string> Registrations { get; } = [];
        internal List<(string Template, object?[] Values)> Warnings { get; } = [];

        public IModuleLogger Register(string module)
        {
            Registrations.Add(module);
            return this;
        }

        public void Write(DiagnosticLevel level, string messageTemplate, params object?[] values)
        {
            Assert.Equal(DiagnosticLevel.Warning, level);
            Warnings.Add((messageTemplate, values));
        }
    }
}
