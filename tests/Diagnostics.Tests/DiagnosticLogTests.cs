using LinkEts2Nav.Diagnostics;

namespace Diagnostics.Tests;

public sealed class DiagnosticLogTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("diagnostics-test-");

    [Fact]
    public void RegisteredLoggersKeepTheirModuleAndUseTheFrameAtSubmission()
    {
        var id = Guid.NewGuid();
        var frame = 0L;
        var diagnostics = DiagnosticLog.Start(directory.FullName, id, () => frame);
        var input = diagnostics.Register("GameInput");
        var map = diagnostics.Register("GDM");
        try
        {
            input.Write(DiagnosticLevel.Debug, "Waiting");
            frame = 40;
            map.Write(DiagnosticLevel.Information, "Loading {Sector}", 101);
            frame = 42;
            input.Write(DiagnosticLevel.Warning, "Dropped {Count} messages", 3);
            map.Write(DiagnosticLevel.Error, "Failed to load {Sector}", 101);
            map.Write(DiagnosticLevel.Debug, "Read {Module} at {Frame} in {SessionId}", "Main", 5, "previous");
        }
        finally { diagnostics.Stop(); }

        diagnostics.Stop();
        Assert.Throws<ObjectDisposedException>(() => diagnostics.Register("Ui"));
        Assert.Throws<ObjectDisposedException>(() => input.Write(DiagnosticLevel.Debug, "Late"));
        Assert.All(directory.GetFiles(), file => Assert.Equal(".log", file.Extension));
        var lines = directory.GetFiles().OrderBy(f => f.Name).SelectMany(f => File.ReadLines(f.FullName)).ToArray();
        Assert.Collection(lines,
            line => Assert.EndsWith($"[DBG] [{id}] [0] [GameInput] Waiting", line),
            line => Assert.EndsWith($"[INF] [{id}] [40] [GDM] Loading 101", line),
            line => Assert.EndsWith($"[WRN] [{id}] [42] [GameInput] Dropped 3 messages", line),
            line => Assert.EndsWith($"[ERR] [{id}] [42] [GDM] Failed to load 101", line),
            line => Assert.EndsWith($"[DBG] [{id}] [42] [GDM] Read Main at 5 in previous", line));
    }

    [Fact]
    public void BlockedFileWriteReportsOnceAndDoesNotStopTheCaller()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Requires mandatory Windows byte-range locks.");
            return;
        }
        var diagnostics = DiagnosticLog.Start(directory.FullName, Guid.NewGuid(), () => 1);
        var log = diagnostics.Register("GameInput");
        var original = Console.Error;
        using var warnings = new StringWriter();
        try
        {
            log.Write(DiagnosticLevel.Information, "Ready");
            var file = Assert.Single(directory.GetFiles("*.log"));
            using var blocker = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            blocker.Lock(blocker.Length, 4096);
            Console.SetError(warnings);
            log.Write(DiagnosticLevel.Information, "First attempt");
            log.Write(DiagnosticLevel.Information, "Second attempt");
        }
        finally
        {
            Console.SetError(original);
            diagnostics.Stop();
        }
        var warning = Assert.Single(warnings.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("诊断日志", warning);
    }

    [Fact]
    public void RotationKeepsOnlyTheSevenLatestFiles()
    {
        var diagnostics = new DiagnosticLog(directory.FullName, Guid.NewGuid(), () => 0, fileSize: 64);
        var log = diagnostics.Register("Main");
        try
        {
            for (var i = 0; i < 10; i++)
                log.Write(DiagnosticLevel.Information, "Entry {Number}", i);
        }
        finally { diagnostics.Stop(); }

        var files = directory.GetFiles("*.log");
        Assert.Equal(7, files.Length);
        var contents = files.Select(file => File.ReadAllText(file.FullName)).ToArray();
        for (var i = 3; i < 10; i++)
            Assert.Contains(contents, line => line.Contains($"Entry {i}"));
    }

    public void Dispose() => directory.Delete(recursive: true);
}
