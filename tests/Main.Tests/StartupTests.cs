using System.Diagnostics;
using System.Text;

namespace Main.Tests;

public sealed class StartupTests
{
    [Theory]
    [InlineData("--check", 0)]
    [InlineData("--unknown", 2)]
    public async Task ApplicationStartsOutsideTheRepository(string argument, int expectedExit)
    {
        var directory = Directory.CreateTempSubdirectory("Standalone-");
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, "LinkEts2Nav.dll"), argument },
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = directory.FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment["TEMP"] = start.Environment["TMP"] = start.Environment["TMPDIR"] = directory.FullName;
        using var child = Process.Start(start)!;
        try
        {
            var stdout = child.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var stderr = child.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await child.WaitForExitAsync(timeout.Token);
            var output = await stdout;
            var error = await stderr;
            Assert.True(child.ExitCode == expectedExit, output + error);
            if (expectedExit == 0)
            {
                Assert.Contains("自检通过", output);
                var startup = Assert.Single(output.Split(Environment.NewLine),
                    line => line.Contains("导航会话已启动。"));
                Assert.Contains("[INF]", startup);
                Assert.Contains("[0] [Main]", startup);
                Assert.Empty(error);
            }
            else
                Assert.Contains("--help", error);
            Assert.Empty(directory.EnumerateDirectories("LinkEts2Nav-*"));
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None);
            }
            directory.Delete(recursive: true);
        }
    }
}
