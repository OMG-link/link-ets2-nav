using System.Diagnostics;
using Xunit;

namespace ModuleAccess.Tests;

public sealed class ModuleBuildTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlannerBuildEnforcesApprovals(bool implicitBuild)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "LinkEts2Nav.slnx")))
            root = root.Parent;
        Assert.NotNull(root);

        // Isolate project outputs so an earlier successful build cannot hide a skipped analyzer.
        var artifacts = Directory.CreateTempSubdirectory("module-build-");
        try
        {
            var allowed = await Build(false);
            Assert.True(allowed.ExitCode == 0, allowed.Output);
            var denied = await Build(true);
            Assert.True(denied.ExitCode != 0, denied.Output);
            Assert.Contains("NAV001", denied.Output);
            Assert.Contains("SpeechPlayback.Prepare", denied.Output);
        }
        finally
        {
            artifacts.Delete(recursive: true);
        }

        async Task<(int ExitCode, string Output)> Build(bool denied)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = root.FullName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList =
                {
                    "build", "tests/ModuleAccess.Tests/BuildProbe", "--artifacts-path", artifacts.FullName,
                    "-v:q", $"-p:IsImplicitlyTriggeredBuild={implicitBuild}", $"-p:CheckDeniedCall={denied}"
                }
            };
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            return (process.ExitCode, await stdout + await stderr);
        }
    }
}
