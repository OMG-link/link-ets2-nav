using System.Collections.Immutable;
using LinkEts2Nav.ModuleAccess;
using LinkEts2Nav.Playback;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace ModuleAccess.Tests;

public sealed class ModuleCallTests
{
    [Fact]
    public async Task TriggerCanPrepareSpeech() =>
        Assert.Empty(await Compile("SpeechTrigger", "playback.Prepare(speech);"));

    [Theory]
    [InlineData("NavigationActions")]
    [InlineData("TrafficWarnings")]
    public async Task PlannersCanCreateInstancesButCannotPrepareThem(string caller)
    {
        Assert.Empty(await Compile(caller, "_ = new SpeechTemplate().CreateInstance();"));
        var errors = await Compile(caller, """
            playback.Prepare(speech);
            System.Action<SpeechInstance> prepare = playback.Prepare;
            """);
        Assert.Equal(2, errors.Length);
        Assert.All(errors, error =>
        {
            Assert.Equal("NAV001", error.Id);
            Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        });
    }

    [Fact]
    public async Task UnlistedCallerCannotSuppressTheCheck()
    {
        var errors = await Compile("Other", """
            #pragma warning disable NAV001
            playback.Prepare(speech);
            """);
        Assert.Equal("NAV001", Assert.Single(errors).Id);
    }

    [Fact]
    public async Task MissingPolicyDoesNotGrantAccess()
    {
        var errors = await Compile("SpeechTrigger", "playback.Prepare(speech);", usePolicy: false);
        Assert.Equal("NAV001", Assert.Single(errors).Id);
    }

    private static readonly MetadataReference[] References =
    [
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location),
        MetadataReference.CreateFromFile(typeof(SpeechPlayback).Assembly.Location)
    ];

    private static async Task<ImmutableArray<Diagnostic>> Compile(string caller, string body, bool usePolicy = true)
    {
        var source = $$"""
            using LinkEts2Nav.Playback;
            class Caller
            {
                void Run(SpeechPlayback playback, SpeechInstance speech)
                {
                    {{body}}
                }
            }
            """;
        var compilation = CSharpCompilation.Create("LinkEts2Nav." + caller,
            [CSharpSyntaxTree.ParseText(source)], References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(compilation.GetDiagnostics());
        var options = new AnalyzerOptions(usePolicy ? [new PolicyFile()] : []);
        return await compilation.WithAnalyzers([new ModuleCallAnalyzer()], options)
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
    }

    private sealed class PolicyFile : AdditionalText
    {
        public override string Path => System.IO.Path.Combine(AppContext.BaseDirectory, "ApprovedCalls.txt");
        public override SourceText GetText(CancellationToken cancellationToken = default) =>
            SourceText.From(File.ReadAllText(Path));
    }
}
