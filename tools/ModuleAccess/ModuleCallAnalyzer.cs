using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace LinkEts2Nav.ModuleAccess;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ModuleCallAnalyzer : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor Denied = new(
        "NAV001", "Unapproved module call", "No approval for {0}", "Architecture",
        DiagnosticSeverity.Error, isEnabledByDefault: true,
        customTags: [WellKnownDiagnosticTags.NotConfigurable]);

    private static readonly DiagnosticDescriptor PublicParameterlessConstructor = new(
        "NAV002", "Public parameterless constructor on an exported class",
        "Generic new() can bypass caller approval for '{0}'. Make the parameterless constructor non-public and expose an approved factory if needed.",
        "Architecture", DiagnosticSeverity.Error, isEnabledByDefault: true,
        customTags: [WellKnownDiagnosticTags.NotConfigurable]);

    private static readonly DiagnosticDescriptor ExternalDependency = new(
        "NAV003", "External dependency outside its module",
        "Module '{0}' cannot use '{1}' directly. {2}", "Architecture",
        DiagnosticSeverity.Error, isEnabledByDefault: true,
        customTags: [WellKnownDiagnosticTags.NotConfigurable]);

    private static readonly DiagnosticDescriptor ModuleSource = new(
        "NAV004", "Module name must identify the caller",
        "Call {0} directly with the constant module name '{1}'{2}", "Architecture",
        DiagnosticSeverity.Error, isEnabledByDefault: true,
        customTags: [WellKnownDiagnosticTags.NotConfigurable]);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [Denied, PublicParameterlessConstructor, ExternalDependency, ModuleSource];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze |
                                               GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.RegisterSymbolAction(CheckConstructors, SymbolKind.NamedType);
        context.RegisterCompilationStartAction(start =>
        {
            CheckExternalReferences(start);
            var policy = start.Options.AdditionalFiles.SingleOrDefault(
                file => Path.GetFileName(file.Path) == "ApprovedCalls.txt");
            var approvals = policy?.GetText(start.CancellationToken)?.Lines
                .Select(line => line.ToString().Trim()).ToHashSet(StringComparer.Ordinal) ?? [];

            start.RegisterOperationAction(op => Check(op, approvals),
                OperationKind.Invocation, OperationKind.MethodReference, OperationKind.ObjectCreation,
                OperationKind.DynamicInvocation);
        });
    }

    private static void CheckExternalReferences(CompilationStartAnalysisContext start)
    {
        var compilation = start.Compilation;
        var caller = compilation.AssemblyName;
        var host = compilation.ReferencedAssemblyNames.FirstOrDefault(a => InFamily(a.Name, "ETS2LA"));
        if (host is not null)
            start.RegisterCompilationEndAction(end => end.ReportDiagnostic(Diagnostic.Create(
                ExternalDependency, Location.None, caller, host.Name, "The application runs without the ETS2LA host.")));

        // A framework reference in Ui also exposes ASP.NET Core to its dependents. Inspect the
        // symbols named by the caller, including aliases and extension methods.
        var restricted = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var reference in compilation.ReferencedAssemblyNames)
        {
            var name = reference.Name;
            string? owner = name switch
            {
                _ when InFamily(name, "TruckLib") => "LinkEts2Nav.GameDataManager",
                _ when InFamily(name, "Serilog") => "LinkEts2Nav.Infrastructure",
                _ when InFamily(name, "SoundFlow") => "LinkEts2Nav.SpeechPlayback",
                _ when InFamily(name, "Microsoft.AspNetCore") => "LinkEts2Nav.Ui",
                _ => null
            };
            if (owner is not null && owner != caller) restricted[name] = owner;
        }
        if (restricted.Count == 0) return;
        start.RegisterSyntaxNodeAction(context =>
        {
            var symbol = context.SemanticModel.GetSymbolInfo(context.Node, context.CancellationToken).Symbol;
            if (symbol is null or INamespaceSymbol) return;
            var name = symbol.ContainingAssembly?.Name;
            if (name is not null && restricted.TryGetValue(name, out var owner))
                context.ReportDiagnostic(Diagnostic.Create(ExternalDependency, context.Node.GetLocation(),
                    caller, name, $"Use {owner}."));
        }, SyntaxKind.IdentifierName, SyntaxKind.GenericName);

        static bool InFamily(string name, string root) =>
            name == root || name.StartsWith(root + ".", StringComparison.Ordinal);
    }

    private static void CheckConstructors(SymbolAnalysisContext context)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind != TypeKind.Class) return;

        // A nested class can only be used outside the module if its enclosing types allow it.
        for (var current = type; current != null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Protected
                or Accessibility.ProtectedOrInternal))
                return;
        }

        // In Create<T>() where T : new(), the expression new T() has no concrete constructor
        // for NAV001 to check. Reject the public constructor at its source, including the one
        // the compiler supplies when the author declares no constructors.
        var constructor = type.InstanceConstructors.FirstOrDefault(c =>
            c.DeclaredAccessibility == Accessibility.Public && c.Parameters.IsEmpty);
        if (constructor is null) return;

        var location = constructor.IsImplicitlyDeclared ? type.Locations[0] : constructor.Locations[0];
        context.ReportDiagnostic(Diagnostic.Create(PublicParameterlessConstructor, location, type));
    }

    private static void Check(OperationAnalysisContext context, HashSet<string> approvals)
    {
        var method = context.Operation switch
        {
            IInvocationOperation call => call.TargetMethod,
            IMethodReferenceOperation reference => reference.Method,
            IObjectCreationOperation creation => creation.Constructor,
            IDynamicInvocationOperation call => ResolveDynamicModuleNameCall(context, call),
            _ => null
        };
        if (method is null) return;

        var definition = (method.ReducedFrom ?? method).OriginalDefinition;
        var owner = definition.ContainingAssembly?.Name;
        var caller = context.Compilation.AssemblyName;
        // Every project gets the .NET memory mapping API. Restrict named mappings
        // at the call site while allowing ordinary file-backed access to map archives.
        if (caller != "LinkEts2Nav.GameInput" && owner == "System.IO.MemoryMappedFiles" &&
            definition.ContainingType.Name == "MemoryMappedFile" &&
            definition.Name is "OpenExisting" or "CreateOrOpen")
        {
            context.ReportDiagnostic(Diagnostic.Create(ExternalDependency, context.Operation.Syntax.GetLocation(),
                caller, definition.Name, "Use LinkEts2Nav.GameInput."));
            return;
        }

        // The executable keeps the assembly name LinkEts2Nav. The other modules have a suffix.
        if (owner is null || owner == caller ||
            (owner != "LinkEts2Nav" && !owner.StartsWith("LinkEts2Nav.", StringComparison.Ordinal)))
            return;

        var key = $"{caller} -> {owner} | {Signature(definition)}";
        if (!approvals.Contains(key))
        {
            context.ReportDiagnostic(Diagnostic.Create(Denied, context.Operation.Syntax.GetLocation(), key));
            return;
        }

        if (RequiresModuleName(definition))
            CheckModuleName(context, definition.Name);
    }

    private static IMethodSymbol? ResolveDynamicModuleNameCall(OperationAnalysisContext context,
        IDynamicInvocationOperation call)
    {
        if (call.Operation is not IDynamicMemberReferenceOperation member ||
            member.MemberName is not ("Register" or "AppendData"))
            return null;

        var caller = context.Compilation.AssemblyName;
        if (member.Instance?.Type is IDynamicTypeSymbol)
        {
            // A dynamic receiver with the same call shape can resolve to a protected API.
            if (member.TypeArguments.IsEmpty &&
                (member.MemberName, call.Arguments.Length) is ("Register", 1) or ("AppendData", 2) &&
                (caller == "LinkEts2Nav" || caller?.StartsWith("LinkEts2Nav.", StringComparison.Ordinal) == true))
                CheckModuleName(context, member.MemberName);
            return null;
        }

        // Dynamic arguments defer overload resolution even on a statically typed receiver.
        var semanticModel = context.Compilation.GetSemanticModel(call.Syntax.SyntaxTree);
        return semanticModel.GetMemberGroup(member.Syntax, context.CancellationToken)
            .OfType<IMethodSymbol>().FirstOrDefault(RequiresModuleName);
    }

    private static bool RequiresModuleName(IMethodSymbol method) =>
        (method.ContainingAssembly?.Name, method.Name, method.ContainingType.ToDisplayString()) is
            ("LinkEts2Nav.Replay", "AppendData", "LinkEts2Nav.Replay.IReplayAppender" or "LinkEts2Nav.Replay.ReplayRecorder") or
            ("LinkEts2Nav.Infrastructure", "Register", "LinkEts2Nav.Diagnostics.IModuleLoggerRegistry" or "LinkEts2Nav.Diagnostics.DiagnosticLog");

    private static void CheckModuleName(OperationAnalysisContext context, string method)
    {
        var caller = context.Compilation.AssemblyName;
        var expected = caller == "LinkEts2Nav" ? "Main" : caller!.Substring("LinkEts2Nav.".Length);
        // Method groups and dynamic invocations cannot prove the bound argument is the module name.
        var argument = (context.Operation as IInvocationOperation)?.Arguments
            .FirstOrDefault(a => a.Parameter?.Ordinal == 0);
        if (argument?.Value.ConstantValue is { HasValue: true, Value: string module } && module == expected)
            return;
        var guidance = context.Operation is IDynamicInvocationOperation ? ". Use a statically bound call." : "";
        context.ReportDiagnostic(Diagnostic.Create(ModuleSource, context.Operation.Syntax.GetLocation(),
            method, expected, guidance));
    }

    private static string Signature(IMethodSymbol method)
    {
        // Documentation IDs encode all by-reference parameters as '@' and omit return modes.
        // Keep existing approvals for value-only methods unchanged.
        var modes = method.Parameters.Any(p => p.RefKind != RefKind.None)
            ? $" [{string.Join(", ", method.Parameters.Select(p => ParameterMode(p.RefKind)))}]"
            : "";
        var result = method.ReturnsByRefReadonly ? "ref readonly " : method.ReturnsByRef ? "ref " : "";
        return $"{method.GetDocumentationCommentId()}{modes} -> {result}{method.ReturnType}";
    }

    private static string ParameterMode(RefKind kind) => kind switch
    {
        RefKind.None => "value",
        RefKind.In => "in",
        RefKind.Out => "out",
        RefKind.Ref => "ref",
        RefKind.RefReadOnlyParameter => "ref readonly",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
