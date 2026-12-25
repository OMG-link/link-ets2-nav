using System.Reflection.Metadata;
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
        new("Infrastructure", "Diagnostics.DiagnosticLog"),
        new("GameDataManager", "Map.GameDataManager", "Infrastructure", "GameInput", "Replay"),
        new("GameInput", "Input.GameInputSession", "Infrastructure", "Replay"),
        new("NavigationRoute", "Route.NavigationRoute", "Infrastructure", "Replay", "GameDataManager", "GameInput"),
        new("Replay", "Replay.ReplayRecorder", "Infrastructure"),
        new("SpeechPlayback", "Playback.SpeechPlayback", "Infrastructure", "Replay"),
        new("SpeechTrigger", "Trigger.SpeechTrigger", "Infrastructure", "Replay", "GameInput", "NavigationRoute", "SpeechPlayback"),
        new("NavigationActions", "Actions.NavigationActionPlanner",
            "Infrastructure", "Replay", "GameDataManager", "NavigationRoute", "SpeechPlayback", "SpeechTrigger"),
        new("TrafficWarnings", "Warnings.TrafficWarningPlanner",
            "Infrastructure", "Replay", "GameDataManager", "NavigationRoute", "SpeechPlayback", "SpeechTrigger"),
        new("Ui", "Ui.UiRequests", "Infrastructure", "GameInput", "Replay"),
        new("Driver", "NavigationSession", "Infrastructure", "GameDataManager", "GameInput", "NavigationActions",
            "NavigationRoute", "Replay", "SpeechPlayback", "SpeechTrigger", "TrafficWarnings", "Ui"),
        new("Main", "Program", "Driver")
    ];

    private sealed record Module(string Name, string Entry, params string[] References);

    private static string AssemblyName(string module) => module == "Main" ? "LinkEts2Nav" : $"LinkEts2Nav.{module}";

    public static void Verify(string root, DirectoryInfo artifacts)
    {
        const string sourceRoot = "src/";
        var projects = Modules.Select(m => $"{sourceRoot}{m.Name}/{AssemblyName(m.Name)}.csproj").Order().ToArray();
        var solution = XDocument.Load(Path.Combine(root, "LinkEts2Nav.slnx"));
        var listed = solution.Descendants("Project").Select(p => p.Attribute("Path")!.Value.Replace('\\', '/'));
        Assert.Equal(projects, listed.Where(p => p.StartsWith(sourceRoot, StringComparison.Ordinal)).Order());
        var suite = XDocument.Load(Path.Combine(root, "tests", "Tests.slnx"));
        var testProjects = suite.Descendants("Project").Select(p => "tests/" + p.Attribute("Path")!.Value.Replace('\\', '/'));
        Assert.Equal(testProjects.Order(), listed.Where(p => p.StartsWith("tests/", StringComparison.Ordinal)).Order());
        var files = Directory.EnumerateFiles(Path.Combine(root, sourceRoot), "*.csproj", SearchOption.AllDirectories);
        Assert.Equal(projects, files.Select(p => Path.GetRelativePath(root, p).Replace('\\', '/')).Order());

        var binaries = new Dictionary<string, MetadataReference>();
        foreach (var module in Modules)
        {
            var name = AssemblyName(module.Name);
            var report = File.ReadAllLines(Path.Combine(artifacts.FullName, name + ".references"));
            Assert.Equal(Path.GetFullPath($"{sourceRoot}{module.Name}/{name}.csproj", root), report[0]);
            var expected = module.References.Select(AssemblyName)
                .SelectMany(r => new[] { $"project {r}", $"assembly {r}" })
                .Append("project ModuleAccess").ToHashSet();
            if (module.Name == "GameDataManager")
            {
                foreach (var dependency in new[] { "TruckLib", "TruckLib.HashFs", "TruckLib.Sii" })
                {
                    expected.Add($"project {dependency}");
                    expected.Add($"assembly {dependency}");
                }
            }
            foreach (var reference in report.Skip(2))
                Assert.True(expected.Remove(reference), $"{name} has an unexpected or duplicate reference to {reference}.");
            Assert.Empty(expected.Select(reference => $"{name} is missing a reference to {reference}."));
            binaries.Add(module.Name, MetadataReference.CreateFromImage(File.ReadAllBytes(report[1])));
        }

        foreach (var caller in Modules)
            CheckInternalAccess(caller, binaries);
    }

    // NAV001 sees calls, but a field, a cast or an unused parameter can also bind a caller
    // to an implementation. Inspect the emitted type references, including private members.
    internal static IEnumerable<string> ImplementationReferences(Compilation compilation, MetadataReference binary)
    {
        using var metadata = (AssemblyMetadata)((PortableExecutableReference)binary).GetMetadata();
        var reader = metadata.GetModules().Single().GetMetadataReader();
        foreach (var handle in reader.TypeReferences)
        {
            var reference = reader.GetTypeReference(handle);
            if (reference.ResolutionScope.Kind != HandleKind.AssemblyReference) continue;
            var assembly = reader.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope);
            if (!reader.GetString(assembly.Name).StartsWith("LinkEts2Nav.", StringComparison.Ordinal)) continue;

            var name = $"{reader.GetString(reference.Namespace)}.{reader.GetString(reference.Name)}";
            var type = compilation.GetTypeByMetadataName(name);
            if (type is { TypeKind: TypeKind.Class } && type.AllInterfaces.Any(contract =>
                contract.DeclaredAccessibility == Accessibility.Public &&
                SymbolEqualityComparer.Default.Equals(contract.ContainingAssembly, type.ContainingAssembly)))
                yield return $"{compilation.AssemblyName} depends on {name}. Use its module interface.";
        }
    }

    private static void CheckInternalAccess(Module caller, Dictionary<string, MetadataReference> binaries)
    {
        // Probe only other modules, but include the caller's DLL to resolve its types in their signatures.
        // Public module types can be named by their callers. Their constructors stay module-local.
        var others = Modules.Where(m => m != caller).ToArray();
        var attempts = others.Select(target =>
        {
            var type = $"LinkEts2Nav.{target.Entry}";
            var body = target.Name switch
            {
                "GameDataManager" => $"_ = typeof({type}); _ = new {type}(null, null, null, null, null);",
                "GameInput" => $"_ = typeof({type}); _ = new {type}(input: null, context: null, recorder: null);",
                "Replay" => $"_ = typeof({type}); _ = new {type}(); _ = new {type}(default, null, null, null);",
                "Infrastructure" => $"_ = typeof({type}); _ = new {type}((string)null, default, null, default); _ = typeof(LinkEts2Nav.Diagnostics.ModuleLogger);",
                _ => $"_ = typeof({type});"
            };
            return CSharpSyntaxTree.ParseText($"class Probe{target.Name} {{ void Read() {{ {body} }} }}",
                path: target.Name);
        });
        var compilation = CSharpCompilation.Create(AssemblyName(caller.Name), attempts,
            [.. ModuleCallTests.Runtime, .. binaries.Values],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, metadataImportOptions: MetadataImportOptions.All));
        if (caller.Name != "Driver")
            Assert.Empty(ImplementationReferences(compilation, binaries[caller.Name]));

        var errors = compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.All(errors, error => Assert.Equal("CS0122", error.Id));
        foreach (var target in others)
        {
            var failures = errors.Where(e => e.Location.SourceTree?.FilePath == target.Name).ToArray();
            Assert.Equal(target.Name switch { "Replay" or "Infrastructure" => 2, _ => 1 }, failures.Length);
            var constructors = failures.Count(error => error.Location.SourceTree!
                .GetRoot(TestContext.Current.CancellationToken).FindToken(error.Location.SourceSpan.Start)
                .Parent!.AncestorsAndSelf().Any(node => node.IsKind(SyntaxKind.ObjectCreationExpression)));
            Assert.Equal(target.Name switch { "Replay" => 2, "GameInput" or "GameDataManager" or "Infrastructure" => 1, _ => 0 }, constructors);
        }
    }
}
