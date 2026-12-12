using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Reforge.Commands;

/// <summary>Call targets selected by the compiler for C# constructs without explicit call sites.</summary>
internal sealed class NarrowInterfaceImplicitBindings(SemanticModel model, CancellationToken ct)
{
    private readonly Dictionary<TextSpan, Dictionary<TextSpan, IMethodSymbol>> _disposeTargetsByBody = [];

    internal static bool IsSite(SyntaxNode node) =>
        node is QueryClauseSyntax or SelectOrGroupClauseSyntax or OrderingSyntax or CommonForEachStatementSyntax
            or AwaitExpressionSyntax or UsingStatementSyntax
            or AssignmentExpressionSyntax { Left: DeclarationExpressionSyntax or TupleExpressionSyntax }
            or PositionalPatternClauseSyntax
            || node is LocalDeclarationStatementSyntax local && local.UsingKeyword.IsKind(SyntaxKind.UsingKeyword)
            || node is ExpressionSyntax && node.Parent?.IsKind(SyntaxKind.CollectionInitializerExpression) == true;

    internal IEnumerable<ISymbol?> Targets(SyntaxNode node) => node switch
    {
        QueryClauseSyntax query => QueryTargets(model.GetQueryClauseInfo(query, ct)),
        SelectOrGroupClauseSyntax or OrderingSyntax or PositionalPatternClauseSyntax => [model.GetSymbolInfo(node, ct).Symbol],
        ForEachVariableStatementSyntax loop => EnumerationTargets(model.GetForEachStatementInfo(loop))
            .Concat(DeconstructionTargets(model.GetDeconstructionInfo(loop))),
        CommonForEachStatementSyntax loop => EnumerationTargets(model.GetForEachStatementInfo(loop)),
        AwaitExpressionSyntax expression => AwaitTargets(model.GetAwaitExpressionInfo(expression)),
        UsingStatementSyntax { AwaitKeyword.RawKind: (int)SyntaxKind.AwaitKeyword } statement =>
            DisposalTargets(node).Concat(AwaitTargets(model.GetAwaitExpressionInfo(statement))),
        LocalDeclarationStatementSyntax { AwaitKeyword.RawKind: (int)SyntaxKind.AwaitKeyword } declaration =>
            DisposalTargets(node).Concat(AwaitTargets(model.GetAwaitExpressionInfo(declaration))),
        UsingStatementSyntax or LocalDeclarationStatementSyntax => DisposalTargets(node),
        AssignmentExpressionSyntax assignment when IsDeconstruction(assignment) =>
            DeconstructionTargets(model.GetDeconstructionInfo(assignment)).Concat(CollectionInitializerTargets(assignment)),
        ExpressionSyntax expression => CollectionInitializerTargets(expression),
        _ => []
    };

    private static bool IsDeconstruction(AssignmentExpressionSyntax assignment) =>
        assignment.Left is DeclarationExpressionSyntax or TupleExpressionSyntax;

    private IEnumerable<ISymbol?> CollectionInitializerTargets(ExpressionSyntax expression) =>
        expression.Parent?.IsKind(SyntaxKind.CollectionInitializerExpression) == true
            ? [model.GetCollectionInitializerSymbolInfo(expression, ct).Symbol]
            : [];

    private static IEnumerable<ISymbol?> QueryTargets(QueryClauseInfo info) =>
        [info.CastInfo.Symbol, info.OperationInfo.Symbol];

    private static IEnumerable<ISymbol?> AwaitTargets(AwaitExpressionInfo info) =>
        [info.GetAwaiterMethod, info.IsCompletedProperty, info.GetResultMethod, info.RuntimeAwaitMethod];

    private static IEnumerable<ISymbol?> EnumerationTargets(ForEachStatementInfo info)
    {
        yield return info.GetEnumeratorMethod;
        yield return info.MoveNextMethod;
        yield return info.CurrentProperty;
        yield return info.DisposeMethod;
        yield return info.CurrentConversion.MethodSymbol;
        yield return info.ElementConversion.MethodSymbol;
        foreach (var target in AwaitTargets(info.MoveNextAwaitableInfo)) yield return target;
        foreach (var target in AwaitTargets(info.DisposeAwaitableInfo)) yield return target;
    }

    private static IEnumerable<ISymbol?> DeconstructionTargets(DeconstructionInfo info)
    {
        yield return info.Method;
        yield return info.Conversion?.MethodSymbol;
        if (!info.Nested.IsDefaultOrEmpty)
            foreach (var nested in info.Nested)
                foreach (var target in DeconstructionTargets(nested))
                    yield return target;
    }

    internal IEnumerable<string?> DisposalTypes(SyntaxNode node) =>
        DisposalResources(node).Select(resource => ResourceType(resource) is { } type ? TransformBindings.Key(type) : null);

    internal bool HasUnverifiedDisposal(SyntaxNode node) =>
        DisposalResources(node).Any(resource => DisposeTarget(node, resource) is null && ResourceType(resource) is not null);

    private IEnumerable<ISymbol?> DisposalTargets(SyntaxNode node) =>
        DisposalResources(node).Select(resource => DisposeTarget(node, resource));

    private ITypeSymbol? ResourceType(SyntaxNode resource) => resource switch
    {
        VariableDeclaratorSyntax variable => (model.GetDeclaredSymbol(variable, ct) as ILocalSymbol)?.Type,
        ExpressionSyntax expression => model.GetTypeInfo(expression, ct).Type,
        _ => null
    };

    private static IEnumerable<SyntaxNode> DisposalResources(SyntaxNode node)
    {
        if (node is UsingStatementSyntax { Expression: { } expression })
        {
            while (expression is ParenthesizedExpressionSyntax parenthesized)
                expression = parenthesized.Expression;
            yield return expression;
        }

        var declaration = node switch
        {
            UsingStatementSyntax statement => statement.Declaration,
            LocalDeclarationStatementSyntax { UsingKeyword.RawKind: (int)SyntaxKind.UsingKeyword } local => local.Declaration,
            _ => null
        };
        if (declaration is not null)
            foreach (var variable in declaration.Variables)
                yield return variable;
    }

    private IMethodSymbol? DisposeTarget(SyntaxNode site, SyntaxNode resource)
    {
        if (model.GetOperation(site, ct) is not { } body) return null;
        while (body.Parent is { } parent) body = parent;
        if (!_disposeTargetsByBody.TryGetValue(body.Syntax.Span, out var targets))
        {
            targets = [];
            _disposeTargetsByBody.Add(body.Syntax.Span, targets);
            if (ControlFlowGraph.Create(body.Syntax, model, ct) is { } graph)
                AddDisposeTargets(graph, targets);
        }
        return targets.GetValueOrDefault(resource.Span);
    }

    // The operation tree omits the disposal invocation. The control-flow graph includes it
    // in the generated finally block, associated with the resource's syntax.
    private void AddDisposeTargets(ControlFlowGraph graph, Dictionary<TextSpan, IMethodSymbol> targets)
    {
        foreach (var block in graph.Blocks)
        {
            foreach (var operation in block.Operations)
                Visit(operation);
            if (block.BranchValue is { } branch)
                Visit(branch);
        }
        foreach (var local in graph.LocalFunctions)
            AddDisposeTargets(graph.GetLocalFunctionControlFlowGraph(local, ct), targets);

        void Visit(IOperation root)
        {
            foreach (var operation in root.DescendantsAndSelf())
            {
                if (operation is IInvocationOperation { IsImplicit: true, TargetMethod.Name: "Dispose" or "DisposeAsync" } invocation)
                    targets.TryAdd(invocation.Syntax.Span, invocation.TargetMethod);
                else if (operation is IFlowAnonymousFunctionOperation anonymous)
                    AddDisposeTargets(graph.GetAnonymousFunctionControlFlowGraph(anonymous, ct), targets);
            }
        }
    }
}
