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

    [Fact]
    public void GenericFactoryCannotConstructPlayback()
    {
        var compilation = Caller("NavigationActions", """
            static T Create<T>() where T : new() => new T();
            _ = Create<SpeechPlayback>();
            """);
        var error = Assert.Single(compilation.GetDiagnostics(TestContext.Current.CancellationToken),
            d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal("CS0310", error.Id);
    }

    [Theory]
    [InlineData("ref")]
    [InlineData("ref readonly")]
    public async Task ValueApprovalDoesNotAllowAReferenceReturn(string mode)
    {
        var provider = PlaybackWith($"public {mode} SpeechInstance CreateInstance() => ref current;");
        var body = mode == "ref" ? "template.CreateInstance() = speech;" : "_ = template.CreateInstance();";
        var errors = await Compile("NavigationActions", body, playback: provider);
        var error = Assert.Single(errors);
        Assert.Equal("NAV001", error.Id);
        Assert.EndsWith($" -> {mode} LinkEts2Nav.Playback.SpeechInstance", error.GetMessage());
    }

    [Theory]
    [InlineData("in", "in", true)]
    [InlineData("ref", "ref", false)]
    [InlineData("out", "out", false)]
    [InlineData("ref readonly", "in", false)]
    public async Task InputOnlyApprovalMatchesOnlyInParameters(string modifier, string argument, bool allowed)
    {
        const string policy = "LinkEts2Nav.NavigationActions -> LinkEts2Nav.SpeechPlayback | " +
            "M:LinkEts2Nav.Playback.SpeechTemplate.CreateInstance(LinkEts2Nav.Playback.SpeechInstance@) [in] " +
            "-> LinkEts2Nav.Playback.SpeechInstance";
        var provider = PlaybackWith(
            $"public SpeechInstance CreateInstance({modifier} SpeechInstance input) => throw new System.NotImplementedException();");
        var errors = await Compile("NavigationActions", $"_ = template.CreateInstance({argument} speech);",
            playback: provider, policy: policy);
        if (allowed)
        {
            Assert.Empty(errors);
            return;
        }

        var error = Assert.Single(errors);
        Assert.Equal("NAV001", error.Id);
        Assert.Contains($"[{modifier}] ->", error.GetMessage());
    }

    private static readonly MetadataReference[] Runtime =
    [
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location)
    ];
    private static readonly MetadataReference Playback = MetadataReference.CreateFromFile(typeof(SpeechPlayback).Assembly.Location);
    private static readonly CSharpCompilationOptions Library = new(OutputKind.DynamicallyLinkedLibrary);

    private static MetadataReference PlaybackWith(string method)
    {
        var source = $$"""
            namespace LinkEts2Nav.Playback;
            public sealed class SpeechPlayback { }
            public sealed class SpeechInstance { }
            public sealed class SpeechTemplate
            {
                private SpeechInstance current = new();
                {{method}}
            }
            """;
        var provider = CSharpCompilation.Create("LinkEts2Nav.SpeechPlayback",
            [CSharpSyntaxTree.ParseText(source)], Runtime, Library);
        Assert.DoesNotContain(provider.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        return provider.ToMetadataReference();
    }

    private static CSharpCompilation Caller(string caller, string body, MetadataReference? playback = null)
    {
        var source = $$"""
            using LinkEts2Nav.Playback;
            class Caller
            {
                void Run(SpeechPlayback playback, SpeechInstance speech, SpeechTemplate template)
                {
                    {{body}}
                }
            }
            """;
        return CSharpCompilation.Create("LinkEts2Nav." + caller,
            [CSharpSyntaxTree.ParseText(source)], [.. Runtime, playback ?? Playback], Library);
    }

    private static async Task<ImmutableArray<Diagnostic>> Compile(string caller, string body,
        bool usePolicy = true, MetadataReference? playback = null, string? policy = null)
    {
        var compilation = Caller(caller, body, playback);
        Assert.Empty(compilation.GetDiagnostics());
        var options = new AnalyzerOptions(usePolicy ? [new PolicyFile(policy)] : []);
        return await compilation.WithAnalyzers([new ModuleCallAnalyzer()], options)
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
    }

    private sealed class PolicyFile(string? policy) : AdditionalText
    {
        public override string Path => System.IO.Path.Combine(AppContext.BaseDirectory, "ApprovedCalls.txt");
        public override SourceText GetText(CancellationToken cancellationToken = default) =>
            SourceText.From(policy ?? File.ReadAllText(Path));
    }
}
