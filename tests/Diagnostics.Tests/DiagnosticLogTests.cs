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
        var diagnostics = DiagnosticLog.Start(directory.FullName, id, () => frame, DiagnosticLevel.Information);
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
    public async Task AWriterWaitingForTheLogLockRetainsItsSubmissionFrame()
    {
        using var console = new CapturedConsole();
        var frame = 87L;
        var reads = 0;
        var formatting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var diagnostics = DiagnosticLog.Start(directory.FullName, Guid.NewGuid(), () =>
        {
            var value = Interlocked.Read(ref frame);
            if (Interlocked.Increment(ref reads) == 2) captured.TrySetResult();
            return value;
        }, DiagnosticLevel.Debug);
        var input = diagnostics.Register("GameInput");
        var map = diagnostics.Register("GDM");
        var token = TestContext.Current.CancellationToken;
        var first = Task.Run(() => input.Write(DiagnosticLevel.Debug, "Holding {$Value}",
            new BlockingValue(formatting, release)), token);
        var second = Task.CompletedTask;
        try
        {
            await formatting.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            second = Task.Run(() => map.Write(DiagnosticLevel.Debug, "Queued"), token);
            await captured.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Interlocked.Exchange(ref frame, 88);
        }
        finally
        {
            release.Set();
            try { await Task.WhenAll(first, second); }
            finally { diagnostics.Stop(); }
        }

        var lines = directory.GetFiles("*.log").SelectMany(file => File.ReadLines(file.FullName));
        var queued = Assert.Single(lines, line => line.EndsWith("[87] [GDM] Queued"));
        Assert.Contains(queued, console.Output);
        Assert.Equal(2, reads);
    }

    private sealed class BlockingValue(TaskCompletionSource formatting, ManualResetEventSlim release)
    {
        public override string ToString()
        {
            formatting.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(15));
            return "log lock";
        }
    }

    [Fact]
    public void BlockedFileWriteReportsOnceAndDoesNotStopTheCaller()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Requires mandatory Windows byte-range locks.");
            return;
        }
        var diagnostics = DiagnosticLog.Start(directory.FullName, Guid.NewGuid(), () => 1, DiagnosticLevel.Information);
        var log = diagnostics.Register("GameInput");
        using var console = new CapturedConsole();
        try
        {
            log.Write(DiagnosticLevel.Debug, "Ready");
            var file = Assert.Single(directory.GetFiles("*.log"));
            using var blocker = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            blocker.Lock(blocker.Length, 4096);
            log.Write(DiagnosticLevel.Information, "First attempt");
            log.Write(DiagnosticLevel.Information, "Second attempt");
        }
        finally { diagnostics.Stop(); }

        Assert.Contains("诊断日志文件操作失败", Assert.Single(console.Error));
        Assert.Collection(console.Output,
            first => Assert.EndsWith("First attempt", first),
            second => Assert.EndsWith("Second attempt", second));
    }

    [Theory]
    [InlineData(false, DiagnosticLevel.Debug, 4)]
    [InlineData(false, DiagnosticLevel.Information, 3)]
    [InlineData(false, DiagnosticLevel.Warning, 2)]
    [InlineData(false, DiagnosticLevel.Error, 1)]
    [InlineData(true, DiagnosticLevel.Debug, 4)]
    [InlineData(true, DiagnosticLevel.Information, 3)]
    [InlineData(true, DiagnosticLevel.Warning, 2)]
    [InlineData(true, DiagnosticLevel.Error, 1)]
    public void ConsoleFiltersIndependentlyOfFileLogging(bool useFile, DiagnosticLevel minimum, int count)
    {
        using var console = new CapturedConsole();
        var existing = directory.CreateSubdirectory("existing");
        var oldLog = Path.Combine(existing.FullName, "diagnostics-old.log");
        File.WriteAllText(oldLog, "old log");
        var modified = File.GetLastWriteTimeUtc(oldLog);
        var path = Path.Combine(directory.FullName, "current");
        var id = Guid.NewGuid();
        var diagnostics = DiagnosticLog.Start(useFile ? path : null, id, () => 7, minimum);
        try
        {
            var log = diagnostics.Register("GameInput");
            foreach (var level in Enum.GetValues<DiagnosticLevel>())
                log.Write(level, "Message {Level} from {NavModule} at {NavFrame} in {NavSession}",
                    level.ToString(), "another module", 42, "another session");
        }
        finally { diagnostics.Stop(); }

        var actual = console.Output.Concat(console.Error).ToArray();
        Assert.Equal(count, actual.Length);
        var labels = new[] { "DBG", "INF", "WRN", "ERR" };
        var expected = Enum.GetValues<DiagnosticLevel>().Select(level =>
            $"[{labels[(int)level]}] [{id}] [7] [GameInput] Message {level} from another module at 42 in another session")
            .ToArray();
        var visible = expected.Skip((int)minimum).ToArray();
        Assert.Equal(visible.Take(Math.Max(0, count - 2)), console.Output.Select(WithoutTimestamp));
        Assert.Equal(visible.TakeLast(Math.Min(2, count)), console.Error.Select(WithoutTimestamp));
        if (useFile)
        {
            var file = Assert.Single(Directory.GetFiles(path, "*.log"));
            var lines = File.ReadAllLines(file);
            Assert.Equal(expected, lines.Select(WithoutTimestamp));
            Assert.Equal(lines.Skip((int)minimum), actual);
        }
        else
        {
            Assert.Equal(existing.FullName, Assert.Single(directory.GetDirectories()).FullName);
            Assert.Equal(oldLog, Assert.Single(directory.GetFiles("*", SearchOption.AllDirectories)).FullName);
            Assert.Equal("old log", File.ReadAllText(oldLog));
            Assert.Equal(modified, File.GetLastWriteTimeUtc(oldLog));
        }

        static string WithoutTimestamp(string line) => line[(line.IndexOf(' ') + 1)..];
    }

    [Fact]
    public void ConsoleWriteFailureDoesNotInterruptTheFileOrCloseTheProcessStreams()
    {
        using var console = new CapturedConsole();
        using var broken = new BrokenWriter();
        var diagnostics = DiagnosticLog.Start(directory.FullName, Guid.NewGuid(), () => 1, DiagnosticLevel.Debug);
        try
        {
            var log = diagnostics.Register("Main");
            Console.SetOut(broken);
            Console.SetError(broken);
            log.Write(DiagnosticLevel.Information, "First");
            log.Write(DiagnosticLevel.Warning, "Second");
            console.RestoreCapture();
            log.Write(DiagnosticLevel.Information, "Recovered");
        }
        finally { diagnostics.Stop(); }

        Console.WriteLine("Still open");
        Console.Error.WriteLine("Also open");
        Assert.Equal(2, broken.Attempts);
        Assert.Collection(console.Output,
            first => Assert.EndsWith("Recovered", first),
            second => Assert.Equal("Still open", second));
        Assert.Equal("Also open", Assert.Single(console.Error));
        var lines = File.ReadAllLines(Assert.Single(directory.GetFiles()).FullName);
        Assert.Collection(lines,
            first => Assert.EndsWith("First", first),
            second => Assert.EndsWith("Second", second),
            third => Assert.EndsWith("Recovered", third));
    }

    [Fact]
    public void BrokenStandardErrorDoesNotTurnAnInvalidFileDestinationIntoAStartupFailure()
    {
        using var console = new CapturedConsole();
        using var closed = new StringWriter();
        closed.Dispose();
        Console.SetError(closed);
        var diagnostics = DiagnosticLog.Start("invalid\0path", Guid.NewGuid(), () => 1, DiagnosticLevel.Information);
        try
        {
            var log = diagnostics.Register("Main");
            log.Write(DiagnosticLevel.Warning, "Standard error is closed");
            log.Write(DiagnosticLevel.Information, "Continued after startup");
        }
        finally { diagnostics.Stop(); }

        Assert.EndsWith("Continued after startup", Assert.Single(console.Output));
    }

    [Fact]
    public void StoppingOneSessionLeavesTheOtherSessionAndItsFilterInPlace()
    {
        using var console = new CapturedConsole();
        var live = DiagnosticLog.Start(directory.FullName, Guid.NewGuid(), () => 50, DiagnosticLevel.Warning);
        var playback = DiagnosticLog.Start(null, Guid.NewGuid(), () => 20, DiagnosticLevel.Debug);
        try
        {
            var playbackLog = playback.Register("Playback");
            var liveLog = live.Register("Live");
            playbackLog.Write(DiagnosticLevel.Debug, "Debug from playback");
            liveLog.Write(DiagnosticLevel.Information, "Only in file");
            playback.Stop();
            playback.Stop();
            Assert.Throws<ObjectDisposedException>(() => playback.Register("Main"));
            Assert.Throws<ObjectDisposedException>(() => playbackLog.Write(DiagnosticLevel.Error, "Stopped"));
            liveLog.Write(DiagnosticLevel.Warning, "Still live");
        }
        finally
        {
            live.Stop();
            playback.Stop();
        }

        Assert.EndsWith("[20] [Playback] Debug from playback", Assert.Single(console.Output));
        Assert.EndsWith("[50] [Live] Still live", Assert.Single(console.Error));
        Assert.Collection(File.ReadAllLines(Assert.Single(directory.GetFiles()).FullName),
            first => Assert.EndsWith("Only in file", first),
            second => Assert.EndsWith("Still live", second));
    }

    private sealed class CapturedConsole : IDisposable
    {
        private readonly TextWriter originalOut = Console.Out;
        private readonly TextWriter originalError = Console.Error;
        private readonly StringWriter stdout = new();
        private readonly StringWriter stderr = new();

        internal CapturedConsole() => RestoreCapture();
        internal string[] Output => Lines(stdout);
        internal string[] Error => Lines(stderr);

        internal void RestoreCapture()
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }

        public void Dispose()
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            stdout.Dispose();
            stderr.Dispose();
        }

        private static string[] Lines(StringWriter writer) =>
            writer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
    }

    private sealed class BrokenWriter : StringWriter
    {
        internal int Attempts { get; private set; }

        public override void Write(string? value)
        {
            Attempts++;
            throw new IOException("The output stream is closed.");
        }
    }

    [Fact]
    public void RotationKeepsOnlyTheSevenLatestFiles()
    {
        var diagnostics = DiagnosticLog.Start(directory.FullName, Guid.NewGuid(), () => 0, DiagnosticLevel.Error);
        try
        {
            var log = diagnostics.Register("Main");
            // Keep individual writes small while crossing the real 10 MB limit in one session.
            var padding = new string('字', 33_334);
            for (var i = 0; i < 10; i++)
            {
                log.Write(DiagnosticLevel.Information, "Entry {Number}", i);
                if (i < 9)
                    for (var j = 0; j < 100; j++)
                        log.Write(DiagnosticLevel.Information, "{Padding}", padding);
            }
        }
        finally { diagnostics.Stop(); }

        var files = directory.GetFiles("*.log");
        Assert.Equal(7, files.Length);
        Assert.Equal(6, files.Count(file => file.Length >= 10_000_000));
        var contents = files.Select(file => File.ReadLines(file.FullName).First()).ToArray();
        for (var i = 3; i < 10; i++)
            Assert.Contains(contents, line => line.Contains($"Entry {i}"));
    }

    public void Dispose() => directory.Delete(recursive: true);
}
