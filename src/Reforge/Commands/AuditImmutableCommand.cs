using System.CommandLine;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reforge.Commands;

public static class AuditImmutableCommand
{
    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption, Option<int?> limitOption)
    {
        var typesOption = new Option<string>("--types")
        {
            Description = "Comma-separated entity type names that should be append-only",
        };
        typesOption.Required = true;

        var command = new Command("audit-immutable", "Find mutation operations on append-only entities")
        {
            typesOption
        };

        AuditRuleRunner.SetAction(command, solutionOption, formatOption, limitOption,
            parseResult => new Rule(parseResult.GetValue(typesOption)!));

        return command;
    }

    private sealed class Rule(string typesRaw) : IAuditRule
    {
        private readonly HashSet<string> _protectedNames = typesRaw
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);

        public string Command => "audit-immutable";
        public string Subject => typesRaw;
        public string TelemetryArgs => $"types={typesRaw}";
        public bool OnePerLocation => true;

        public void Check(SolutionDocument document, string solutionDir, List<ResultEntry> findings, CancellationToken ct)
        {
            void Report(SyntaxNode node, string description) =>
                findings.Add(AuditRuleRunner.SourceLineFinding(node, solutionDir, description));

            // 1. Check invocations for DbSet<T>.Remove/RemoveRange/Update/ExecuteUpdate/ExecuteDelete
            foreach (var invocation in document.Root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
                    continue;

                var methodName = memberAccess.Name.Identifier.Text;

                // Bulk writes can be called on IQueryable chains, so check the root of the chain.
                ExpressionSyntax receiver;
                if (WriteVocabulary.IsAuditImmutableMutationName(methodName))
                    receiver = memberAccess.Expression;
                else if (WriteVocabulary.IsBulkWrite(methodName))
                    receiver = GetChainRoot(memberAccess);
                else
                    continue;

                var receiverType = document.Model.GetTypeInfo(receiver, ct).Type;
                if (IsProtectedDbSet(receiverType, _protectedNames))
                    Report(invocation, $"{methodName} on append-only type {GetDbSetEntityTypeName(receiverType)}");
            }

            // 2. Check property assignments on protected types
            foreach (var assignment in document.Root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                if (assignment.Left is not MemberAccessExpressionSyntax memberAccess)
                    continue;

                var receiverSymbol = document.Model.GetSymbolInfo(memberAccess.Expression, ct).Symbol;
                ITypeSymbol? receiverType = receiverSymbol switch
                {
                    ILocalSymbol local => local.Type,
                    IParameterSymbol param => param.Type,
                    IFieldSymbol field => field.Type,
                    IPropertySymbol prop => prop.Type,
                    _ => null
                };

                if (receiverType is null || !IsProtectedType(receiverType, _protectedNames))
                    continue;

                // Allow assignments inside object initializers for Add/AddRange/AddAsync
                if (IsInsideAddInitializer(assignment))
                    continue;

                Report(assignment, $"property mutation on append-only type {receiverType.Name}");
            }
        }
    }

    private static bool IsProtectedType(ITypeSymbol type, HashSet<string> protectedNames)
    {
        return protectedNames.Contains(type.Name) || protectedNames.Contains(type.ToDisplayString());
    }

    private static bool IsProtectedDbSet(ITypeSymbol? type, HashSet<string> protectedNames)
    {
        if (type is null)
            return false;

        // Check DbSet<T> — the type itself or its ConstructedFrom
        if (type is INamedTypeSymbol named && named.Name == "DbSet" && named.TypeArguments.Length == 1)
        {
            return IsProtectedType(named.TypeArguments[0], protectedNames);
        }

        return false;
    }

    private static string GetDbSetEntityTypeName(ITypeSymbol? type)
    {
        if (type is INamedTypeSymbol named && named.Name == "DbSet" && named.TypeArguments.Length == 1)
            return named.TypeArguments[0].Name;
        return "?";
    }

    /// <summary>
    /// Walks a member access chain to find the root expression (e.g., _dbContext.AuditLogs from _dbContext.AuditLogs.Where(...).ExecuteDelete()).
    /// </summary>
    private static ExpressionSyntax GetChainRoot(MemberAccessExpressionSyntax memberAccess)
    {
        var current = memberAccess.Expression;
        while (current is InvocationExpressionSyntax inv && inv.Expression is MemberAccessExpressionSyntax inner)
        {
            current = inner.Expression;
        }
        return current;
    }

    private static bool IsInsideAddInitializer(SyntaxNode node)
    {
        var current = node.Parent;
        while (current is not null)
        {
            if (current is InitializerExpressionSyntax && current.Parent is ObjectCreationExpressionSyntax)
            {
                // Walk up to find if this object creation is an argument to Add/AddRange/AddAsync
                var creation = current.Parent;
                var maybeArgument = creation?.Parent;

                // Could be directly in an argument list
                if (maybeArgument is ArgumentSyntax arg && arg.Parent is ArgumentListSyntax argList
                    && argList.Parent is InvocationExpressionSyntax inv)
                {
                    var name = GetMethodNameFromInvocation(inv);
                    if (WriteVocabulary.IsAuditImmutableInsertName(name))
                        return true;
                }

                // Could be directly the argument to a single-arg method: _dbContext.AuditLogs.Add(new AuditLog { ... })
                if (maybeArgument is ArgumentListSyntax argList2
                    && argList2.Parent is InvocationExpressionSyntax inv2)
                {
                    var name = GetMethodNameFromInvocation(inv2);
                    if (WriteVocabulary.IsAuditImmutableInsertName(name))
                        return true;
                }
            }

            // Also check: the object creation itself is the expression passed to Add
            // e.g., _dbContext.AuditLogs.Add(new AuditLog { Action = action })
            if (current is ObjectCreationExpressionSyntax objCreation)
            {
                var parent = objCreation.Parent;
                if (parent is ArgumentSyntax argSyntax
                    && argSyntax.Parent is ArgumentListSyntax argListSyntax
                    && argListSyntax.Parent is InvocationExpressionSyntax invSyntax)
                {
                    var name = GetMethodNameFromInvocation(invSyntax);
                    if (WriteVocabulary.IsAuditImmutableInsertName(name))
                        return true;
                }
            }

            current = current.Parent;
        }
        return false;
    }

    private static string GetMethodNameFromInvocation(InvocationExpressionSyntax invocation)
    {
        return invocation.Expression switch
        {
            MemberAccessExpressionSyntax ma => ma.Name.Identifier.Text,
            IdentifierNameSyntax id => id.Identifier.Text,
            _ => ""
        };
    }
}
