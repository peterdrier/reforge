using System.CommandLine;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reforge.Commands;

/// <summary>
/// <c>narrow-interface</c> — retypes the dependencies a class holds as one interface to a narrower
/// one: constructor and primary-constructor parameters, fields and properties. The fix for
/// <c>writeCapableInterfaceUsedReadOnly</c>.
/// </summary>
/// <remarks>
/// The declared types change, and existing calls must keep their targets. The compile gate
/// checks that the result still compiles against the narrower interface.
/// </remarks>
public static class NarrowInterfaceCommand
{
    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption)
    {
        var typeArg = new Argument<string>("type") { Description = "The class holding the dependency" };
        var fromArg = new Argument<string>("from-interface") { Description = "The interface it holds now" };
        var toOption = new Option<string>("--to") { Description = "The narrower interface to hold instead" };
        toOption.Required = true;
        var applyOption = TransformRunner.ApplyOption();
        var command = new Command("narrow-interface",
            "Retype a class's constructor parameters, fields and properties from one interface to a narrower one. Prints the diff; --apply writes it once it compiles.")
        {
            typeArg, fromArg, toOption, applyOption
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var type = parseResult.GetValue(typeArg)!;
            var from = parseResult.GetValue(fromArg)!;
            var to = parseResult.GetValue(toOption)!;
            return await TransformRunner.RunAsync("narrow-interface", parseResult.GetValue(solutionOption), $"{type} {from} --to {to}",
                parseResult.GetValue(formatOption), parseResult.GetValue(applyOption),
                (solution, token) => PlanAsync(solution, type, from, to, token), ct);
        });

        return command;
    }

    internal static async Task<TransformResult> PlanAsync(Solution solution, string typeQuery, string fromQuery, string toQuery, CancellationToken ct)
    {
        if (await ResolveInterfaceAsync(solution, fromQuery) is not { } from || await ResolveInterfaceAsync(solution, toQuery) is not { } to)
            return await RefuseInterfaceAsync(solution, fromQuery, toQuery);

        return await TransformRunner.ResolveThenAsync(solution, typeQuery,
            symbol => NarrowAsync(solution, symbol, from, to, ct), s => s is INamedTypeSymbol);
    }

    private static async Task<INamedTypeSymbol?> ResolveInterfaceAsync(Solution solution, string query) =>
        await SymbolResolution.ResolveOrExplainAsync(solution, query, s => s is INamedTypeSymbol { TypeKind: TypeKind.Interface })
            is SymbolResolution.Found { Symbol: INamedTypeSymbol { TypeKind: TypeKind.Interface } found }
            ? found
            : null;

    private static async Task<TransformResult> RefuseInterfaceAsync(Solution solution, string fromQuery, string toQuery)
    {
        foreach (var query in new[] { fromQuery, toQuery })
            switch (await SymbolResolution.ResolveOrExplainAsync(solution, query, s => s is INamedTypeSymbol { TypeKind: TypeKind.Interface }))
            {
                case SymbolResolution.Failed failed: return new TransformRefusal(failed.Message);
                case SymbolResolution.Found { Symbol: not INamedTypeSymbol { TypeKind: TypeKind.Interface } } found:
                    return new TransformRefusal($"'{found.Symbol.ToDisplayString()}' is not an interface.");
            }
        throw new InvalidOperationException("Both interfaces resolved.");
    }

    private static async Task<TransformResult> NarrowAsync(Solution solution, ISymbol symbol, INamedTypeSymbol from, INamedTypeSymbol to, CancellationToken ct)
    {
        if (symbol is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } type)
            return new TransformRefusal($"'{symbol.ToDisplayString()}' is not a class or struct.");
        from = from.OriginalDefinition;
        to = to.OriginalDefinition;
        if (TransformRunner.IsSame(from, to))
            return new TransformRefusal($"'{from.ToDisplayString()}' and '{to.ToDisplayString()}' are the same interface.");
        if (from.Arity != to.Arity)
            return new TransformRefusal(
                $"'{from.ToDisplayString()}' takes {from.Arity} type argument(s) and '{to.ToDisplayString()}' {to.Arity}; the type arguments cannot carry over.");

        var after = solution;
        var found = 0;
        foreach (var tree in type.DeclaringSyntaxReferences.GroupBy(r => r.SyntaxTree))
        {
            var document = solution.GetDocument(tree.Key);
            var model = document is null ? null : await document.GetSemanticModelAsync(ct);
            if (document is null || model is null) continue;
            var root = (CompilationUnitSyntax)await tree.Key.GetRootAsync(ct);
            var declarations = tree.Select(r => r.Span).ToHashSet();

            var retyped = new List<NameSyntax>();
            foreach (var declaration in root.DescendantNodes().OfType<TypeDeclarationSyntax>().Where(d => declarations.Contains(d.Span)))
                foreach (var declared in DeclaredTypes(declaration))
                    retyped.AddRange(declared.DescendantNodesAndSelf().OfType<NameSyntax>()
                        .Where(n => n.Parent is not QualifiedNameSyntax and not AliasQualifiedNameSyntax
                            && model.GetSymbolInfo(n, ct).Symbol is INamedTypeSymbol bound && TransformRunner.IsSame(bound.OriginalDefinition, from)));
            if (retyped.Count == 0) continue;
            found += retyped.Count;

            var (name, import) = TransformRunner.NameAt(model, retyped[0].SpanStart, to);
            var rewritten = root.ReplaceNodes(retyped, (original, _) => Renamed(original, name).WithTriviaFrom(original));
            if (import is not null) rewritten = TransformRunner.WithUsing(rewritten, import);
            after = after.WithDocumentSyntaxRoot(document.Id, rewritten);
        }

        if (found == 0)
            return new TransformRefusal(
                $"'{type.ToDisplayString()}' holds no constructor parameter, primary constructor parameter, field or property typed as '{from.ToDisplayString()}'.");
        after = await TransformRunner.PropagateToLinkedDocumentsAsync(solution, after, ct);
        if (await RedirectedCallAsync(solution, after, ct) is { } redirected)
            return new TransformRefusal(redirected);
        return new TransformPlan(after);
    }

    private static async Task<string?> RedirectedCallAsync(Solution before, Solution after, CancellationToken ct)
    {
        foreach (var (original, edited) in TransformBindings.AffectedDocuments(before, after))
        {
            var oldCalls = Calls(await original.GetSyntaxRootAsync(ct)).ToArray();
            if (oldCalls.Length == 0) continue;
            var newCalls = Calls(await edited.GetSyntaxRootAsync(ct)).ToArray();
            if (oldCalls.Length != newCalls.Length || !oldCalls.Select(c => c.RawKind).SequenceEqual(newCalls.Select(c => c.RawKind)))
                return $"Cannot narrow interface: call sites in {original.Name} could not be matched after the edit.";

            var oldModel = await original.GetSemanticModelAsync(ct);
            var newModel = await edited.GetSemanticModelAsync(ct);
            if (oldModel is null || newModel is null) continue;

            var oldBindings = new NarrowInterfaceImplicitBindings(oldModel, ct);
            var newBindings = new NarrowInterfaceImplicitBindings(newModel, ct);
            foreach (var (oldCall, newCall) in oldCalls.Zip(newCalls))
            {
                if (IsExplicitCall(oldCall))
                {
                    var previous = oldModel.GetSymbolInfo(oldCall, ct).Symbol;
                    var current = newModel.GetSymbolInfo(newCall, ct).Symbol;
                    // The compile gate reports explicit calls made invalid by the narrower types.
                    if (previous is not null && current is not null && CallTargetKey(previous) != CallTargetKey(current)
                        && !(TransformBindings.ConstructorDeclarationKey(previous) is { } declaration
                            && declaration == TransformBindings.ConstructorDeclarationKey(current)))
                        return Redirected(Location(), previous, current);
                }

                if (!NarrowInterfaceImplicitBindings.IsSite(oldCall)) continue;
                var oldTargets = oldBindings.Targets(oldCall).ToArray();
                var newTargets = newBindings.Targets(newCall).ToArray();
                for (var i = 0; i < Math.Max(oldTargets.Length, newTargets.Length); i++)
                {
                    var previous = oldTargets.ElementAtOrDefault(i);
                    var current = newTargets.ElementAtOrDefault(i);
                    if (previous is not null && current is not null)
                    {
                        if (TransformBindings.Key(previous) != TransformBindings.Key(current))
                            return Redirected(Location(), previous, current);
                    }
                    else if ((previous ?? current) is { } target && !HasBindingErrors())
                    {
                        return previous is null
                            ? $"Cannot narrow interface: the implicit call at {Location()} would bind to '{target.ToDisplayString()}'."
                            : $"Cannot narrow interface: the implicit call at {Location()} would stop calling '{target.ToDisplayString()}'.";
                    }
                }

                if ((oldBindings.HasUnverifiedDisposal(oldCall) || newBindings.HasUnverifiedDisposal(newCall))
                    && !oldBindings.DisposalTypes(oldCall).SequenceEqual(newBindings.DisposalTypes(newCall))
                    && !HasBindingErrors())
                    return $"Cannot narrow interface: the disposal target at {Location()} could not be verified after the edit.";

                string Location() => TransformBindings.Where(original, oldCall);
                bool HasBindingErrors() =>
                    oldModel.GetDiagnostics(oldCall.Span, ct).Any(d => d.Severity == DiagnosticSeverity.Error)
                    || newModel.GetDiagnostics(newCall.Span, ct).Any(d => d.Severity == DiagnosticSeverity.Error);
            }
        }
        return null;

        static string Redirected(string location, ISymbol previous, ISymbol current) =>
            $"Cannot narrow interface: the call at {location} would bind to " +
            $"'{current.ToDisplayString()}' instead of '{previous.ToDisplayString()}'.";

        // A retyped generic holder can still use the same constructor or property declaration.
        // Method type inference can change runtime behavior even when it selects the same declaration.
        static string CallTargetKey(ISymbol symbol) =>
            TransformBindings.Key(symbol is IMethodSymbol { MethodKind: not MethodKind.Constructor }
                ? symbol
                : symbol.OriginalDefinition);

        static IEnumerable<SyntaxNode> Calls(SyntaxNode? root) =>
            root?.DescendantNodes().Where(n => IsExplicitCall(n) || NarrowInterfaceImplicitBindings.IsSite(n)) ?? [];

        static bool IsExplicitCall(SyntaxNode node) =>
            node is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax
                or ConstructorInitializerSyntax or ElementAccessExpressionSyntax or ElementBindingExpressionSyntax
                or MemberAccessExpressionSyntax or MemberBindingExpressionSyntax
                or BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax
                or AssignmentExpressionSyntax;
    }

    /// <summary>
    /// The declared types of a type's own dependencies: its constructors' and primary constructor's
    /// parameters, its fields and its properties. Nested types' members are not its own.
    /// </summary>
    private static IEnumerable<TypeSyntax> DeclaredTypes(TypeDeclarationSyntax declaration)
    {
        if (declaration.ParameterList is { } primary)
            foreach (var parameter in primary.Parameters)
                if (parameter.Type is { } t) yield return t;

        foreach (var member in declaration.Members)
            switch (member)
            {
                case ConstructorDeclarationSyntax { Modifiers: var m } constructor when !m.Any(SyntaxKind.StaticKeyword):
                    foreach (var parameter in constructor.ParameterList.Parameters)
                        if (parameter.Type is { } t) yield return t;
                    break;
                case BaseFieldDeclarationSyntax field:
                    yield return field.Declaration.Type;
                    break;
                case PropertyDeclarationSyntax property:
                    yield return property.Type;
                    break;
            }
    }

    /// <summary>The same reference, naming the other interface: <c>IFull&lt;T&gt;</c> becomes <c>IRead&lt;T&gt;</c>.</summary>
    private static NameSyntax Renamed(NameSyntax original, string name)
    {
        var replacement = SyntaxFactory.ParseName(name);
        var generic = original switch
        {
            GenericNameSyntax g => g,
            QualifiedNameSyntax { Right: GenericNameSyntax g } => g,
            AliasQualifiedNameSyntax { Name: GenericNameSyntax g } => g,
            _ => null
        };
        if (generic is null) return replacement;

        var arguments = generic.TypeArgumentList;
        return replacement switch
        {
            IdentifierNameSyntax simple => SyntaxFactory.GenericName(simple.Identifier, arguments),
            QualifiedNameSyntax { Right: IdentifierNameSyntax right } qualified =>
                qualified.WithRight(SyntaxFactory.GenericName(right.Identifier, arguments)),
            AliasQualifiedNameSyntax { Name: IdentifierNameSyntax right } alias =>
                alias.WithName(SyntaxFactory.GenericName(right.Identifier, arguments)),
            _ => replacement
        };
    }
}
