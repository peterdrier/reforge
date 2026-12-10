using System.CommandLine;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reforge.Commands;

public static class AuditEfCommand
{
    private static readonly HashSet<string> LinqPredicateMethods = new(StringComparer.Ordinal)
    {
        "Where", "FirstOrDefault", "First", "Single", "SingleOrDefault",
        "Any", "Count", "LongCount", "All", "Last", "LastOrDefault"
    };

    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption, Option<int?> limitOption)
    {
        var command = new Command("audit-ef", "Detect EF Core LINQ patterns that fail at runtime");

        AuditRuleRunner.SetAction(command, solutionOption, formatOption, limitOption, _ => new Rule());

        return command;
    }

    private sealed class Rule : IAuditRule
    {
        public string Command => "audit-ef";
        public string Subject => "EF Core patterns";
        public string TelemetryArgs => "(all)";
        public bool OnePerLocation => true;

        public void Check(SolutionDocument document, string solutionDir, List<ResultEntry> findings, CancellationToken ct)
        {
            void Report(SyntaxNode node, string description) =>
                findings.Add(AuditRuleRunner.SourceLineFinding(node, solutionDir, description));

            foreach (var invocation in document.Root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
                    continue;

                var methodName = memberAccess.Name switch
                {
                    GenericNameSyntax generic => generic.Identifier.Text,
                    SimpleNameSyntax simple => simple.Identifier.Text,
                    _ => null
                };

                if (methodName is null)
                    continue;

                // 1. HasDefaultValue with CLR defaults (sentinel trap)
                if (methodName == "HasDefaultValue" && invocation.ArgumentList.Arguments.Count == 1)
                {
                    var arg = invocation.ArgumentList.Arguments[0].Expression;
                    if (IsCLRDefault(arg))
                    {
                        var valueText = arg.ToString();
                        Report(invocation,
                            $"HasDefaultValue({valueText}) uses CLR default -- EF won't send this value to DB");
                    }
                }

                // 2. HasConversion<string>() detection
                if (methodName == "HasConversion" && memberAccess.Name is GenericNameSyntax genericName)
                {
                    if (genericName.TypeArgumentList.Arguments.Count == 1)
                    {
                        var typeArg = genericName.TypeArgumentList.Arguments[0].ToString();
                        if (typeArg == "string")
                        {
                            Report(invocation,
                                "HasConversion<string>() -- comparison operators won't translate to SQL");
                        }
                    }
                }

                // 3. String interpolation in LINQ predicates
                if (LinqPredicateMethods.Contains(methodName))
                {
                    foreach (var arg in invocation.ArgumentList.Arguments)
                    {
                        LambdaExpressionSyntax? lambda = arg.Expression as SimpleLambdaExpressionSyntax;
                        lambda ??= arg.Expression as ParenthesizedLambdaExpressionSyntax;

                        if (lambda is not null)
                        {
                            var hasInterpolation = lambda.DescendantNodes()
                                .OfType<InterpolatedStringExpressionSyntax>()
                                .Any();
                            if (hasInterpolation)
                            {
                                Report(invocation,
                                    "string interpolation in LINQ predicate -- risk of client evaluation");
                            }
                        }
                    }
                }
            }
        }
    }

    private static bool IsCLRDefault(ExpressionSyntax expression)
    {
        if (expression is LiteralExpressionSyntax literal)
        {
            return literal.Kind() switch
            {
                SyntaxKind.FalseLiteralExpression => true,
                SyntaxKind.NumericLiteralExpression => IsZeroLiteral(literal),
                SyntaxKind.StringLiteralExpression => literal.Token.ValueText == "",
                _ => false
            };
        }

        // Handle default(T) or default expressions
        if (expression is DefaultExpressionSyntax or LiteralExpressionSyntax { RawKind: (int)SyntaxKind.DefaultLiteralExpression })
            return true;

        return false;
    }

    private static bool IsZeroLiteral(LiteralExpressionSyntax literal)
    {
        var text = literal.Token.ValueText;
        // Handle 0, 0.0, 0m, 0L, etc.
        return text == "0";
    }
}
