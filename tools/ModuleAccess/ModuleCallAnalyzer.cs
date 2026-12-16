using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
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

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Denied, PublicParameterlessConstructor];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze |
                                               GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.RegisterSymbolAction(CheckConstructors, SymbolKind.NamedType);
        context.RegisterCompilationStartAction(start =>
        {
            var policy = start.Options.AdditionalFiles.SingleOrDefault(
                file => Path.GetFileName(file.Path) == "ApprovedCalls.txt");
            var approvals = policy?.GetText(start.CancellationToken)?.Lines
                .Select(line => line.ToString().Trim()).ToHashSet(StringComparer.Ordinal) ?? [];

            start.RegisterOperationAction(op => Check(op, approvals),
                OperationKind.Invocation, OperationKind.MethodReference, OperationKind.ObjectCreation);
        });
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
            _ => null
        };
        if (method is null) return;

        var definition = (method.ReducedFrom ?? method).OriginalDefinition;
        var owner = definition.ContainingAssembly?.Name;
        var caller = context.Compilation.AssemblyName;
        // The host loads the main module as LinkEts2Nav.dll. Only the other modules have a suffix.
        if (owner is null || owner == caller ||
            (owner != "LinkEts2Nav" && !owner.StartsWith("LinkEts2Nav.", StringComparison.Ordinal)))
            return;

        var key = $"{caller} -> {owner} | {Signature(definition)}";
        if (!approvals.Contains(key))
            context.ReportDiagnostic(Diagnostic.Create(Denied, context.Operation.Syntax.GetLocation(), key));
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
