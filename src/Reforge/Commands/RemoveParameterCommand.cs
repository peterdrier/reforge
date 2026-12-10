using System.CommandLine;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;

namespace Reforge.Commands;

/// <summary>
/// <c>remove-parameter</c> — removes an unused parameter from a method, from every interface member
/// it implements, base it overrides and override of it, and the matching argument from every call.
/// </summary>
/// <remarks>
/// Mechanical only: a parameter any of those bodies still reads is refused, as is a method used
/// where its arguments cannot be rewritten (a method group, or a call the compiler makes
/// implicitly). Arguments are matched by name when named and by position otherwise, so named,
/// reordered and omitted optional arguments all come out right.
/// </remarks>
public static class RemoveParameterCommand
{
    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption)
    {
        var methodArg = new Argument<string>("method") { Description = "The method, e.g. UserService.CreateAsync" };
        var parameterArg = new Argument<string>("parameter") { Description = "The name of the parameter to remove" };
        var applyOption = TransformRunner.ApplyOption();
        var command = new Command("remove-parameter",
            "Remove an unused parameter from a method, its interface/base/override declarations and every call. Prints the diff; --apply writes it once it compiles.")
        {
            methodArg, parameterArg, applyOption
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var query = parseResult.GetValue(methodArg)!;
            var parameter = parseResult.GetValue(parameterArg)!;
            return await TransformRunner.RunAsync("remove-parameter", parseResult.GetValue(solutionOption), $"{query} {parameter}",
                parseResult.GetValue(formatOption), parseResult.GetValue(applyOption),
                (solution, token) => PlanAsync(solution, query, parameter, token), ct);
        });

        return command;
    }

    internal static Task<TransformResult> PlanAsync(Solution solution, string query, string parameterName, CancellationToken ct) =>
        TransformRunner.ResolveThenAsync(solution, query,
            symbol => RemoveAsync(solution, symbol, parameterName, ct),
            // Of several overloads, the one with this parameter.
            s => s is IMethodSymbol m && m.Parameters.Any(p => p.Name == parameterName));

    private static async Task<TransformResult> RemoveAsync(Solution solution, ISymbol symbol, string parameterName, CancellationToken ct)
    {
        if (symbol is not IMethodSymbol { MethodKind: MethodKind.Ordinary } method)
            return new TransformRefusal($"'{symbol.ToDisplayString()}' is not an ordinary method.");
        var name = method.ToDisplayString();
        var parameter = method.Parameters.FirstOrDefault(p => p.Name == parameterName);
        if (parameter is null)
            return new TransformRefusal(method.Parameters.Length == 0
                ? $"'{name}' has no parameters."
                : $"'{name}' has no parameter '{parameterName}'. Its parameters: {string.Join(", ", method.Parameters.Select(p => p.Name))}.");
        if (method.IsExtensionMethod && parameter.Ordinal == 0)
            return new TransformRefusal($"'{parameterName}' is the receiver of extension method '{name}'; removing it changes what the method extends.");

        var (related, outside) = await RelatedAsync(solution, method, ct);
        if (outside is not null)
            return new TransformRefusal($"Cannot remove '{parameterName}': '{name}' is tied to {outside.ToDisplayString()}, which is declared outside this solution.");

        foreach (var relatedMethod in related)
            if (RenameCommand.RazorViewBlocker(solution, relatedMethod, $"remove '{parameterName}' from") is { } viewBlocker)
                return new TransformRefusal(viewBlocker);

        var ordinal = parameter.Ordinal;
        var declarations = new List<(Document Document, TextSpan Span)>();
        foreach (var m in related)
            foreach (var reference in m.DeclaringSyntaxReferences)
                if (await reference.GetSyntaxAsync(ct) is BaseMethodDeclarationSyntax node && solution.GetDocument(node.SyntaxTree) is { } document)
                    declarations.Add((document, node.Span));
        declarations = declarations.DistinctBy(d => (d.Document.Id, d.Span)).ToList();

        var uses = new List<string>();
        foreach (var (document, span) in declarations)
            uses.AddRange(await UsesAsync(document, span, ordinal, ct));
        if (uses.Count > 0)
            return new TransformRefusal($"Cannot remove '{parameterName}': it is still used at {string.Join(", ", uses)}. Remove those uses first.");

        var (calls, unrewritable, sideEffects) = await CallsAsync(solution, related, parameter, ct);
        if (unrewritable.Count > 0)
            return new TransformRefusal(
                $"Cannot remove '{parameterName}': '{method.Name}' is used where its arguments cannot be rewritten (method group or implicit call) at {string.Join(", ", unrewritable)}.");
        if (sideEffects.Count > 0)
            return new TransformRefusal(
                $"Cannot remove '{parameterName}': call-site argument(s) may have side effects and cannot be safely discarded at {string.Join(", ", sideEffects)}.");

        // Nodes are found again by span in one root per document: a recoverable tree can hand out
        // a fresh root, so nodes from separate lookups are not the same instances.
        var targetAnnotation = new SyntaxAnnotation("reforge-remove-param-target");
        var callAnnotation = new SyntaxAnnotation("reforge-remove-param-call");
        var after = solution;
        var touchedDocs = declarations.Select(d => d.Document.Id).Concat(calls.Select(c => c.Document)).Distinct().ToList();
        foreach (var documentId in touchedDocs)
        {
            var declared = declarations.Where(d => d.Document.Id == documentId).Select(d => d.Span).ToHashSet();
            var removals = calls.Where(c => c.Document == documentId).ToDictionary(c => c.Arguments, c => c.Remove);
            var root = (await solution.GetDocument(documentId)!.GetSyntaxRootAsync(ct))!;
            var nodes = root.DescendantNodes().Where(n => n switch
            {
                BaseMethodDeclarationSyntax => declared.Contains(n.Span),
                ArgumentListSyntax => removals.ContainsKey(n.Span),
                _ => false
            });
            after = after.WithDocumentSyntaxRoot(documentId, root.ReplaceNodes(nodes, (original, current) => current switch
            {
                BaseMethodDeclarationSyntax declaration => WithoutParameter(declaration, ordinal).WithAdditionalAnnotations(targetAnnotation),
                ArgumentListSyntax arguments => arguments.WithArguments(Without(arguments.Arguments, removals[original.Span])).WithAdditionalAnnotations(callAnnotation),
                _ => current
            }));
        }

        if (calls.Count > 0)
        {
            var rebound = await VerifyCallBindingsAsync(after, declarations.Select(d => d.Document.Id).Distinct(),
                calls.Select(c => c.Document).Distinct(), targetAnnotation, callAnnotation, ct);
            if (rebound is not null)
                return new TransformRefusal($"Cannot remove '{parameterName}': {rebound}");
        }

        return new TransformPlan(after);
    }

    /// <summary>
    /// Rebinds every rewritten call in <paramref name="after"/> and verifies it still targets one of
    /// the transformed declarations rather than silently resolving to a different overload.
    /// </summary>
    private static async Task<string?> VerifyCallBindingsAsync(
        Solution after,
        IEnumerable<DocumentId> declarationDocs,
        IEnumerable<DocumentId> callDocs,
        SyntaxAnnotation targetAnnotation,
        SyntaxAnnotation callAnnotation,
        CancellationToken ct)
    {
        var expectedTargets = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        foreach (var docId in declarationDocs)
        {
            var doc = after.GetDocument(docId);
            if (doc is null) continue;
            var root = await doc.GetSyntaxRootAsync(ct);
            var model = await doc.GetSemanticModelAsync(ct);
            if (root is null || model is null) continue;
            foreach (var decl in root.GetAnnotatedNodes(targetAnnotation).OfType<BaseMethodDeclarationSyntax>())
                if (model.GetDeclaredSymbol(decl, ct) is IMethodSymbol m)
                    expectedTargets.Add(m.OriginalDefinition);
        }

        if (expectedTargets.Count == 0) return null;

        foreach (var docId in callDocs)
        {
            var doc = after.GetDocument(docId);
            if (doc is null) continue;
            var root = await doc.GetSyntaxRootAsync(ct);
            var model = await doc.GetSemanticModelAsync(ct);
            if (root is null || model is null) continue;
            foreach (var argList in root.GetAnnotatedNodes(callAnnotation).OfType<ArgumentListSyntax>())
            {
                if (argList.Parent is not InvocationExpressionSyntax invocation) continue;
                var bound = model.GetSymbolInfo(invocation, ct).Symbol as IMethodSymbol;
                if (bound is not null && !expectedTargets.Contains((bound.ReducedFrom ?? bound).OriginalDefinition))
                {
                    var where = $"{Path.GetFileName(doc.FilePath)}:{invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";
                    return $"rewritten call at {where} would silently bind to '{bound.ToDisplayString()}' instead of the transformed method.";
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The method plus everything whose signature must change with it: interface members it
    /// implements, members it overrides, and their implementations and overrides, transitively.
    /// The second value is the first of those declared outside the solution, if any.
    /// </summary>
    private static async Task<(List<IMethodSymbol> Related, IMethodSymbol? Outside)> RelatedAsync(
        Solution solution, IMethodSymbol method, CancellationToken ct)
    {
        var related = new List<IMethodSymbol>();
        var seen = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var pending = new Stack<IMethodSymbol>([method.OriginalDefinition]);
        while (pending.Count > 0)
        {
            var m = pending.Pop();
            if (!seen.Add(m)) continue;
            if (!m.Locations.Any(l => l.IsInSource)) return ([], m);
            related.Add(m);

            if (m.OverriddenMethod is { } overridden) pending.Push(overridden.OriginalDefinition);
            if (m.PartialImplementationPart is { } implementation) pending.Push(implementation);
            if (m.PartialDefinitionPart is { } definition) pending.Push(definition);
            foreach (var next in await SymbolFinder.FindImplementedInterfaceMembersAsync(m, solution, cancellationToken: ct))
                if (next is IMethodSymbol im) pending.Push(im.OriginalDefinition);
            foreach (var next in await SymbolFinder.FindOverridesAsync(m, solution, cancellationToken: ct))
                if (next is IMethodSymbol om) pending.Push(om.OriginalDefinition);
            if (m.ContainingType.TypeKind == TypeKind.Interface || m.IsAbstract || m.IsVirtual)
                foreach (var next in await SymbolFinder.FindImplementationsAsync(m, solution, cancellationToken: ct))
                    if (next is IMethodSymbol om) pending.Push(om.OriginalDefinition);
        }
        return (related, null);
    }

    /// <summary>Where a declaration's body, attributes or default values read the parameter.</summary>
    private static async Task<List<string>> UsesAsync(Document document, TextSpan span, int ordinal, CancellationToken ct)
    {
        var model = await document.GetSemanticModelAsync(ct);
        var node = (await document.GetSyntaxRootAsync(ct))?.DescendantNodes(span)
            .OfType<BaseMethodDeclarationSyntax>().FirstOrDefault(n => n.Span == span);
        if (model is null || node is null || ordinal >= node.ParameterList.Parameters.Count) return [];
        var declared = node.ParameterList.Parameters[ordinal];
        var parameter = model.GetDeclaredSymbol(declared, ct);

        return node.DescendantNodes()
            .OfType<IdentifierNameSyntax>()
            // `name:` in a recursive call is the argument being removed, not a read.
            .Where(id => id.Parent is not NameColonSyntax && !declared.Span.Contains(id.Span))
            .Where(id => SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id, ct).Symbol, parameter))
            .Select(id => $"{Path.GetFileName(document.FilePath)}:{id.GetLocation().GetLineSpan().StartLinePosition.Line + 1}")
            .Distinct()
            .ToList();
    }

    private sealed record Call(DocumentId Document, TextSpan Arguments, HashSet<int> Remove);

    /// <summary>
    /// Every invocation of a related method with the indices of the arguments bound to the
    /// parameter, and the references that are not invocations (nameof and doc crefs aside).
    /// </summary>
    private static async Task<(List<Call> Calls, List<string> Unrewritable, List<string> SideEffects)> CallsAsync(
        Solution solution, List<IMethodSymbol> related, IParameterSymbol parameter, CancellationToken ct)
    {
        var calls = new List<Call>();
        var unrewritable = new List<string>();
        var sideEffects = new List<string>();
        var seen = new HashSet<(DocumentId, TextSpan)>();

        foreach (var method in related)
            foreach (var referenced in await SymbolFinder.FindReferencesAsync(method, solution, ct))
                foreach (var reference in referenced.Locations)
                {
                    if (!seen.Add((reference.Document.Id, reference.Location.SourceSpan))) continue;
                    var where = $"{Path.GetFileName(reference.Document.FilePath)}:{reference.Location.GetLineSpan().StartLinePosition.Line + 1}";
                    if (reference.IsImplicit)
                    {
                        unrewritable.Add(where);
                        continue;
                    }

                    var root = await reference.Document.GetSyntaxRootAsync(ct);
                    var name = root!.FindToken(reference.Location.SourceSpan.Start).Parent;
                    if (name is null || name.AncestorsAndSelf().Any(n => n is CrefSyntax)) continue;

                    if (InvocationOf(name) is not { } invocation)
                    {
                        if (!InsideNameof(name)) unrewritable.Add(where);
                        continue;
                    }

                    var model = await reference.Document.GetSemanticModelAsync(ct);
                    var called = model?.GetSymbolInfo(invocation, ct) is { } info
                        ? info.Symbol as IMethodSymbol ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault()
                        : null;
                    var remove = BoundArguments(invocation.ArgumentList, called, parameter);
                    if (remove.Count > 0)
                    {
                        foreach (var index in remove)
                        {
                            var expr = invocation.ArgumentList.Arguments[index].Expression;
                            if (!IsSafeToDiscard(expr, model, ct))
                                sideEffects.Add($"{where} ({expr})");
                        }
                        calls.Add(new Call(reference.Document.Id, invocation.ArgumentList.Span, remove));
                    }
                }

        return (calls, unrewritable, sideEffects);
    }

    /// <summary>
    /// Whether discarding <paramref name="expression"/> is guaranteed not to drop observable side
    /// effects or exceptions: compile-time constants, defaults, typeof/sizeof/this/base, locals,
    /// parameters, and direct/this-qualified field reads.
    /// </summary>
    private static bool IsSafeToDiscard(ExpressionSyntax expression, SemanticModel? model, CancellationToken ct)
    {
        while (expression is ParenthesizedExpressionSyntax p) expression = p.Expression;
        if (expression is LiteralExpressionSyntax or DefaultExpressionSyntax or TypeOfExpressionSyntax
            or SizeOfExpressionSyntax or ThisExpressionSyntax or BaseExpressionSyntax)
            return true;
        if (model is null) return false;
        if (model.GetConstantValue(expression, ct).HasValue) return true;
        if (expression is IdentifierNameSyntax id)
            return model.GetSymbolInfo(id, ct).Symbol is ILocalSymbol or IParameterSymbol or IFieldSymbol;
        if (expression is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax or BaseExpressionSyntax } ma)
            return model.GetSymbolInfo(ma, ct).Symbol is IFieldSymbol;
        return false;
    }

    /// <summary>The invocation whose callee <paramref name="name"/> is: <c>M()</c>, <c>x.M()</c>, <c>x?.M()</c>, <c>M&lt;T&gt;()</c>.</summary>
    private static InvocationExpressionSyntax? InvocationOf(SyntaxNode name)
    {
        var callee = name;
        if (callee.Parent is MemberAccessExpressionSyntax access && access.Name == callee) callee = access;
        else if (callee.Parent is MemberBindingExpressionSyntax binding && binding.Name == callee) callee = binding;
        return callee.Parent is InvocationExpressionSyntax invocation && invocation.Expression == callee ? invocation : null;
    }

    private static bool InsideNameof(SyntaxNode node) =>
        node.Ancestors().OfType<InvocationExpressionSyntax>()
            .Any(i => i.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" });

    /// <summary>
    /// The indices of the arguments bound to the parameter: the one named for it, else the one in
    /// its position — every one from there on for a <c>params</c> parameter. Named by the callee's
    /// own parameter name, since an implementation may rename it.
    /// </summary>
    private static HashSet<int> BoundArguments(ArgumentListSyntax list, IMethodSymbol? called, IParameterSymbol parameter)
    {
        var full = called?.ReducedFrom ?? called;
        var name = full is not null && parameter.Ordinal < full.Parameters.Length ? full.Parameters[parameter.Ordinal].Name : parameter.Name;
        var position = parameter.Ordinal - (called?.ReducedFrom is not null ? 1 : 0);

        var remove = new HashSet<int>();
        for (int i = 0; i < list.Arguments.Count; i++)
        {
            var argument = list.Arguments[i];
            if (argument.NameColon is { } named
                    ? named.Name.Identifier.ValueText == name
                    : i == position || (parameter.IsParams && i > position))
                remove.Add(i);
        }
        return remove;
    }

    private static SeparatedSyntaxList<T> Without<T>(SeparatedSyntaxList<T> list, HashSet<int> indices) where T : SyntaxNode
    {
        foreach (var index in indices.OrderDescending())
            list = list.RemoveAt(index);
        return list;
    }

    private static BaseMethodDeclarationSyntax WithoutParameter(BaseMethodDeclarationSyntax declaration, int ordinal)
    {
        var parameter = declaration.ParameterList.Parameters[ordinal];
        var result = declaration.WithParameterList(declaration.ParameterList.WithParameters(
            Without(declaration.ParameterList.Parameters, [ordinal])));
        return WithoutParamDoc(result, parameter.Identifier.ValueText);
    }

    /// <summary>
    /// Drops the <c>&lt;param name="…"&gt;</c> element for a removed parameter, with the
    /// line break and <c>///</c> that introduced it.
    /// </summary>
    private static BaseMethodDeclarationSyntax WithoutParamDoc(BaseMethodDeclarationSyntax declaration, string name)
    {
        foreach (var trivia in declaration.GetLeadingTrivia())
        {
            if (trivia.GetStructure() is not DocumentationCommentTriviaSyntax doc) continue;
            var content = doc.Content;
            for (int i = 0; i < content.Count; i++)
            {
                if (content[i] is not XmlElementSyntax { StartTag: { Name.LocalName.ValueText: "param" } start }
                    || !start.Attributes.OfType<XmlNameAttributeSyntax>().Any(a => a.Identifier.Identifier.ValueText == name))
                    continue;

                var drop = new List<int> { i };
                if (i > 1 && IsBlank(content[i - 1])) drop.Add(i - 1);
                else if (i + 1 < content.Count - 1 && IsBlank(content[i + 1])) drop.Add(i + 1);
                var kept = content.Where((_, index) => !drop.Contains(index));
                return declaration.ReplaceTrivia(trivia, SyntaxFactory.Trivia(doc.WithContent(SyntaxFactory.List(kept))));
            }
        }
        return declaration;

        static bool IsBlank(XmlNodeSyntax node) =>
            node is XmlTextSyntax text && text.TextTokens.All(t => string.IsNullOrWhiteSpace(t.Text));
    }
}
