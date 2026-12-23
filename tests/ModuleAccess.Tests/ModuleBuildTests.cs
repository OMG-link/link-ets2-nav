using System.Diagnostics;
using System.Reflection;
using Xunit;

namespace ModuleAccess.Tests;

public sealed class ModuleBuildTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplicationBuildEnforcesModuleBoundaries(bool implicitBuild)
    {
        // Output can be redirected to another worktree. Always test the sources that built this test.
        var tests = typeof(ModuleBuildTests).Assembly;
        var configuration = tests.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var directory = tests.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "ModuleTestDirectory").Value!;
        var root = Path.GetFullPath(Path.Combine(directory, "../.."));
        var probe = Path.Combine(directory, "BuildProbe", "ModuleProbe.targets");

        // Isolate project outputs so an earlier successful build cannot hide a skipped analyzer.
        var artifacts = Directory.CreateTempSubdirectory("module-build-");
        try
        {
            var allowed = await Build(false);
            Assert.True(allowed.ExitCode == 0, allowed.Output);
            ModuleGraph.Verify(root, artifacts);

            var denied = await Build(true);
            Assert.True(denied.ExitCode != 0, denied.Output);
            Assert.Contains("NAV001", denied.Output);
            Assert.Contains("IReplayExporter.SaveReplay", denied.Output);
            Assert.Contains("NAV004", denied.Output);
            Assert.Contains("NAV003", denied.Output);
            Assert.Contains("OpenExisting", denied.Output);
        }
        finally
        {
            artifacts.Delete(recursive: true);
        }

        async Task<(int ExitCode, string Output)> Build(bool denied)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList =
                {
                    "build", "src/Main", "-c", configuration, "--artifacts-path", artifacts.FullName,
                    // A reused MSBuild node can keep the redirected output open after dotnet exits.
                    "-nr:false", "-v:q", $"-p:CustomAfterMicrosoftCommonTargets={probe}",
                    $"-p:IsImplicitlyTriggeredBuild={implicitBuild}", $"-p:CheckDeniedCall={denied}"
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
