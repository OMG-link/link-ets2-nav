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

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Denied];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze |
                                               GeneratedCodeAnalysisFlags.ReportDiagnostics);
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
        if (owner is null || owner == caller || !owner.StartsWith("LinkEts2Nav.", StringComparison.Ordinal))
            return;

        // Match the resolved overload, including its return type. Never trust source spelling.
        var key = $"{caller} -> {owner} | {definition.GetDocumentationCommentId()} -> {definition.ReturnType}";
        if (!approvals.Contains(key))
            context.ReportDiagnostic(Diagnostic.Create(Denied, context.Operation.Syntax.GetLocation(), key));
    }
}
