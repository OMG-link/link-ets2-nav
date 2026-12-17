using System.Runtime.Versioning;
using System.Text.Json;
using LinkEts2Nav;
using LinkEts2Nav.Diagnostics;

namespace Main.Tests;

[Trait("Group", "CrossModule")]
public sealed class DiagnosticFailureTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedDiagnosticAndFallbackReachMainUnchanged(bool background)
    {
        if (OperatingSystem.IsWindows()) VerifyFailure(background);
        else Assert.Skip("Requires mandatory Windows byte-range locks.");
    }

    [SupportedOSPlatform("windows")]
    private static void VerifyFailure(bool background)
    {
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var directory = Directory.CreateTempSubdirectory("NavigationSession-");
        FatalDiagnosticException? original = null;
        string? originalStack = null;
        var sessions = 0;
        var stopped = false;
        try
        {
            var failure = Assert.Throws<FatalDiagnosticException>(() => NavigationSession.Run(exit.Token, session =>
            {
                Assert.Equal(1, ++sessions);
                var recorder = DiagnosticRecorder.Start(directory.FullName);
                session.OnStop(() =>
                {
                    recorder.Stop();
                    stopped = true;
                });

                // Block the first byte of both writes without modifying the recorder or filling the disk.
                var log = File.Open(Path.Combine(directory.FullName, "diagnostics.log"), FileMode.Open,
                    FileAccess.Read, FileShare.ReadWrite);
                session.OnStop(log.Dispose);
                log.Lock(0, 1);

                void Record()
                {
                    try { recorder.RecordDiagnostic("Main", JsonSerializer.SerializeToElement(1)); }
                    catch (FatalDiagnosticException error)
                    {
                        original = error;
                        originalStack = error.StackTrace;
                        throw;
                    }
                }

                if (background)
                {
                    Action<Exception> report = session.ReportException;
                    var worker = new Thread(() =>
                    {
                        try { Record(); }
                        catch (Exception error) { report(error); }
                    });
                    worker.Start();
                    session.OnStop(worker.Join);
                }
                else
                {
                    Record();
                }
            }));

            Assert.Same(original, failure);
            Assert.Equal(2, Assert.IsType<AggregateException>(failure.InnerException).InnerExceptions.Count);
            Assert.NotNull(originalStack);
            Assert.StartsWith(originalStack, failure.StackTrace);
            Assert.True(stopped);
            Assert.False(exit.IsCancellationRequested);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
