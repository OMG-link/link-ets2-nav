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
                var diagnostics = DiagnosticLog.Start(path, session.Id, session.CurrentFrame);
                session.OnStop(diagnostics.Stop);
                var log = diagnostics.Register("Main");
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
            if (blocked)
                Assert.Equal("obstacle", File.ReadAllText(path));
            else
            {
                var lines = Directory.GetFiles(path, "*.log").Order().SelectMany(File.ReadLines).ToArray();
                Assert.Equal(4, lines.Length);
                for (var i = 0; i < lines.Length; ++i)
                    Assert.Contains($"[{sessions[i / 2]}] [{frames[i]}] [Main] Frame started", lines[i]);
            }
        }
        finally { directory.Delete(recursive: true); }
    }
}
