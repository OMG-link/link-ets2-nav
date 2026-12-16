using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace ModuleAccess.Tests;

internal static class ModuleGraph
{
    // Direct references from docs/project-references.md. Keep this independent of the project files.
    private static readonly Module[] Modules =
    [
        new("Diagnostics", "Diagnostics.DiagnosticRecorder"),
        new("GameDataManager", "Map.GameDataManager"),
        new("GameInput", "Input.GameInputSession"),
        new("NavigationRoute", "Route.NavigationRoute", "GameDataManager", "GameInput"),
        new("SpeechPlayback", "Playback.SpeechPlayback", "Diagnostics"),
        new("SpeechTrigger", "Trigger.SpeechTrigger", "GameInput", "NavigationRoute", "SpeechPlayback"),
        new("NavigationActions", "Actions.NavigationActionPlanner",
            "GameDataManager", "NavigationRoute", "SpeechPlayback", "SpeechTrigger"),
        new("TrafficWarnings", "Warnings.TrafficWarningPlanner",
            "GameDataManager", "NavigationRoute", "SpeechPlayback", "SpeechTrigger"),
        new("Ui", "Ui.PluginUi", "Diagnostics", "SpeechPlayback"),
        new("Main", "PluginMain", "Diagnostics", "GameDataManager", "GameInput", "NavigationActions",
            "NavigationRoute", "SpeechPlayback", "SpeechTrigger", "TrafficWarnings", "Ui")
    ];

    private sealed record Module(string Name, string Entry, params string[] References);

    private static string AssemblyName(string module) => module == "Main" ? "LinkEts2Nav" : $"LinkEts2Nav.{module}";

    public static void Verify(string root, DirectoryInfo artifacts)
    {
        const string plugin = "Plugins/LinkEts2Nav/";
        var projects = Modules.Select(m => $"{plugin}{m.Name}/{AssemblyName(m.Name)}.csproj").Order().ToArray();
        var solution = XDocument.Load(Path.Combine(root, "LinkEts2Nav.slnx"));
        var listed = solution.Descendants("Project").Select(p => p.Attribute("Path")!.Value.Replace('\\', '/'));
        Assert.Equal(projects, listed.Where(p => p.StartsWith(plugin, StringComparison.Ordinal)).Order());
        var files = Directory.EnumerateFiles(Path.Combine(root, plugin), "*.csproj", SearchOption.AllDirectories);
        Assert.Equal(projects, files.Select(p => Path.GetRelativePath(root, p).Replace('\\', '/')).Order());

        var binaries = new Dictionary<string, MetadataReference>();
        foreach (var module in Modules)
        {
            var name = AssemblyName(module.Name);
            var report = File.ReadAllLines(Path.Combine(artifacts.FullName, name + ".references"));
            Assert.Equal(Path.GetFullPath($"{plugin}{module.Name}/{name}.csproj", root), report[0]);
            var expected = module.References.Select(AssemblyName)
                .SelectMany(r => new[] { $"project {r}", $"assembly {r}" })
                .Append("project ModuleAccess").ToHashSet();
            foreach (var reference in report.Skip(2))
                Assert.True(expected.Remove(reference), $"{name} has an unexpected or duplicate reference to {reference}.");
            Assert.Empty(expected.Select(reference => $"{name} is missing a reference to {reference}."));
            binaries.Add(module.Name, MetadataReference.CreateFromImage(File.ReadAllBytes(report[1])));
        }

        foreach (var caller in Modules)
            CheckInternalAccess(caller, binaries);
    }

    private static void CheckInternalAccess(Module caller, Dictionary<string, MetadataReference> binaries)
    {
        // Give the caller every other DLL so a missing reference cannot masquerade as access control.
        // SpeechPlayback is an approved public type, but its constructor belongs to its own module.
        var others = Modules.Where(m => m != caller).ToArray();
        var attempts = others.Select(target =>
        {
            var expression = target.Name == "SpeechPlayback"
                ? $"new LinkEts2Nav.{target.Entry}()"
                : $"typeof(LinkEts2Nav.{target.Entry})";
            return CSharpSyntaxTree.ParseText($"class Probe{target.Name} {{ object Read() => {expression}; }}",
                path: target.Name);
        });
        var compilation = CSharpCompilation.Create(AssemblyName(caller.Name), attempts,
            [.. ModuleCallTests.Runtime, .. others.Select(m => binaries[m.Name])],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, metadataImportOptions: MetadataImportOptions.All));
        var errors = compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.All(errors, error => Assert.Equal("CS0122", error.Id));
        foreach (var target in others)
            Assert.True(errors.Any(e => e.Location.SourceTree?.FilePath == target.Name),
                $"{caller.Name} could access the internal entry point of {target.Name}.");
    }
}
