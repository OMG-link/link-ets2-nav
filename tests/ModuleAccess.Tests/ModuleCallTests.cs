using System.Collections.Immutable;
using System.Reflection;
using LinkEts2Nav.ModuleAccess;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Input;
using System.Text.Json;
using LinkEts2Nav.Playback;
using LinkEts2Nav.Replay;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace ModuleAccess.Tests;

public sealed class ModuleCallTests
{
    [Theory]
    [InlineData("TruckLib", "GameDataManager")]
    [InlineData("TruckLib.HashFs", "GameDataManager")]
    [InlineData("Serilog", "Diagnostics")]
    [InlineData("Serilog.Sinks.File", "Diagnostics")]
    [InlineData("SoundFlow.Codecs.FFMpeg", "SpeechPlayback")]
    [InlineData("Microsoft.AspNetCore.Hosting", "Ui")]
    [InlineData("ETS2LA.Game", null)]
    public async Task ExternalAssembliesAreConfinedToTheirOwner(string assembly, string? owner)
    {
        var dependency = CSharpCompilation.Create(assembly,
            [CSharpSyntaxTree.ParseText("public class Dependency { }", cancellationToken: TestContext.Current.CancellationToken)],
            Runtime, Library)
            .ToMetadataReference();
        var consumer = CSharpCompilation.Create("LinkEts2Nav.NavigationRoute",
            references: [.. Runtime, dependency], options: Library);
        if (owner is not null)
        {
            Assert.Empty(await Analyze(consumer));
            consumer = consumer.AddSyntaxTrees(CSharpSyntaxTree.ParseText(
                "class Client : Dependency { }",
                cancellationToken: TestContext.Current.CancellationToken));
        }
        var denied = Assert.Single(await Analyze(consumer));
        Assert.Equal("NAV003", denied.Id);
        Assert.Contains(assembly, denied.GetMessage());
        if (owner is not null)
            Assert.Empty(await Analyze(consumer.WithAssemblyName("LinkEts2Nav." + owner)));
    }

    [Fact]
    public async Task OnlyGameInputOpensNamedSharedMemory()
    {
        var api = MetadataReference.CreateFromFile(typeof(System.IO.MemoryMappedFiles.MemoryMappedFile).Assembly.Location);
        var caller = CSharpCompilation.Create("LinkEts2Nav.GameInput",
            [CSharpSyntaxTree.ParseText("""
                using System.IO.MemoryMappedFiles;
                class Consumer
                {
                    MemoryMappedFile Open(string name) => MemoryMappedFile.OpenExisting(name);
                }
                """, cancellationToken: TestContext.Current.CancellationToken)],
            [.. Runtime, api], Library);
        Assert.Empty(await Analyze(caller));
        var denied = Assert.Single(await Analyze(caller.WithAssemblyName("LinkEts2Nav.NavigationRoute")));
        Assert.Equal("NAV003", denied.Id);
    }

    [Fact]
    public async Task TriggerCanPrepareSpeech() =>
        Assert.Empty(await Compile("SpeechTrigger", "playback.Prepare(speech);"));

    [Fact]
    public async Task TriggerCannotCreateTemplates()
    {
        var errors = await Compile("SpeechTrigger", "_ = SpeechTemplate.Create();");
        Assert.Equal("NAV001", Assert.Single(errors).Id);
    }

    [Theory]
    [InlineData("NavigationActions")]
    [InlineData("TrafficWarnings")]
    public async Task PlannersCanCreateInstancesButCannotPrepareThem(string caller)
    {
        Assert.Empty(await Compile(caller, "_ = SpeechTemplate.Create().CreateInstance();"));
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
    public async Task UnsuffixedMainAssemblyRequiresCallerApproval()
    {
        const string source = "public static class Plugin { public static void Run() { } }";
        var main = CSharpCompilation.Create("LinkEts2Nav",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: TestContext.Current.CancellationToken)], Runtime, Library);
        var caller = Caller("SpeechTrigger", "Plugin.Run();").AddReferences(main.ToMetadataReference());
        Assert.Equal("NAV001", Assert.Single(await Analyze(caller)).Id);
    }

    [Theory]
    [InlineData("NavigationActions", "SpeechPlayback")]
    [InlineData("SpeechTrigger", "SpeechTemplate")]
    public void GenericFactoryCannotBypassCreationApproval(string caller, string type)
    {
        var compilation = Caller(caller, $$"""
            static T Create<T>() where T : new() => new T();
            _ = Create<{{type}}>();
            """);
        var error = Assert.Single(compilation.GetDiagnostics(TestContext.Current.CancellationToken),
            d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal("CS0310", error.Id);
    }

    [Theory]
    [InlineData("public class Template { }")]
    [InlineData("public class Template() { }")]
    [InlineData("public class Template { public Template() { } }")]
    [InlineData("public record Template;")]
    [InlineData("public static class Catalogue { public class Template { } }")]
    [InlineData("public abstract class Catalogue { protected class Template { } }")]
    [InlineData("#pragma warning disable NAV002\npublic class Template { }")]
    public async Task ExportedClassRejectsPublicParameterlessConstructor(string source)
    {
        var error = Assert.Single(await Analyze(Module(source)));
        Assert.Equal("NAV002", error.Id);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Equal("Template", SourceText.From(source).ToString(error.Location.SourceSpan));
    }

    [Theory]
    [InlineData("internal class Template { }")]
    [InlineData("internal class Catalogue { public class Template { } }")]
    [InlineData("public class Template { internal Template() { } }")]
    [InlineData("public class Template { public Template(string text) { } }")]
    [InlineData("public struct Template { }")]
    public async Task OtherConstructorsRemainAvailable(string source) =>
        Assert.Empty(await Analyze(Module(source)));

    [Fact]
    public async Task ParameterizedConstructorStillRequiresCallerApproval()
    {
        var provider = PlaybackWith("public SpeechTemplate(string text) { }");
        const string policy = "LinkEts2Nav.NavigationActions -> LinkEts2Nav.SpeechPlayback | " +
            "M:LinkEts2Nav.Playback.SpeechTemplate.#ctor(System.String) -> void";
        const string body = "_ = new SpeechTemplate(\"Turn left\");";
        Assert.Empty(await Compile("NavigationActions", body, playback: provider, policy: policy));
        var errors = await Compile("SpeechTrigger", body, playback: provider, policy: policy);
        Assert.Equal("NAV001", Assert.Single(errors).Id);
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

    [Theory]
    [InlineData("LinkEts2Nav")]
    [InlineData("LinkEts2Nav.NavigationRoute")]
    [InlineData("LinkEts2Nav.SpeechTrigger")]
    [InlineData("LinkEts2Nav.Ui")]
    public async Task OnlyMainCanRunGameInputAndSubscribeToSessionEvents(string caller)
    {
        Assert.Equal(typeof(void), typeof(GameInputSession).GetMethod(nameof(GameInputSession.SynchronizeFrame))!.ReturnType);
        var source = CSharpSyntaxTree.ParseText("""
            using LinkEts2Nav.Input;
            class Caller
            {
                void Run()
                {
                    var input = GameInputSession.Start(default, null, null, null, null);
                    var saves = input.SubscribeSaveLoads();
                    var reconnects = input.SubscribeReconnects();
                    input.SynchronizeFrame();
                    _ = input.GetGameAvailability();
                    saves.ReadNew();
                    reconnects.Dispose();
                }
            }
            """, cancellationToken: TestContext.Current.CancellationToken);
        var module = MetadataReference.CreateFromFile(typeof(GameInputSession).Assembly.Location);
        var replay = MetadataReference.CreateFromFile(typeof(ReplayRecorder).Assembly.Location);
        var diagnostics = MetadataReference.CreateFromFile(typeof(DiagnosticLog).Assembly.Location);
        var errors = await Analyze(CSharpCompilation.Create(caller, [source],
            [.. Runtime, module, replay, diagnostics], Library));
        Assert.Equal(caller == "LinkEts2Nav" ? 0 : caller == "LinkEts2Nav.Ui" ? 6 : 7, errors.Length);
        Assert.All(errors, error => Assert.Equal("NAV001", error.Id));
    }

    [Theory]
    [InlineData("LinkEts2Nav.GameInput", true)]
    [InlineData("LinkEts2Nav", false)]
    [InlineData("LinkEts2Nav.GameDataManager", false)]
    [InlineData("LinkEts2Nav.Ui", false)]
    public async Task OfficialMapSourceHasNoExternalCallers(string caller, bool allowed)
    {
        var method = typeof(GameInputSession).GetMethod(nameof(GameInputSession.GetOfficialMapSource));
        Assert.NotNull(method);
        Assert.True(method.IsPublic && !method.IsStatic);
        var compilation = GameInputCaller(caller, """
            _ = input.GetOfficialMapSource();
            var query = input.GetOfficialMapSource;
            _ = query;
            """);
        Assert.DoesNotContain(compilation.GetDiagnostics(TestContext.Current.CancellationToken),
            error => error.Severity == DiagnosticSeverity.Error);
        var errors = await Analyze(compilation);
        Assert.Equal(allowed ? 0 : 2, errors.Length);
        Assert.All(errors, error =>
        {
            Assert.Equal("NAV001", error.Id);
            Assert.Contains(".GetOfficialMapSource", error.GetMessage());
        });
    }

    [Theory]
    [InlineData("LinkEts2Nav", true)]
    [InlineData("LinkEts2Nav.Ui", false)]
    [InlineData("LinkEts2Nav.GameDataManager", false)]
    public async Task OnlyMainCanStartGameInputReplay(string caller, bool allowed)
    {
        var compilation = GameInputCaller(caller, """
            _ = GameInputSession.StartReplay(onStop, recorder, diagnostics);
            var start = GameInputSession.StartReplay;
            _ = start;
            """);
        Assert.DoesNotContain(compilation.GetDiagnostics(TestContext.Current.CancellationToken),
            error => error.Severity == DiagnosticSeverity.Error);
        var errors = await Analyze(compilation);
        Assert.Equal(allowed ? 0 : 2, errors.Length);
        Assert.All(errors, error =>
        {
            Assert.Equal("NAV001", error.Id);
            Assert.Contains(".StartReplay", error.GetMessage());
        });
    }

    [Fact]
    public void GameInputReplayNeedsAllSessionDependencies()
    {
        var session = typeof(GameInputSession);
        var method = Assert.Single(session.GetMethods(), method => method.Name == nameof(GameInputSession.StartReplay));
        var parameters = method.GetParameters();
        Assert.Equal(new[] { typeof(Action<Action>), typeof(ReplayRecorder), typeof(DiagnosticLog) },
            parameters.Select(parameter => parameter.ParameterType));
        var nullability = new NullabilityInfoContext();
        Assert.All(parameters, parameter =>
        {
            Assert.False(parameter.IsOptional);
            Assert.False(parameter.HasDefaultValue);
            Assert.Equal(NullabilityState.NotNull, nullability.Create(parameter).ReadState);
        });
        foreach (var name in new[] { "recorder", "logger", "pendingPipe" })
        {
            var field = session.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            Assert.Equal(NullabilityState.NotNull, nullability.Create(field).ReadState);
        }
        var old = GameInputCaller("LinkEts2Nav", "_ = GameInputSession.StartReplay(onStop, diagnostics);");
        Assert.Contains(old.GetDiagnostics(TestContext.Current.CancellationToken), error => error.Id == "CS7036");
    }

    private static CSharpCompilation GameInputCaller(string caller, string body)
    {
        var source = CSharpSyntaxTree.ParseText($$"""
            using System;
            using LinkEts2Nav.Diagnostics;
            using LinkEts2Nav.Input;
            using LinkEts2Nav.Replay;
            class Caller
            {
                void Run(GameInputSession input, Action<Action> onStop, ReplayRecorder recorder, DiagnosticLog diagnostics)
                {
                    {{body}}
                }
            }
            """, cancellationToken: TestContext.Current.CancellationToken);
        return CSharpCompilation.Create(caller, [source],
            [.. Runtime, MetadataReference.CreateFromFile(typeof(GameInputSession).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(ReplayRecorder).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(DiagnosticLog).Assembly.Location)], Library);
    }

    [Theory]
    [InlineData("LinkEts2Nav", true)]
    [InlineData("LinkEts2Nav.GameInput", false)]
    [InlineData("LinkEts2Nav.NavigationRoute", false)]
    public async Task OnlyMainCanStartUi(string caller, bool allowed)
    {
        var ui = typeof(LinkEts2Nav.Ui.PluginUi);
        Assert.Equal(typeof(void), Assert.Single(ui.GetMethods(), method => method.Name == "Start").ReturnType);
        var source = CSharpSyntaxTree.ParseText("""
            using LinkEts2Nav.Ui;
            class Caller
            {
                void Run() => PluginUi.Start(default, null, null, null, null, null);
            }
            """, cancellationToken: TestContext.Current.CancellationToken);
        var errors = await Analyze(CSharpCompilation.Create(caller, [source],
            [.. Runtime, MetadataReference.CreateFromFile(ui.Assembly.Location),
             MetadataReference.CreateFromFile(typeof(GameInputSession).Assembly.Location),
             MetadataReference.CreateFromFile(typeof(ReplayRecorder).Assembly.Location),
             MetadataReference.CreateFromFile(typeof(DiagnosticLog).Assembly.Location)], Library));
        if (allowed) Assert.Empty(errors);
        else Assert.Equal("NAV001", Assert.Single(errors).Id);
    }

    [Theory]
    [InlineData("LinkEts2Nav")]
    [InlineData("LinkEts2Nav.Ui")]
    [InlineData("LinkEts2Nav.GameDataManager")]
    [InlineData("LinkEts2Nav.GameInput")]
    [InlineData("LinkEts2Nav.NavigationActions")]
    [InlineData("LinkEts2Nav.NavigationRoute")]
    [InlineData("LinkEts2Nav.SpeechPlayback")]
    [InlineData("LinkEts2Nav.SpeechTrigger")]
    [InlineData("LinkEts2Nav.TrafficWarnings")]
    [InlineData("LinkEts2Nav.Replay")]
    public async Task DiagnosticCallsAndMethodReferencesUseApprovedScope(string caller)
    {
        (string name, string invocation, string reference, bool allowed)[] cases =
        [
            ("Start", "DiagnosticLog.Start(path, default, currentFrame, DiagnosticLevel.Information)",
                "Func<string?, Guid, Func<long>, DiagnosticLevel, DiagnosticLog> method = DiagnosticLog.Start", caller == "LinkEts2Nav"),
            ("Stop", "diagnostics.Stop()", "Action method = diagnostics.Stop", caller == "LinkEts2Nav"),
            ("Register", "diagnostics.Register(path)", "Func<string, ModuleLogger> method = diagnostics.Register",
                caller != "LinkEts2Nav.Replay"),
            ("Write", "log.Write(DiagnosticLevel.Information, path)",
                "Action<DiagnosticLevel, string, object?[]> method = log.Write", caller != "LinkEts2Nav.Replay")
        ];

        foreach (var (name, invocation, reference, allowed) in cases)
        {
            var errors = await Analyze(DiagnosticCaller(caller, $"{invocation}; {reference}; _ = method;"));
            Assert.Equal(allowed ? 0 : 2, errors.Length);
            Assert.All(errors, error =>
            {
                Assert.Equal("NAV001", error.Id);
                Assert.Contains("." + name, error.GetMessage());
            });
        }

        var internalCall = DiagnosticCaller(caller, "_ = new ModuleLogger(diagnostics, path);");
        Assert.Contains(internalCall.GetDiagnostics(TestContext.Current.CancellationToken), error => error.Id == "CS0122");
    }

    [Fact]
    public void PreviousDiagnosticStartSignatureIsUnavailable()
    {
        var caller = DiagnosticCaller("LinkEts2Nav", "_ = DiagnosticLog.Start(path, default, currentFrame);");
        var error = Assert.Single(caller.GetDiagnostics(TestContext.Current.CancellationToken),
            entry => entry.Severity == DiagnosticSeverity.Error);
        Assert.Equal("CS7036", error.Id);
    }

    [Fact]
    public async Task LogCannotHaveAPublicParameterlessConstructor()
    {
        var module = CSharpCompilation.Create("LinkEts2Nav.Diagnostics",
            [CSharpSyntaxTree.ParseText("public sealed class DiagnosticLog { public DiagnosticLog() { } }",
                cancellationToken: TestContext.Current.CancellationToken)],
            Runtime, Library);
        Assert.Equal("NAV002", Assert.Single(await Analyze(module)).Id);
    }

    private static CSharpCompilation DiagnosticCaller(string caller, string body)
    {
        var source = $$"""
            #nullable enable
            using System;
            using LinkEts2Nav.Diagnostics;
            class Caller
            {
                void Run(DiagnosticLog diagnostics, ModuleLogger log, string path, Func<long> currentFrame)
                {
                    {{body}}
                }
            }
            """;
        return CSharpCompilation.Create(caller, [CSharpSyntaxTree.ParseText(source)],
            [.. Runtime, MetadataReference.CreateFromFile(typeof(DiagnosticLog).Assembly.Location)],
            Library.WithMetadataImportOptions(MetadataImportOptions.All));
    }

    [Theory]
    [InlineData("Main")]
    [InlineData("GameInput")]
    [InlineData("GameDataManager")]
    [InlineData("Ui")]
    [InlineData("NavigationRoute")]
    [InlineData("NavigationActions")]
    [InlineData("TrafficWarnings")]
    [InlineData("SpeechTrigger")]
    [InlineData("SpeechPlayback")]
    [InlineData("Diagnostics")]
    public async Task ReplayPermissionsFollowTheCallerAndTheModuleName(string module)
    {
        var errors = await ReplayCalls(module, $$"""
            _ = ReplayRecorder.Start(path, default, frame);
            _ = ReplayRecorder.StartReplay();
            Func<ReplayRecorder> startReplay = ReplayRecorder.StartReplay;
            _ = startReplay;
            recorder.Stop();
            recorder.SaveKeyframe(states);
            recorder.SaveReplay(path, null);
            const string name = "{{module}}";
            recorder.AppendData(data: default, module: name);
            """);
        var expected = module switch { "Main" => 1, "Ui" => 3, "Diagnostics" => 5, _ => 4 };
        var startReplayErrors = errors.Where(error => error.GetMessage().Contains(".StartReplay")).ToArray();
        Assert.Equal(module == "Main" ? 0 : 2, startReplayErrors.Length);
        Assert.Equal(expected + startReplayErrors.Length, errors.Length);
        Assert.All(errors, error => Assert.Equal("NAV001", error.Id));
    }

    [Theory]
    [InlineData("GameInput", "recorder.AppendData(\"Main\", default);")]
    [InlineData("Main", "recorder.AppendData(\"GameInput\", default);")]
    [InlineData("Ui", "recorder.AppendData(data: default, module: \"GameInput\");")]
    [InlineData("GameInput", "recorder.AppendData(path, default);")]
    [InlineData("GameInput", "var callback = recorder.AppendData; _ = callback;")]
    public async Task ReplayModuleNameMustBeVerifiableAtCompileTime(string module, string body)
    {
        var error = Assert.Single(await ReplayCalls(module, body));
        Assert.Equal("NAV004", error.Id);
        Assert.Contains($"'{module}'", error.GetMessage());
    }

    private static Task<ImmutableArray<Diagnostic>> ReplayCalls(string module, string body)
    {
        var source = $$"""
            using System;
            using System.Collections.Generic;
            using LinkEts2Nav.Replay;
            class Caller
            {
                void Run(ReplayRecorder recorder, string path, Func<long> frame,
                    IReadOnlyList<(string Module, ReadOnlyMemory<byte> Data)> states)
                {
                    {{body}}
                }
            }
            """;
        var caller = module == "Main" ? "LinkEts2Nav" : "LinkEts2Nav." + module;
        var replay = MetadataReference.CreateFromFile(typeof(LinkEts2Nav.Replay.ReplayRecorder).Assembly.Location);
        return Analyze(CSharpCompilation.Create(caller, [CSharpSyntaxTree.ParseText(source)], [.. Runtime, replay], Library));
    }

    internal static readonly MetadataReference[] Runtime =
    [
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location),
        MetadataReference.CreateFromFile(typeof(JsonElement).Assembly.Location)
    ];
    private static readonly MetadataReference Playback = MetadataReference.CreateFromFile(typeof(SpeechPlayback).Assembly.Location);
    private static readonly CSharpCompilationOptions Library = new(OutputKind.DynamicallyLinkedLibrary);

    private static MetadataReference PlaybackWith(string member)
    {
        var source = $$"""
            namespace LinkEts2Nav.Playback;
            public sealed class SpeechPlayback { internal SpeechPlayback() { } }
            public sealed class SpeechInstance { internal SpeechInstance() { } }
            public sealed class SpeechTemplate
            {
                private SpeechTemplate() { }
                private SpeechInstance current = new();
                {{member}}
            }
            """;
        var provider = Module(source);
        Assert.DoesNotContain(provider.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        return provider.ToMetadataReference();
    }

    private static CSharpCompilation Module(string source) =>
        CSharpCompilation.Create("LinkEts2Nav.SpeechPlayback", [CSharpSyntaxTree.ParseText(source)], Runtime, Library);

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

    private static Task<ImmutableArray<Diagnostic>> Compile(string caller, string body,
        bool usePolicy = true, MetadataReference? playback = null, string? policy = null) =>
        Analyze(Caller(caller, body, playback), usePolicy, policy);

    private static Task<ImmutableArray<Diagnostic>> Analyze(CSharpCompilation compilation,
        bool usePolicy = true, string? policy = null)
    {
        Assert.Empty(compilation.GetDiagnostics());
        var options = new AnalyzerOptions(usePolicy ? [new PolicyFile(policy)] : []);
        return compilation.WithAnalyzers([new ModuleCallAnalyzer()], options)
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
    }

    private sealed class PolicyFile(string? policy) : AdditionalText
    {
        public override string Path => System.IO.Path.Combine(AppContext.BaseDirectory, "ApprovedCalls.txt");
        public override SourceText GetText(CancellationToken cancellationToken = default) =>
            SourceText.From(policy ?? File.ReadAllText(Path));
    }
}
