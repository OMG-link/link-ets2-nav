using System.Collections.Immutable;
using System.Reflection;
using LinkEts2Nav;
using LinkEts2Nav.ModuleAccess;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Infrastructure;
using LinkEts2Nav.Input;
using System.Text.Json;
using LinkEts2Nav.Replay;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace ModuleAccess.Tests;

public sealed class ModuleCallTests
{
    [Theory]
    [InlineData("TruckLib", "GameDataManager")]
    [InlineData("TruckLib.HashFs", "GameDataManager")]
    [InlineData("Serilog", "Infrastructure")]
    [InlineData("Serilog.Sinks.File", "Infrastructure")]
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
    public async Task UnlistedCallerCannotSuppressTheCheck()
    {
        var errors = await Analyze(Caller("Other", """
            #pragma warning disable NAV001
            exporter.SaveReplay(path, null);
            """));
        Assert.Equal("NAV001", Assert.Single(errors).Id);
    }

    [Fact]
    public async Task MissingPolicyDoesNotGrantAccess()
    {
        var errors = await Analyze(Caller("Ui", "exporter.SaveReplay(path, null);"), usePolicy: false);
        Assert.Equal("NAV001", Assert.Single(errors).Id);
    }

    [Fact]
    public async Task UnsuffixedMainAssemblyRequiresCallerApproval()
    {
        const string source = "public static class Plugin { public static void Run() { } }";
        var main = CSharpCompilation.Create("LinkEts2Nav",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: TestContext.Current.CancellationToken)], Runtime, Library);
        var caller = Caller("Ui", "Plugin.Run();").AddReferences(main.ToMetadataReference());
        Assert.Equal("NAV001", Assert.Single(await Analyze(caller)).Id);
    }

    [Fact]
    public void DriverExportsOnlyTheApprovedEntryMethods()
    {
        var entry = typeof(NavigationDriver);
        Assert.Equal(entry, Assert.Single(entry.Assembly.ExportedTypes));
        var methods = entry.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
        Assert.Equal(["Replay", "Rerecord", "Run", "SelfTest"], methods.Select(method => method.Name).Order());
        Assert.All(methods, method => Assert.Equal(typeof(int), method.ReturnType));
    }

    [Theory]
    [InlineData("Main")]
    [InlineData("Infrastructure")]
    [InlineData("GameDataManager")]
    [InlineData("GameInput")]
    [InlineData("NavigationActions")]
    [InlineData("NavigationRoute")]
    [InlineData("Replay")]
    [InlineData("SpeechPlayback")]
    [InlineData("SpeechTrigger")]
    [InlineData("TrafficWarnings")]
    [InlineData("Ui")]
    public async Task OnlyMainCanCallOrReferenceTheDriverEntries(string module)
    {
        var allowed = module == "Main";
        await CheckAccess(module, "LinkEts2Nav.NavigationDriver.Run", "path, path, 0, default, default", allowed);
        await CheckAccess(module, "LinkEts2Nav.NavigationDriver.Replay", "path, path, default, default", allowed);
        await CheckAccess(module, "LinkEts2Nav.NavigationDriver.Rerecord", "path, path, path, default", allowed);
        await CheckAccess(module, "LinkEts2Nav.NavigationDriver.SelfTest", "path, default", allowed);
    }

    [Theory]
    [InlineData("private")]
    [InlineData("internal")]
    public void GenericFactoryCannotBypassCreationApproval(string visibility)
    {
        var provider = Module($"public sealed class Sample {{ {visibility} Sample() {{ }} }}");
        var caller = Caller("Other", """
            static T Create<T>() where T : new() => new T();
            _ = Create<Sample>();
            """).AddReferences(provider.ToMetadataReference());
        var error = Assert.Single(caller.GetDiagnostics(TestContext.Current.CancellationToken),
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

    private const string TestApproval = "LinkEts2Nav.Ui -> LinkEts2Nav.Example | ";

    [Fact]
    public async Task ParameterizedConstructorStillRequiresCallerApproval()
    {
        var provider = Module("public class Sample { public Sample(string text) { } }");
        const string policy = TestApproval + "M:Sample.#ctor(System.String) -> void";
        var caller = Caller("Ui", "_ = new Sample(path);").AddReferences(provider.ToMetadataReference());
        Assert.Empty(await Analyze(caller, policy: policy));
        var errors = await Analyze(caller.WithAssemblyName("LinkEts2Nav.Other"), policy: policy);
        Assert.Equal("NAV001", Assert.Single(errors).Id);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("ref", false)]
    [InlineData("ref readonly", false)]
    public async Task ValueApprovalDoesNotAllowAReferenceReturn(string mode, bool allowed)
    {
        var provider = Module($"public interface ISource {{ {mode} int Read(); }}");
        const string policy = TestApproval + "M:ISource.Read -> int";
        var caller = Caller("Ui", "ISource source = null; _ = source.Read();").AddReferences(provider.ToMetadataReference());
        var errors = await Analyze(caller, policy: policy);
        if (allowed) Assert.Empty(errors);
        else
        {
            var error = Assert.Single(errors);
            Assert.Equal("NAV001", error.Id);
            Assert.EndsWith($" -> {mode} int", error.GetMessage());
        }
    }

    [Theory]
    [InlineData("in", "in", true)]
    [InlineData("ref", "ref", false)]
    [InlineData("out", "out", false)]
    [InlineData("ref readonly", "in", false)]
    public async Task InputOnlyApprovalMatchesOnlyInParameters(string modifier, string argument, bool allowed)
    {
        const string policy = TestApproval + "M:ISink.Write(System.Int32@) [in] -> void";
        var provider = Module($"public interface ISink {{ void Write({modifier} int value); }}");
        var caller = Caller("Ui", $"ISink sink = null; int x = 0; sink.Write({argument} x);")
            .AddReferences(provider.ToMetadataReference());
        var errors = await Analyze(caller, policy: policy);
        if (allowed) Assert.Empty(errors);
        else
        {
            var error = Assert.Single(errors);
            Assert.Equal("NAV001", error.Id);
            Assert.Contains($"[{modifier}] ->", error.GetMessage());
        }
    }

    [Fact]
    public void ImplementationReferencesIncludeFieldsAndParametersWithoutCalls()
    {
        var source = CSharpSyntaxTree.ParseText("""
            using LinkEts2Nav.Diagnostics;
            using LinkEts2Nav.Input;
            using LinkEts2Nav.Map;
            using LinkEts2Nav.Replay;
            public class Probe
            {
                public ReplayRecorder Field;
                void Accept(GameInputSession session, IModuleLogger log, ReplaySaveException error) { }
            }
            """, cancellationToken: TestContext.Current.CancellationToken);
        var caller = CSharpCompilation.Create("LinkEts2Nav.Ui", [source], References, Library);
        using var image = new MemoryStream();
        var result = caller.Emit(image, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        var dependencies = ModuleGraph.ImplementationReferences(caller,
            MetadataReference.CreateFromImage(image.ToArray())).ToArray();
        Assert.Equal(2, dependencies.Length);
        Assert.Contains(dependencies, item => item.Contains(nameof(ReplayRecorder)));
        Assert.Contains(dependencies, item => item.Contains(nameof(GameInputSession)));
    }

    [Theory]
    [InlineData("Driver")]
    [InlineData("Main")]
    [InlineData("GameDataManager")]
    [InlineData("NavigationRoute")]
    [InlineData("SpeechTrigger")]
    [InlineData("Ui")]
    public async Task OnlyDriverCanRunGameInputAndSubscribeToSessionEvents(string module)
    {
        var driver = module == "Driver";
        await CheckAccess(module, "GameInputSession.Start", "context, appender, path", driver);
        await CheckAccess(module, "GameInputSession.StartReplay", "context, appender", driver);
        await CheckAccess(module, "input.GetGameAvailability", "", driver);
        await CheckAccess(module, "availability.GetGameAvailability", "", module == "Ui");
        var errors = await Analyze(Caller(module, """
            var saves = input.SubscribeSaveLoads();
            var reconnects = input.SubscribeReconnects();
            input.SynchronizeFrame();
            saves.ReadNew();
            reconnects.Dispose();
            """));
        Assert.Equal(driver ? 0 : 5, errors.Length);
        Assert.All(errors, error => Assert.Equal("NAV001", error.Id));
    }

    [Theory]
    [InlineData("GameInput", true)]
    [InlineData("Driver", false)]
    [InlineData("Main", false)]
    [InlineData("GameDataManager", true)]
    [InlineData("Ui", false)]
    public async Task OnlyGdmMayQueryOfficialMapSourceFromAnotherModule(string module, bool allowed)
    {
        await CheckAccess(module, "input.GetOfficialMapSource", "", module == "GameInput");
        await CheckAccess(module, "maps.GetOfficialMapSource", "", allowed);
    }

    [Theory]
    [InlineData("GameInput", true)]
    [InlineData("GameDataManager", true)]
    [InlineData("Ui", true)]
    [InlineData("NavigationRoute", false)]
    [InlineData("NavigationActions", false)]
    [InlineData("TrafficWarnings", false)]
    [InlineData("SpeechTrigger", false)]
    [InlineData("SpeechPlayback", false)]
    [InlineData("Replay", false)]
    [InlineData("Driver", false)]
    [InlineData("Main", false)]
    public async Task OnlyApprovedModulesCanUseTheContext(string module, bool allowed)
    {
        await CheckAccess(module, "context.GetStoppingToken", "", allowed);
        await CheckAccess(module, "context.ReportException", "new Exception()", allowed);
        await CheckAccess(module, "context.OnStop", "static () => { }", allowed);
        await CheckAccess(module, "context.GetDiagnostics", "", allowed);
    }

    [Fact]
    public void SessionStartupRequiresInterfaceDependencies()
    {
        var gdm = typeof(LinkEts2Nav.Map.GameDataManager);
        var input = typeof(GameInputSession);
        var ui = typeof(LinkEts2Nav.Ui.PluginUi);
        var nullability = new NullabilityInfoContext();
        Check(input, "Start", input, typeof(IModuleContext), typeof(IReplayAppender), typeof(string));
        Check(input, "StartReplay", input, typeof(IModuleContext), typeof(IReplayAppender));
        foreach (var method in new[] { "Start", "StartReplay" })
            Check(gdm, method, gdm, typeof(IModuleContext), typeof(IReplayAppender), typeof(IOfficialMapSourceProvider));
        foreach (var type in new[] { input, gdm })
        {
            Assert.Contains(typeof(IReplayState), type.GetInterfaces());
            Assert.Contains(typeof(IReplayInput), type.GetInterfaces());
            foreach (var method in new[] { "CaptureKeyframe", "AcceptReplayInput", "RestoreReplayKeyframe",
                "CheckReplayKeyframe", "CorrectReplayKeyframe" })
                Assert.Null(type.GetMethod(method));
        }
        Assert.Equal("GameDataManager", gdm.GetField("ModuleName")!.GetRawConstantValue());
        Check(ui, "Start", typeof(void), typeof(IModuleContext), typeof(IReplayExporter),
            typeof(IGameAvailability), typeof(int), typeof(Action<Uri>));
        Assert.Equal(typeof(void), input.GetMethod(nameof(GameInputSession.SynchronizeFrame))!.ReturnType);
        foreach (var name in new[] { "recorder", "logger", "input" })
        {
            var field = input.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            Assert.Equal(NullabilityState.NotNull, nullability.Create(field).ReadState);
        }
        var old = Caller("Driver", "_ = GameInputSession.StartReplay(onStop, appender, registry);");
        Assert.Contains(old.GetDiagnostics(TestContext.Current.CancellationToken), error => error.Id == "CS1501");

        void Check(Type type, string name, Type result, params Type[] expected)
        {
            var method = Assert.Single(type.GetMethods(), method => method.Name == name);
            Assert.True(method.IsStatic);
            Assert.Equal(result, method.ReturnType);
            var parameters = method.GetParameters();
            Assert.Equal(expected, parameters.Select(parameter => parameter.ParameterType));
            Assert.All(parameters, parameter =>
            {
                Assert.False(parameter.IsOptional);
                Assert.False(parameter.HasDefaultValue);
                if (!parameter.ParameterType.IsValueType)
                    Assert.Equal(NullabilityState.NotNull, nullability.Create(parameter).ReadState);
            });
        }
    }

    [Theory]
    [InlineData("Driver", true)]
    [InlineData("Main", false)]
    [InlineData("GameInput", false)]
    [InlineData("NavigationRoute", false)]
    public Task OnlyDriverCanStartUi(string module, bool allowed) =>
        CheckAccess(module, "LinkEts2Nav.Ui.PluginUi.Start", "context, exporter, availability, 0, null", allowed);

    [Theory]
    [InlineData("Driver")]
    [InlineData("Main")]
    [InlineData("Ui")]
    [InlineData("GameDataManager")]
    [InlineData("GameInput")]
    [InlineData("NavigationActions")]
    [InlineData("NavigationRoute")]
    [InlineData("SpeechPlayback")]
    [InlineData("SpeechTrigger")]
    [InlineData("TrafficWarnings")]
    [InlineData("Replay")]
    public async Task DiagnosticCallsAndMethodReferencesUseApprovedScope(string module)
    {
        var driver = module == "Driver";
        await CheckAccess(module, "DiagnosticLog.Start", "path, default, frame, DiagnosticLevel.Information", driver);
        await CheckAccess(module, "diagnostics.Stop", "", driver);
        await CheckAccess(module, "diagnostics.Register", $"\"{module}\"", driver);
        await CheckAccess(module, "registry.Register", $"\"{module}\"", !driver && module != "Main");
        await CheckAccess(module, "log.Write", "DiagnosticLevel.Information, path", module != "Main");
    }

    [Fact]
    public void PreviousDiagnosticStartSignatureIsUnavailable()
    {
        var caller = Caller("Driver", "_ = DiagnosticLog.Start(path, default, frame);");
        var error = Assert.Single(caller.GetDiagnostics(TestContext.Current.CancellationToken),
            entry => entry.Severity == DiagnosticSeverity.Error);
        Assert.Equal("CS7036", error.Id);
    }

    [Theory]
    [InlineData("Driver")]
    [InlineData("Main")]
    [InlineData("GameInput")]
    [InlineData("GameDataManager")]
    [InlineData("Ui")]
    [InlineData("NavigationRoute")]
    [InlineData("NavigationActions")]
    [InlineData("TrafficWarnings")]
    [InlineData("SpeechTrigger")]
    [InlineData("SpeechPlayback")]
    [InlineData("Infrastructure")]
    public async Task ReplayPermissionsFollowTheCallerAndTheModuleName(string module)
    {
        var driver = module == "Driver";
        await CheckAccess(module, "ReplayRecorder.StartRolling", "path, 100, default, frame, registry", driver);
        await CheckAccess(module, "ReplayRecorder.StartFullSession", "path, 100, default, frame, registry", driver);
        await CheckAccess(module, "ReplayRecorder.StartBlackHole", "", driver);
        await CheckAccess(module, "recorder.Stop", "", driver);
        await CheckAccess(module, "recorder.SaveKeyframe", "null", driver);
        await CheckAccess(module, "recorder.AppendPluginRestart", "", driver);
        await CheckAccess(module, "recorder.SaveReplay", "path, null", false);
        await CheckAccess(module, "exporter.SaveReplay", "path, null", module == "Ui");
        var args = $"data: default, module: \"{module}\"";
        await CheckAccess(module, "recorder.AppendData", args, driver);
        await CheckAccess(module, "appender.AppendData", args, module is not ("Driver" or "Main" or "Infrastructure"));
    }

    [Theory]
    [InlineData("ReplayRecorder.Start(path, default, frame)", "CS0117")]
    [InlineData("ReplayRecorder.StartRolling(path, 100, default, frame)", "CS7036")]
    [InlineData("ReplayRecorder.StartReplay()", "CS0117")]
    public void PreviousReplayFactoriesAreUnavailable(string call, string expectedError)
    {
        var caller = Caller("Driver", $"_ = {call};");
        Assert.Equal(expectedError, Assert.Single(caller.GetDiagnostics(TestContext.Current.CancellationToken),
            entry => entry.Severity == DiagnosticSeverity.Error).Id);
    }

    [Theory]
    [InlineData("GameInput", "appender.AppendData(\"Main\", default);")]
    [InlineData("Ui", "appender.AppendData(data: default, module: \"GameInput\");")]
    [InlineData("GameInput", "const string Name = \"Game\" + \"DataManager\"; appender.AppendData(Name, default);")]
    [InlineData("GameDataManager", "appender.AppendData(\"GameInput\", default);")]
    [InlineData("Driver", "recorder.AppendData(\"GameInput\", default);")]
    [InlineData("Driver", "recorder.AppendData(\"Main\", default);")]
    [InlineData("Driver", "diagnostics.Register(\"Ui\");")]
    [InlineData("Driver", "diagnostics.Register(\"Main\");")]
    [InlineData("Driver", "diagnostics.Register(null);")]
    [InlineData("Ui", "registry.Register(\"Main\");")]
    [InlineData("Ui", "registry.Register(\"Driver\");")]
    [InlineData("GameInput", "registry.Register(nameof(GameInputSession));")]
    public async Task ModuleNameRejectsAStaticallyKnownMismatch(string module, string body)
    {
        var error = Assert.Single(await Analyze(Caller(module, body)));
        Assert.Equal("NAV004", error.Id);
        Assert.Contains($"'{module}'", error.GetMessage());
    }

    [Theory]
    [InlineData("GameInput", "appender.AppendData(path, default);")]
    [InlineData("GameDataManager", "appender.AppendData(path, default);")]
    [InlineData("Driver", "recorder.AppendData(path, default);")]
    [InlineData("Driver", "diagnostics.Register(path);")]
    [InlineData("GameInput", "registry.Register(path);")]
    [InlineData("GameInput", "const string Name = \"Game\" + \"Input\"; registry.Register(Name);")]
    public async Task ModuleNameAllowsMatchingConstantsAndUnknownNames(string module, string body) =>
        Assert.Empty(await Analyze(Caller(module, body)));

    [Theory]
    [InlineData("GameInput", "registry.Register((dynamic)path);")]
    [InlineData("Driver", "diagnostics.Register((dynamic)path);")]
    [InlineData("Ui", "dynamic target = registry; target.Register(path);")]
    [InlineData("Ui", "dynamic target = registry; target?.Register(path);")]
    [InlineData("Ui", "dynamic target = registry; target.Register(\"GameInput\");")]
    [InlineData("GameInput", "((dynamic)registry).Register(\"GameInput\");")]
    [InlineData("GameInput", "appender.AppendData((dynamic)path, Array.Empty<byte>());")]
    [InlineData("Driver", "recorder.AppendData(data: Array.Empty<byte>(), module: (dynamic)path);")]
    [InlineData("Driver", "recorder.AppendData(\"Driver\", (dynamic)Array.Empty<byte>());")]
    [InlineData("Driver", "recorder.AppendData(\"Ui\", (dynamic)Array.Empty<byte>());")]
    [InlineData("Ui", "dynamic target = appender; target.AppendData(path, Array.Empty<byte>());")]
    [InlineData("Driver", "((dynamic)recorder).AppendData(\"Driver\", Array.Empty<byte>());")]
    public async Task DynamicCallsDoNotReportModuleNameErrors(string module, string body) =>
        Assert.Empty(await Analyze(Caller(module, body)));

    [Theory]
    [InlineData("diagnostics.Register((dynamic)path);")]
    [InlineData("recorder.AppendData((dynamic)path, Array.Empty<byte>());")]
    public async Task DynamicArgumentsDoNotGrantPermissionToCallKnownModuleMethods(string body)
    {
        var error = Assert.Single(await Analyze(Caller("Ui", body)));
        Assert.Equal("NAV001", error.Id);
    }

    [Theory]
    [InlineData("IOverloadedRegistry", "target.Register((dynamic)path)")]
    [InlineData("IOverloadedAppender", "target.AppendData((dynamic)path, Array.Empty<byte>())")]
    public async Task DynamicOverloadsWithAnUnrelatedCandidateDoNotReportPermissionErrors(string type, string call)
    {
        const string declarations = """
            interface IOverloadedRegistry : IModuleLoggerRegistry
            {
                void Register(int value);
            }
            interface IOverloadedAppender : IReplayAppender
            {
                void AppendData(int value, byte[] data);
            }
            """;
        var caller = Caller("Driver", $"{type} target = null; {call};", declarations);
        var tree = Assert.Single(caller.SyntaxTrees);
        var cancellation = TestContext.Current.CancellationToken;
        var invocation = tree.GetRoot(cancellation).DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(node => node.ToString() == call);
        Assert.Equal(2, caller.GetSemanticModel(tree).GetMemberGroup(invocation.Expression, cancellation).Length);
        Assert.Empty(await Analyze(caller));
    }

    [Theory]
    [InlineData("System.Threading.CancellationToken.None.Register((dynamic)(Action)(() => { }));")]
    [InlineData("dynamic token = System.Threading.CancellationToken.None; token.Register((Action)(() => { }), false);")]
    [InlineData("dynamic value = path; _ = value.ToUpperInvariant();")]
    public async Task DynamicCallsOutsideTheModuleNameCheckRemainAllowed(string body) =>
        Assert.Empty(await Analyze(Caller("Ui", body)));

    [Theory]
    [InlineData("Driver", false, false)]
    [InlineData("Main", false, false)]
    [InlineData("GameInput", false, false)]
    [InlineData("NavigationRoute", true, true)]
    [InlineData("NavigationActions", false, true)]
    [InlineData("TrafficWarnings", false, true)]
    public async Task GdmPermissionsFollowTheCallerAndInterface(string module, bool canRequest, bool canRegister)
    {
        await CheckAccess(module, "requester.RequestSector", "0, 0", canRequest);
        await CheckAccess(module, "callbacks.RegisterSectorLoaded", "0, 0, static () => { }", canRegister);
        var driver = module == "Driver";
        await CheckAccess(module, "GameDataManager.Start", "context, appender, maps", driver);
        await CheckAccess(module, "GameDataManager.StartReplay", "context, appender, maps", driver);
        await CheckAccess(module, "gdm.SynchronizeFrame", "", driver);
    }

    [Theory]
    [InlineData("Driver")]
    [InlineData("Main")]
    [InlineData("GameInput")]
    [InlineData("GameDataManager")]
    [InlineData("NavigationRoute")]
    [InlineData("NavigationActions")]
    [InlineData("TrafficWarnings")]
    [InlineData("SpeechSynthesis")]
    [InlineData("SpeechTrigger")]
    [InlineData("SpeechPlayback")]
    [InlineData("Ui")]
    [InlineData("Infrastructure")]
    public async Task ReplayMethodsAndMethodReferencesAreRestrictedToDriver(string module)
    {
        var driver = module == "Driver";
        await CheckAccess(module, "ReplayReader.Read", "path", driver);
        await CheckAccess(module, "state.CaptureKeyframe", "", driver);
        await CheckAccess(module, "state.CheckReplayKeyframe", "default", driver);
        await CheckAccess(module, "state.RestoreReplayKeyframe", "default", driver);
        await CheckAccess(module, "replayInput.AcceptReplayInput", "default", driver);
    }

    private static async Task CheckAccess(string module, string method, string arguments, bool allowed)
    {
        var errors = await Analyze(Caller(module, $"{method}({arguments}); var callback = {method}; _ = callback;"));
        if (!allowed)
        {
            Assert.Equal(2, errors.Length);
            Assert.All(errors, error =>
            {
                Assert.Equal("NAV001", error.Id);
                Assert.Equal(DiagnosticSeverity.Error, error.Severity);
                Assert.Contains(method[method.LastIndexOf('.')..], error.GetMessage());
            });
        }
        else Assert.Empty(errors);
    }

    internal static readonly MetadataReference[] Runtime =
    [
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Uri).Assembly.Location),
        MetadataReference.CreateFromFile(Assembly.Load("System.Runtime").Location),
        MetadataReference.CreateFromFile(typeof(JsonElement).Assembly.Location)
    ];
    private static readonly MetadataReference[] References =
    [
        .. Runtime,
        MetadataReference.CreateFromFile(typeof(Microsoft.CSharp.RuntimeBinder.Binder).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(NavigationDriver).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(GameInputSession).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(LinkEts2Nav.Map.GameDataManager).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(ReplayRecorder).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(DiagnosticLog).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(LinkEts2Nav.Ui.PluginUi).Assembly.Location)
    ];
    private static readonly CSharpCompilationOptions Library = new(OutputKind.DynamicallyLinkedLibrary);

    private static CSharpCompilation Module(string source) =>
        CSharpCompilation.Create("LinkEts2Nav.Example", [CSharpSyntaxTree.ParseText(source)], Runtime, Library);

    private static CSharpCompilation Caller(string module, string body, string declarations = "")
    {
        var source = $$"""
            using System;
            using LinkEts2Nav.Diagnostics;
            using LinkEts2Nav.Infrastructure;
            using LinkEts2Nav.Input;
            using LinkEts2Nav.Map;
            using LinkEts2Nav.Replay;
            {{declarations}}
            class Caller
            {
                void Run(IModuleContext context, GameInputSession input, IGameAvailability availability, IOfficialMapSourceProvider maps,
                    Action<Action> onStop, ReplayRecorder recorder, IReplayAppender appender, IReplayExporter exporter,
                    DiagnosticLog diagnostics, IModuleLoggerRegistry registry, IModuleLogger log, string path, Func<long> frame,
                    GameDataManager gdm, ISectorLoadRequester requester, ISectorLoadCallbackRegistry callbacks,
                    IReplayState state, IReplayInput replayInput)
                {
                    {{body}}
                }
            }
            """;
        var caller = module == "Main" ? "LinkEts2Nav" : "LinkEts2Nav." + module;
        return CSharpCompilation.Create(caller, [CSharpSyntaxTree.ParseText(source)], References, Library);
    }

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
