using System.Diagnostics;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace ModuleAccess.Tests;

public sealed class ModuleBuildTests
{
    private static readonly string TestDirectory = typeof(ModuleBuildTests).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "ModuleTestDirectory").Value!;

    [Fact]
    public void TestsDoNotImplementApplicationPartialMethods()
    {
        // These calls disappear from the shipping assembly. Compare declarations with their
        // implementations in the source trees, including files linked into standalone probes.
        var root = Path.GetFullPath(Path.Combine(TestDirectory, "../.."));
        var app = PartialSources(new DirectoryInfo(Path.Combine(root, "src"))).ToHashSet();
        var tests = PartialSources(new DirectoryInfo(Path.Combine(root, "tests"))).ToHashSet();
        var compilation = CSharpCompilation.Create("PartialMethods", [.. app, .. tests], ModuleCallTests.Runtime);
        var violations = from file in app
                         from method in file.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                         where method.Modifiers.Any(SyntaxKind.PartialKeyword)
                         let symbol = compilation.GetSemanticModel(file).GetDeclaredSymbol(method)
                         where symbol?.PartialImplementationPart?.DeclaringSyntaxReferences
                             .Any(part => tests.Contains(part.SyntaxTree)) == true
                         select symbol.ToDisplayString();
        Assert.Empty(violations);
    }

    private static IEnumerable<SyntaxTree> PartialSources(DirectoryInfo directory)
    {
        foreach (var file in directory.EnumerateFiles("*.cs"))
        {
            var source = File.ReadAllText(file.FullName);
            if (source.Contains("partial", StringComparison.Ordinal))
                yield return CSharpSyntaxTree.ParseText(source, path: file.FullName);
        }
        foreach (var child in directory.EnumerateDirectories())
            if (child.Name is not ("bin" or "obj"))
                foreach (var file in PartialSources(child)) yield return file;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplicationBuildEnforcesModuleBoundaries(bool implicitBuild)
    {
        // Output can be redirected to another worktree. Always test the sources that built this test.
        var tests = typeof(ModuleBuildTests).Assembly;
        var configuration = tests.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var root = Path.GetFullPath(Path.Combine(TestDirectory, "../.."));
        var probe = Path.Combine(TestDirectory, "BuildProbe", "ModuleProbe.targets");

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
            Assert.Contains("IModuleContext.GetDiagnostics", denied.Output);
            Assert.Contains("NAV004", denied.Output);
            Assert.Contains("Call AppendData", denied.Output);
            Assert.Contains("Call Register", denied.Output);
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
