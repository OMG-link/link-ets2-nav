using LinkEts2Nav;
using LinkEts2Nav.Diagnostics;

namespace Main.Tests;

[Trait("Group", "CrossModule")]
public sealed class SessionLoggingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FramesAndRestartsRunEvenWhenTheLogDirectoryIsBlocked(bool blocked)
    {
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var directory = Directory.CreateTempSubdirectory("NavigationSession-");
        var originalOut = Console.Out;
        var originalError = Console.Error;
        using var output = new StringWriter();
        using var errors = new StringWriter();
        Console.SetOut(output);
        Console.SetError(errors);
        try
        {
            var path = Path.Combine(directory.FullName, "logs");
            if (blocked) File.WriteAllText(path, "obstacle");
            var sessions = new List<Guid>();
            var frames = new List<long>();
            NavigationSession.Run(exit.Token, session =>
            {
                sessions.Add(session.Id);
                Assert.Equal(0, session.CurrentFrame());
                var diagnostics = DiagnosticLog.Start(path, session.Id, session.CurrentFrame, DiagnosticLevel.Information);
                session.OnStop(diagnostics.Stop);
                var log = diagnostics.Register("Driver");
                session.StartMainLoop(() =>
                {
                    frames.Add(session.CurrentFrame());
                    log.Write(DiagnosticLevel.Information, "Frame started");
                    if (session.CurrentFrame() != 2) return;
                    if (sessions.Count == 1) session.RequestRestart();
                    else exit.Cancel();
                });
            });

            Assert.Equal([1L, 2L, 1L, 2L], frames);
            Assert.Equal(2, sessions.Distinct().Count());
            var console = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(4, console.Length);
            for (var i = 0; i < console.Length; i++)
                Assert.Contains($"[INF] [{sessions[i / 2]}] [{frames[i]}] [Driver] Frame started", console[i]);

            if (blocked)
            {
                Assert.Equal("obstacle", File.ReadAllText(path));
                var warnings = errors.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal(2, warnings.Length);
                Assert.All(warnings, warning => Assert.Contains("诊断日志文件操作失败", warning));
            }
            else
            {
                var lines = Directory.GetFiles(path, "*.log").Order().SelectMany(File.ReadLines).ToArray();
                Assert.Equal(4, lines.Length);
                for (var i = 0; i < lines.Length; ++i)
                    Assert.Contains($"[{sessions[i / 2]}] [{frames[i]}] [Driver] Frame started", lines[i]);
            }
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            directory.Delete(recursive: true);
        }
    }
}
