using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace LinkEts2Nav.Tests;

// Only the two standalone probes load this generator. Each AdditionalFile replaces one
// linked Compile item. Require a unique observation site so drift fails the test build.
[Generator]
public sealed class ObservationGenerator : IIncrementalGenerator
{
    private static readonly DiagnosticDescriptor InvalidSite = new("OBS001", "Missing or ambiguous observation",
        "Cannot observe {0} in {1}: {2}", "Acceptance", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var files = context.AdditionalTextsProvider.Where(file => file.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase));
        context.RegisterSourceOutput(files.Combine(context.ParseOptionsProvider),
            static (output, input) => Generate(output, input.Left, (CSharpParseOptions)input.Right));
    }

    private static void Generate(SourceProductionContext output, AdditionalText file, CSharpParseOptions options)
    {
        var filename = Path.GetFileName(file.Path);
        var text = file.GetText(output.CancellationToken)!;
        var root = CSharpSyntaxTree.ParseText(text, options).GetCompilationUnitRoot(output.CancellationToken);
        var site = filename;
        try
        {
            switch (filename)
            {
                case "GameInputSource.cs":
                    Edit("LiveGameInputSource", "Enqueue", body => body.WithStatements([
                        ParseStatement("ReceiverObservations.Enqueuing?.Invoke(input.Kind);"),
                        .. body.Statements,
                        ParseStatement("ReceiverObservations.Enqueued(input);")]));
                    Edit("LiveGameInputSource", "TakePipeInputs", body =>
                    {
                        var locked = (BlockSyntax)body.DescendantNodes().OfType<LockStatementSyntax>().Single().Statement;
                        return body.ReplaceNode(locked, Enter(locked, "TakingBatch"));
                    });
                    Edit("LiveGameInputSource", "Stop", body =>
                        Before(body, "GetAwaiter", "ReceiverObservations.WaitingForReceiver?.Invoke();"));
                    break;
                case "GameInputFrame.cs":
                    Edit("GameInputFrame", ".ctor", body =>
                    {
                        var telemetry = body.Statements.OfType<ExpressionStatementSyntax>().Single(statement =>
                            statement.Expression is AssignmentExpressionSyntax { Left: IdentifierNameSyntax left } &&
                            left.Identifier.ValueText == "Telemetry");
                        return body.InsertNodesAfter(telemetry, [ParseStatement("ReceiverObservations.Copying?.Invoke();")]);
                    });
                    break;
                case "GameInputSession.cs":
                    Edit("GameInputSession", "ProcessPipeInput", body =>
                        Before(body, "DecodeAndValidate", "ReceiverObservations.Processing?.Invoke(message.Type);"));
                    Edit("GameInputSession", "PublishFrame", body =>
                        Before(body, "Publish", "ReceiverObservations.Publishing?.Invoke();", "Ferries"));
                    break;
                case "GameLogTail.cs":
                    Edit("GameLogTail", "ReadNew", body => Enter(body, "Reading"));
                    break;
                case "GameStateDecoder.cs":
                    Edit("GameStateDecoder", "DecodeAndValidate", body => Enter(body, "Decoding", "message.Type"));
                    Edit("GameStateDecoder", "Commit", body => Enter(body, "Committing"));
                    break;
                case "GamePipeReceiver.cs":
                    Edit("GamePipeReceiver", "ReadConnectionAsync", body =>
                    {
                        var retry = body.DescendantNodes().OfType<ContinueStatementSyntax>().Single();
                        return body.ReplaceNode(retry,
                            Block(ParseStatement("GamePipeReceiverProbe.IncompleteMessageRead?.Invoke(length);"), retry));
                    });
                    break;
                case "NavigationSession.cs":
                    Edit("NavigationSession", "ExecuteFrame", body =>
                        Before(body, "frame", "GameLoopObservations.GameFrameStarting?.Invoke(CurrentFrame());"));
                    Edit("NavigationSession", "RequestRestart", body => body.WithStatements(
                        body.Statements.Insert(0, ParseStatement("GameLoopObservations.Restarting?.Invoke();"))));
                    Edit("NavigationSession", "RunFrames", body =>
                    {
                        var wait = CallStatement(body, "Wait", "wake");
                        return body.ReplaceNode(wait, IfStatement(
                            ParseExpression("!GameLoopObservations.RunFramesWithoutDelay"), wait));
                    });
                    break;
                default:
                    throw new InvalidOperationException("Unexpected probe source file.");
            }

            // Insertions contain no newlines, so exceptions point to the original source line.
            output.AddSource(filename, $"#nullable enable\n#line 1 \"{filename}\"\n" + root.ToFullString());
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidCastException)
        {
            output.ReportDiagnostic(Diagnostic.Create(InvalidSite, Location.None, site, filename, error.Message));
        }

        void Edit(string type, string method, Func<BlockSyntax, BlockSyntax> observe)
        {
            site = $"{type}.{method}";
            var members = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
                .Single(declaration => declaration.Identifier.ValueText == type).Members;
            var body = method == ".ctor" ? members.OfType<ConstructorDeclarationSyntax>().Single().Body :
                members.OfType<MethodDeclarationSyntax>().Single(item => item.Identifier.ValueText == method).Body;
            if (body is null) throw new InvalidOperationException("Expected a method body.");
            root = root.ReplaceNode(body, observe(body));
        }
    }

    private static BlockSyntax Enter(BlockSyntax body, string observation, string arguments = "") =>
        body.WithStatements(body.Statements.Insert(0, ParseStatement($"ReceiverObservations.{observation}?.Invoke({arguments});")));

    private static BlockSyntax Before(BlockSyntax body, string method, string observation, string? receiver = null) =>
        body.InsertNodesBefore(CallStatement(body, method, receiver), [ParseStatement(observation)]);

    private static StatementSyntax CallStatement(BlockSyntax body, string method, string? receiver) =>
        body.DescendantNodes().OfType<InvocationExpressionSyntax>().Single(call => call.Expression switch
        {
            IdentifierNameSyntax name => receiver is null && name.Identifier.ValueText == method,
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText == method &&
                (receiver is null || member.Expression is IdentifierNameSyntax target && target.Identifier.ValueText == receiver),
            _ => false
        }).FirstAncestorOrSelf<StatementSyntax>()!;
}
