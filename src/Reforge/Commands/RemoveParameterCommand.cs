using System.CommandLine;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;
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
            if (TransformRunner.RazorViewBlocker(solution, relatedMethod, $"remove '{parameterName}' from") is { } viewBlocker)
                return new TransformRefusal(viewBlocker);
        if (await TransformRunner.DynamicCallBlockerAsync(solution, related, $"remove '{parameterName}' from '{name}'", ct) is { } dynamicBlocker)
            return new TransformRefusal(dynamicBlocker);

        var ordinal = parameter.Ordinal;
        var declarations = await DeclarationsAsync(solution, related, ct);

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

        var siblingCalls = await CompetingOverloadCallsAsync(solution, related, ct);

        var targetAnnotation = new SyntaxAnnotation("reforge-remove-param-target");
        var after = await RewriteAsync(solution, declarations, calls, siblingCalls, ordinal, targetAnnotation, ct);

        if (calls.Count > 0 || siblingCalls.Count > 0)
        {
            var rebound = await VerifyCallBindingsAsync(after, declarations.Select(d => d.Document.Id).Distinct(),
                calls, siblingCalls, targetAnnotation, ct);
            if (rebound is not null)
                return new TransformRefusal($"Cannot remove '{parameterName}': {rebound}");
        }

        return new TransformPlan(after);
    }

    /// <summary>Every source declaration of the related methods, once each.</summary>
    private static async Task<List<(Document Document, TextSpan Span)>> DeclarationsAsync(
        Solution solution, List<IMethodSymbol> related, CancellationToken ct)
    {
        var declarations = new List<(Document Document, TextSpan Span)>();
        foreach (var m in related)
            foreach (var reference in m.DeclaringSyntaxReferences)
                if (await reference.GetSyntaxAsync(ct) is BaseMethodDeclarationSyntax node && solution.GetDocument(node.SyntaxTree) is { } document)
                    declarations.Add((document, node.Span));
        return declarations.DistinctBy(d => (d.Document.Id, d.Span)).ToList();
    }

    /// <summary>Drops the parameter and its arguments, annotating each edit for <see cref="VerifyCallBindingsAsync"/>.</summary>
    private static async Task<Solution> RewriteAsync(Solution solution, List<(Document Document, TextSpan Span)> declarations,
        List<Call> calls, List<SiblingCall> siblingCalls, int ordinal, SyntaxAnnotation targetAnnotation, CancellationToken ct)
    {
        // Nodes are found again by span in one root per document: a recoverable tree can hand out
        // a fresh root, so nodes from separate lookups are not the same instances.
        var after = solution;
        var callsByDoc = calls.Select((c, i) => (Call: c, Index: i)).ToLookup(x => x.Call.Document);
        var siblingsByDoc = siblingCalls.ToLookup(s => s.Document);
        var touchedDocs = declarations.Select(d => d.Document.Id)
            .Concat(calls.Select(c => c.Document))
            .Concat(siblingCalls.Select(s => s.Document))
            .Distinct()
            .ToList();
        foreach (var documentId in touchedDocs)
        {
            var declared = declarations.Where(d => d.Document.Id == documentId).Select(d => d.Span).ToHashSet();
            var removals = callsByDoc[documentId].ToDictionary(x => x.Call.Arguments, x => (x.Call.Remove, x.Index));
            var siblingSpans = siblingsByDoc[documentId].Select(s => s.InvocationSpan).ToHashSet();
            var root = (await solution.GetDocument(documentId)!.GetSyntaxRootAsync(ct))!;
            var nodes = root.DescendantNodes().Where(n => n switch
            {
                BaseMethodDeclarationSyntax => declared.Contains(n.Span),
                ArgumentListSyntax => removals.ContainsKey(n.Span),
                InvocationExpressionSyntax => siblingSpans.Contains(n.Span),
                _ => false
            });
            after = after.WithDocumentSyntaxRoot(documentId, root.ReplaceNodes(nodes, (original, current) => current switch
            {
                BaseMethodDeclarationSyntax declaration => WithoutParameter(declaration, ordinal).WithAdditionalAnnotations(targetAnnotation),
                ArgumentListSyntax arguments => arguments.WithArguments(Without(arguments.Arguments, removals[original.Span].Remove))
                    .WithAdditionalAnnotations(new SyntaxAnnotation("reforge-remove-param-call", removals[original.Span].Index.ToString())),
                InvocationExpressionSyntax invocation => invocation.WithAdditionalAnnotations(new SyntaxAnnotation("reforge-remove-param-sibling")),
                _ => current
            }));
        }
        return after;
    }

    /// <summary>
    /// Rebinds every rewritten call and every existing call to a competing overload in
    /// <paramref name="after"/> and verifies that rewritten calls keep their target and inferred
    /// type arguments, and that competing-overload calls are not redirected to the transformed method.
    /// </summary>
    private static async Task<string?> VerifyCallBindingsAsync(
        Solution after,
        IEnumerable<DocumentId> declarationDocs,
        List<Call> calls,
        List<SiblingCall> siblingCalls,
        SyntaxAnnotation targetAnnotation,
        CancellationToken ct)
    {
        var expectedTargets = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        foreach (var docId in declarationDocs)
            expectedTargets.UnionWith(await DeclaredTargetsAsync(after.GetDocument(docId), targetAnnotation, ct));
        if (expectedTargets.Count == 0) return null;

        foreach (var docId in calls.Select(c => c.Document).Distinct())
            if (await RewrittenCallRefusalAsync(after.GetDocument(docId), calls, expectedTargets, ct) is { } refusal)
                return refusal;
        foreach (var docId in siblingCalls.Select(s => s.Document).Distinct())
            if (await RedirectedSiblingCallAsync(after.GetDocument(docId), expectedTargets, ct) is { } redirected)
                return redirected;
        return null;
    }

    /// <summary>The transformed declarations in <paramref name="doc"/>, as the rewritten solution binds them.</summary>
    private static async Task<List<IMethodSymbol>> DeclaredTargetsAsync(Document? doc, SyntaxAnnotation targetAnnotation, CancellationToken ct)
    {
        if (doc is null || await doc.GetSyntaxRootAsync(ct) is not { } root || await doc.GetSemanticModelAsync(ct) is not { } model) return [];
        return root.GetAnnotatedNodes(targetAnnotation).OfType<BaseMethodDeclarationSyntax>()
            .Select(decl => model.GetDeclaredSymbol(decl, ct)).OfType<IMethodSymbol>()
            .Select(m => m.OriginalDefinition).ToList();
    }

    /// <summary>The first rewritten call in <paramref name="doc"/> that binds elsewhere or infers other type arguments.</summary>
    private static async Task<string?> RewrittenCallRefusalAsync(Document? doc, List<Call> calls,
        HashSet<IMethodSymbol> expectedTargets, CancellationToken ct)
    {
        if (doc is null || await doc.GetSyntaxRootAsync(ct) is not { } root || await doc.GetSemanticModelAsync(ct) is not { } model) return null;
        foreach (var argList in root.GetAnnotatedNodes("reforge-remove-param-call").OfType<ArgumentListSyntax>())
        {
            if (argList.Parent is not InvocationExpressionSyntax invocation
                || model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol bound) continue;
            var where = Where(doc, invocation);
            if (!expectedTargets.Contains((bound.ReducedFrom ?? bound).OriginalDefinition))
                return $"rewritten call at {where} would silently bind to '{bound.ToDisplayString()}' instead of the transformed method.";
            if (TypeArgumentChange(argList, calls, bound, where) is { } changed)
                return changed;
        }
        return null;
    }

    /// <summary>Why a rewritten call would infer other type arguments than before; null when it would not.</summary>
    private static string? TypeArgumentChange(ArgumentListSyntax argList, List<Call> calls, IMethodSymbol bound, string where)
    {
        var idxText = argList.GetAnnotations("reforge-remove-param-call").FirstOrDefault()?.Data;
        if (!int.TryParse(idxText, out var idx) || idx < 0 || idx >= calls.Count) return null;
        var beforeTypes = calls[idx].TypeArguments;
        if (beforeTypes.Length == 0) return null;
        var afterTypes = TypeArgumentKeys(bound);
        return beforeTypes.SequenceEqual(afterTypes, StringComparer.Ordinal)
            ? null
            : $"rewritten call at {where} would infer different type argument(s) (<{string.Join(", ", beforeTypes)}> -> <{string.Join(", ", afterTypes)}>).";
    }

    /// <summary>The first competing-overload call in <paramref name="doc"/> that now binds to a transformed method.</summary>
    private static async Task<string?> RedirectedSiblingCallAsync(Document? doc, HashSet<IMethodSymbol> expectedTargets, CancellationToken ct)
    {
        if (doc is null || await doc.GetSyntaxRootAsync(ct) is not { } root || await doc.GetSemanticModelAsync(ct) is not { } model) return null;
        foreach (var invocation in root.GetAnnotatedNodes("reforge-remove-param-sibling").OfType<InvocationExpressionSyntax>())
            if (model.GetSymbolInfo(invocation, ct).Symbol is IMethodSymbol bound
                && expectedTargets.Contains((bound.ReducedFrom ?? bound).OriginalDefinition))
                return $"existing call to a competing overload at {Where(doc, invocation)} would silently redirect to '{bound.ToDisplayString()}'.";
        return null;
    }

    private static string Where(Document doc, SyntaxNode node) =>
        $"{Path.GetFileName(doc.FilePath)}:{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";

    private sealed record SiblingCall(DocumentId Document, TextSpan InvocationSpan);

    private static async Task<List<SiblingCall>> CompetingOverloadCallsAsync(
        Solution solution, List<IMethodSymbol> related, CancellationToken ct)
    {
        var result = new List<SiblingCall>();
        var seen = new HashSet<(DocumentId, TextSpan)>();
        foreach (var sibling in CompetingOverloads(related))
            foreach (var referenced in await SymbolFinder.FindReferencesAsync(sibling, solution, ct))
                foreach (var reference in referenced.Locations)
                    if (await InvocationAtAsync(reference, ct) is { } invocation && seen.Add((reference.Document.Id, invocation.Span)))
                        result.Add(new SiblingCall(reference.Document.Id, invocation.Span));
        return result;
    }

    /// <summary>Same-named ordinary methods of the related methods' types and bases, other than the related ones.</summary>
    private static HashSet<IMethodSymbol> CompetingOverloads(List<IMethodSymbol> related)
    {
        var relatedSet = new HashSet<IMethodSymbol>(related, SymbolEqualityComparer.Default);
        var siblings = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        foreach (var m in related)
            for (INamedTypeSymbol? t = m.ContainingType; t is not null; t = t.BaseType)
                siblings.UnionWith(t.GetMembers(m.Name).OfType<IMethodSymbol>()
                    .Where(member => member.MethodKind == MethodKind.Ordinary && !relatedSet.Contains(member.OriginalDefinition))
                    .Select(member => member.OriginalDefinition));
        return siblings;
    }

    /// <summary>The invocation an explicit reference is the callee of, if any.</summary>
    private static async Task<InvocationExpressionSyntax?> InvocationAtAsync(ReferenceLocation reference, CancellationToken ct)
    {
        if (reference.IsImplicit) return null;
        var root = await reference.Document.GetSyntaxRootAsync(ct);
        var name = root?.FindToken(reference.Location.SourceSpan.Start).Parent;
        return name is null ? null : InvocationOf(name);
    }

    private static string[] TypeArgumentKeys(IMethodSymbol? method) =>
        method is { TypeArguments.Length: > 0 }
            ? method.TypeArguments.Select(t => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).ToArray()
            : [];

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

    private sealed record Call(DocumentId Document, TextSpan Arguments, HashSet<int> Remove, string[] TypeArguments);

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
                    if (seen.Add((reference.Document.Id, reference.Location.SourceSpan)))
                        await AddCallAsync(reference, parameter, calls, unrewritable, sideEffects, ct);

        return (calls, unrewritable, sideEffects);
    }

    /// <summary>Files one reference as a call, with any argument unsafe to discard, or as unrewritable.</summary>
    private static async Task AddCallAsync(ReferenceLocation reference, IParameterSymbol parameter,
        List<Call> calls, List<string> unrewritable, List<string> sideEffects, CancellationToken ct)
    {
        var where = $"{Path.GetFileName(reference.Document.FilePath)}:{reference.Location.GetLineSpan().StartLinePosition.Line + 1}";
        if (reference.IsImplicit)
        {
            unrewritable.Add(where);
            return;
        }

        var root = await reference.Document.GetSyntaxRootAsync(ct);
        var name = root!.FindToken(reference.Location.SourceSpan.Start).Parent;
        if (name is null || name.AncestorsAndSelf().Any(n => n is CrefSyntax)) return;

        if (InvocationOf(name) is not { } invocation)
        {
            if (!InsideNameof(name)) unrewritable.Add(where);
            return;
        }

        var model = await reference.Document.GetSemanticModelAsync(ct);
        var called = model?.GetSymbolInfo(invocation, ct) is { } info
            ? info.Symbol as IMethodSymbol ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault()
            : null;
        var remove = BoundArguments(invocation.ArgumentList, called, parameter);
        if (remove.Count == 0) return;
        sideEffects.AddRange(remove.Select(index => invocation.ArgumentList.Arguments[index])
            .Where(argument => !IsSafeToDiscard(argument.Expression, model, ct) || HasUserDefinedConversion(argument, model, ct))
            .Select(argument => $"{where} ({argument.Expression})"));
        calls.Add(new Call(reference.Document.Id, invocation.ArgumentList.Span, remove, TypeArgumentKeys(called)));
    }

    private static bool HasUserDefinedConversion(ArgumentSyntax argument, SemanticModel? model, CancellationToken ct)
    {
        if (model is null) return false;
        var conversion = model.GetConversion(argument.Expression, ct);
        if (conversion.IsUserDefined) return true;
        if (conversion.IsTupleConversion || conversion.IsNullable)
        {
            var types = model.GetTypeInfo(argument.Expression, ct);
            if (types.Type is { } source && types.ConvertedType is { } destination &&
                HasTupleElementConversion(source, destination, (CSharpCompilation)model.Compilation))
                return true;
        }
        if (model.GetOperation(argument, ct) is not IArgumentOperation bound) return false;
        for (var value = bound.Value; value is IConversionOperation operation; value = operation.Operand)
            if (operation.Conversion.IsUserDefined) return true;
        return false;

        static bool HasTupleElementConversion(ITypeSymbol from, ITypeSymbol to, CSharpCompilation compilation)
        {
            if (Underlying(from) is not INamedTypeSymbol { IsTupleType: true } before ||
                Underlying(to) is not INamedTypeSymbol { IsTupleType: true } after)
                return false;

            return before.TupleElements.Zip(after.TupleElements).Any(element =>
                compilation.ClassifyConversion(element.First.Type, element.Second.Type).IsUserDefined ||
                HasTupleElementConversion(element.First.Type, element.Second.Type, compilation));
        }

        static ITypeSymbol Underlying(ITypeSymbol type) =>
            type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
                ? nullable.TypeArguments[0]
                : type;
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
