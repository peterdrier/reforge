using System.CommandLine;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;

namespace Reforge.Commands;

/// <summary>
/// <c>move-method</c> — moves a static method to another class or struct and points every call,
/// method group, <c>nameof</c> and doc <c>cref</c> at its new home. The fix for <c>misplaced</c>.
/// </summary>
/// <remarks>
/// <para>Static methods only. An instance method is refused with the instance state that ties it to
/// its type, or, if it has none, with the advice to make it static first: then nothing about where
/// it is called from or what it can see is left to interpretation.</para>
/// <para>The moved body keeps meaning what it meant: the source type's static members and nested
/// types it named bare are qualified, and the namespaces it relied on are imported. Every name in
/// it, every rewritten call and every existing call to a same-named method of the target is then
/// rebound, and a move under which any of them would bind to something else is refused.</para>
/// </remarks>
public static class MoveMethodCommand
{
    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption)
    {
        var methodArg = new Argument<string>("method") { Description = "The static method, e.g. OrderHelpers.Total" };
        var toOption = new Option<string>("--to") { Description = "The class or struct to move it to" };
        toOption.Required = true;
        var applyOption = TransformRunner.ApplyOption();
        var command = new Command("move-method",
            "Move a static method to another type and rewrite every call. Prints the diff; --apply writes it once it compiles.")
        {
            methodArg, toOption, applyOption
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var method = parseResult.GetValue(methodArg)!;
            var to = parseResult.GetValue(toOption)!;
            return await TransformRunner.RunAsync("move-method", parseResult.GetValue(solutionOption), $"{method} --to {to}",
                parseResult.GetValue(formatOption), parseResult.GetValue(applyOption),
                (solution, token) => PlanAsync(solution, method, to, token), ct);
        });

        return command;
    }

    internal static async Task<TransformResult> PlanAsync(Solution solution, string methodQuery, string targetQuery, CancellationToken ct)
    {
        switch (await SymbolResolution.ResolveOrExplainAsync(solution, targetQuery,
                    s => s is INamedTypeSymbol && s.Locations.Any(l => l.IsInSource)))
        {
            case SymbolResolution.Failed failed:
                return new TransformRefusal(failed.Message);
            case SymbolResolution.Found { Symbol: INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } target }
                when target.Locations.Any(l => l.IsInSource):
                return await TransformRunner.ResolveThenAsync(solution, methodQuery,
                    symbol => MoveAsync(solution, symbol, target, ct), s => s is IMethodSymbol);
            case SymbolResolution.Found found:
                return new TransformRefusal($"'{found.Symbol.ToDisplayString()}' is not a class or struct declared in this solution.");
            default:
                throw new InvalidOperationException();
        }
    }

    private const string DeclarationKind = "reforge-move-declaration";
    private const string TargetKind = "reforge-move-target";
    private const string CallKind = "reforge-move-call";
    private const string SiblingKind = "reforge-move-sibling";
    private const string NameKind = "reforge-move-name";

    /// <summary>The node rewrites and imports one document gets.</summary>
    private sealed class DocumentPlan
    {
        public Dictionary<(TextSpan, int), Func<SyntaxNode, SyntaxNode>> Rewrites { get; } = [];
        public HashSet<string> Imports { get; } = new(StringComparer.Ordinal);

        public bool Has(SyntaxNode node) => Rewrites.ContainsKey((node.Span, node.RawKind));
        public void Rewrite(SyntaxNode node, Func<SyntaxNode, SyntaxNode> rewrite) => Rewrites[(node.Span, node.RawKind)] = rewrite;
        public void Annotate(SyntaxNode node, string kind, string? data = null) =>
            Rewrite(node, n => n.WithAdditionalAnnotations(new SyntaxAnnotation(kind, data)));
    }

    /// <summary>What a name in the moved method meant: the symbol's key, how to show it, and where the name was.</summary>
    private sealed record Meaning(string Key, string Display, string Where = "");

    private static async Task<TransformResult> MoveAsync(Solution solution, ISymbol symbol, INamedTypeSymbol target, CancellationToken ct)
    {
        if (symbol is not IMethodSymbol { MethodKind: MethodKind.Ordinary } method)
            return new TransformRefusal($"'{symbol.ToDisplayString()}' is not an ordinary method.");
        var name = method.ToDisplayString();
        var source = method.ContainingType;
        if (Unsupported(method, source, target) is { } unsupported)
            return new TransformRefusal($"Cannot move '{name}': {unsupported}.");

        var sourceDocument = solution.GetDocument(method.DeclaringSyntaxReferences[0].SyntaxTree);
        var targetReference = TransformRunner.PrimaryDeclaration(target);
        var targetDocument = solution.GetDocument(targetReference.SyntaxTree);
        if (sourceDocument is null || targetDocument is null)
            return new TransformRefusal($"Cannot move '{name}': it or '{target.ToDisplayString()}' is not in a document of this solution.");
        var sourceModel = (await sourceDocument.GetSemanticModelAsync(ct))!;
        var targetModel = (await targetDocument.GetSemanticModelAsync(ct))!;
        var declarationSpan = method.DeclaringSyntaxReferences[0].Span;
        var declaration = (await sourceDocument.GetSyntaxRootAsync(ct))!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>().First(d => d.Span == declarationSpan);

        if (!method.IsStatic)
            return new TransformRefusal(InstanceRefusal(name, source, declaration, sourceModel, ct));
        if (declaration.GetLeadingTrivia().Any(t => t.IsDirective))
            return new TransformRefusal($"Cannot move '{name}': a preprocessor directive (#region, #if) sits on it; move it by hand.");
        if (Collision(method, target) is { } collision)
            return new TransformRefusal($"Cannot move '{name}': {collision}.");
        if (TransformRunner.RazorViewBlocker(solution, method, "move") is { } viewBlocker)
            return new TransformRefusal(viewBlocker);
        if (await TransformRunner.DynamicCallBlockerAsync(solution, [method], $"move '{name}'", ct) is { } dynamicBlocker)
            return new TransformRefusal(dynamicBlocker);
        if (sourceDocument.Project.Id != targetDocument.Project.Id
            && sourceDocument.Project.CompilationOptions?.CheckOverflow != targetDocument.Project.CompilationOptions?.CheckOverflow)
            return new TransformRefusal(
                $"Cannot move '{name}': '{sourceDocument.Project.Name}' and '{targetDocument.Project.Name}' have different overflow-checking settings (CheckForOverflowUnderflow).");

        // Names in the moved code are looked up from inside the target's body, where it will sit.
        var targetPosition = ((TypeDeclarationSyntax)await targetReference.GetSyntaxAsync(ct)).OpenBraceToken.Span.End;
        var plans = new Dictionary<DocumentId, DocumentPlan>();
        DocumentPlan Plan(DocumentId id) => plans.TryGetValue(id, out var p) ? p : plans[id] = new DocumentPlan();

        // A file compiled by several projects (target frameworks) is edited in one document; the
        // runner copies the result to the others.
        var canonical = new Dictionary<string, DocumentId>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        bool IsCanonical(Document d) => d.FilePath is null || (canonical.TryAdd(d.FilePath, d.Id) || canonical[d.FilePath] == d.Id);
        _ = IsCanonical(sourceDocument);
        _ = IsCanonical(targetDocument);

        // ---- Every use of the method: point it at the target.
        foreach (var referenced in await SymbolFinder.FindReferencesAsync(method, solution, ct))
            foreach (var reference in referenced.Locations)
            {
                var document = reference.Document;
                if (reference.IsImplicit)
                    return new TransformRefusal($"Cannot move '{name}': it is used implicitly at {Where(document, reference.Location.SourceSpan.Start, await document.GetTextAsync(ct))}.");
                if (!IsCanonical(document)) continue;

                var root = (await document.GetSyntaxRootAsync(ct))!;
                var model = (await document.GetSemanticModelAsync(ct))!;
                var node = root.FindToken(reference.Location.SourceSpan.Start, findInsideTrivia: true).Parent!;
                var where = Where(document, node.SpanStart, await document.GetTextAsync(ct));
                var moved = document.Id == sourceDocument.Id && declaration.Span.Contains(node.Span);
                // Inside the moved method the code will be in the target's file, so it is named from there.
                var (targetName, import) = moved
                    ? TransformRunner.NameAt(targetModel, targetPosition, target)
                    : TransformRunner.NameAt(model, node.SpanStart, target);
                var plan = Plan(document.Id);
                var imports = moved ? Plan(targetDocument.Id).Imports : plan.Imports;

                if (node.FirstAncestorOrSelf<CrefSyntax>() is { } cref)
                {
                    if (cref.FirstAncestorOrSelf<QualifiedCrefSyntax>() is { } qualified)
                        plan.Rewrite(qualified.Container, n => SyntaxFactory.ParseTypeName(targetName).WithTriviaFrom(n));
                    else if (!moved && node.FirstAncestorOrSelf<NameMemberCrefSyntax>() is { } bare)
                        plan.Rewrite(bare, n => SyntaxFactory.QualifiedCref(SyntaxFactory.ParseTypeName(targetName), (MemberCrefSyntax)n.WithoutTrivia()).WithTriviaFrom(n));
                    else continue;
                    if (import is not null) imports.Add(import);
                    continue;
                }

                if (node is not SimpleNameSyntax simple)
                    return new TransformRefusal($"Cannot move '{name}': the reference at {where} is not a name reforge can rewrite.");

                switch (simple.Parent)
                {
                    case MemberAccessExpressionSyntax access when access.Name == simple
                        && model.GetSymbolInfo(access.Expression, ct).Symbol is ITypeSymbol:
                        plan.Rewrite(access.Expression, n => SyntaxFactory.ParseExpression(targetName).WithTriviaFrom(n));
                        plan.Annotate(simple, CallKind, where);
                        if (import is not null) imports.Add(import);
                        break;
                    case MemberAccessExpressionSyntax access when access.Name == simple:
                    case MemberBindingExpressionSyntax:
                        // An extension method called on its receiver: the call stays; its class's namespace must be in scope.
                        plan.Annotate(simple, CallKind, where);
                        if (import is not null) imports.Add(import);
                        break;
                    default:
                        if (moved)
                        {
                            plan.Annotate(simple, CallKind, where);
                            break;
                        }
                        plan.Rewrite(simple, n => SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
                                SyntaxFactory.ParseExpression(targetName),
                                ((SimpleNameSyntax)n.WithoutTrivia()).WithAdditionalAnnotations(new SyntaxAnnotation(CallKind, where)))
                            .WithTriviaFrom(n));
                        if (import is not null) imports.Add(import);
                        break;
                }
            }

        // ---- Existing calls to the target's (or its base types') same-named methods, plus other
        // extension methods of the same name when moving an extension method, which must not start calling the moved one.
        var competing = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        for (INamedTypeSymbol? t = target; t is not null; t = t.BaseType)
            foreach (var sibling in t.GetMembers(method.Name).OfType<IMethodSymbol>())
                if (!TransformRunner.IsSame(sibling.OriginalDefinition, method.OriginalDefinition))
                    competing.Add(sibling.OriginalDefinition);

        if (method.IsExtensionMethod)
        {
            foreach (var found in await SymbolFinder.FindSourceDeclarationsAsync(solution, method.Name, ignoreCase: false, SymbolFilter.Member, ct))
                if (found is IMethodSymbol { IsExtensionMethod: true } ext
                    && !TransformRunner.IsSame(ext.OriginalDefinition, method.OriginalDefinition))
                    competing.Add(ext.OriginalDefinition);
        }

        foreach (var sibling in competing)
            foreach (var referenced in await SymbolFinder.FindReferencesAsync(sibling, solution, ct))
                foreach (var reference in referenced.Locations)
                {
                    if (reference.IsImplicit || !IsCanonical(reference.Document)) continue;
                    var root = (await reference.Document.GetSyntaxRootAsync(ct))!;
                    if (root.FindToken(reference.Location.SourceSpan.Start).Parent is SimpleNameSyntax simple && !Plan(reference.Document.Id).Has(simple))
                        Plan(reference.Document.Id).Annotate(simple, SiblingKind,
                            Where(reference.Document, simple.SpanStart, await reference.Document.GetTextAsync(ct)));
                }

        // ---- The moved method's own names: qualify the source type's statics, import the rest, remember each meaning.
        var sourcePlan = Plan(sourceDocument.Id);
        var targetImports = Plan(targetDocument.Id).Imports;
        var (sourceName, sourceImport) = TransformRunner.NameAt(targetModel, targetPosition, source);
        var meanings = new List<Meaning>();
        var sourceText = await sourceDocument.GetTextAsync(ct);
        foreach (var simple in declaration.DescendantNodes().OfType<SimpleNameSyntax>())
        {
            if (sourcePlan.Has(simple)) continue;
            var info = sourceModel.GetSymbolInfo(simple, ct);
            if ((info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null)) is not { } bound) continue;

            var qualifiedAlready = simple.Parent is MemberAccessExpressionSyntax { Name: var n1 } && n1 == simple
                || simple.Parent is QualifiedNameSyntax { Right: var n2 } && n2 == simple
                || simple.Parent is MemberBindingExpressionSyntax or AliasQualifiedNameSyntax;
            var annotation = new SyntaxAnnotation(NameKind, meanings.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            meanings.Add(MeaningOf(bound, method) with { Where = Where(sourceDocument, simple.SpanStart, sourceText) });

            if (!qualifiedAlready && IsSourceMember(bound, source, method))
            {
                if (sourceImport is not null) targetImports.Add(sourceImport);
                var typeOnly = SyntaxFacts.IsInTypeOnlyContext(simple);
                sourcePlan.Rewrite(simple, n => Qualified((SimpleNameSyntax)n, sourceName, typeOnly).WithAdditionalAnnotations(annotation));
                continue;
            }

            if (!qualifiedAlready && bound is INamedTypeSymbol { ContainingType: null, ContainingNamespace.IsGlobalNamespace: false } type)
                targetImports.Add(type.ContainingNamespace.ToDisplayString());
            if (bound is IMethodSymbol { ReducedFrom.ContainingType.ContainingNamespace: { IsGlobalNamespace: false } extensionNamespace })
                targetImports.Add(extensionNamespace.ToDisplayString());
            if (bound is IMethodSymbol { MethodKind: MethodKind.Constructor, ContainingType: { ContainingType: null, ContainingNamespace: { IsGlobalNamespace: false } attributeNamespace } })
                targetImports.Add(attributeNamespace.ToDisplayString());
            sourcePlan.Rewrite(simple, n => n.WithAdditionalAnnotations(annotation));
        }
        targetImports.RemoveWhere(i => InScope(i, target));
        foreach (var (id, plan) in plans)
        {
            var globalUsings = await TransformRunner.GlobalUsingsAsync(solution.GetDocument(id)!.Project, ct);
            plan.Imports.RemoveWhere(globalUsings.Contains);
        }

        sourcePlan.Annotate(declaration, DeclarationKind);
        Plan(targetDocument.Id).Annotate((await targetReference.GetSyntaxAsync(ct)), TargetKind);

        // ---- Rewrite: every document, then lift the method out of its type and into the target.
        var after = solution;
        var roots = new Dictionary<DocumentId, CompilationUnitSyntax>();
        foreach (var (id, plan) in plans)
        {
            var root = (CompilationUnitSyntax)(await solution.GetDocument(id)!.GetSyntaxRootAsync(ct))!;
            var nodes = root.DescendantNodesAndSelf(descendIntoTrivia: true).Where(plan.Has).ToList();
            roots[id] = root.ReplaceNodes(nodes, (original, current) => plan.Rewrites[(original.Span, original.RawKind)](current));
        }

        var eol = SyntaxFactory.EndOfLine(TransformRunner.Eol(roots[targetDocument.Id].ToFullString()));
        var movedNode = roots[sourceDocument.Id].GetAnnotatedNodes(DeclarationKind).OfType<MethodDeclarationSyntax>().Single();
        var sourceIndent = TransformRunner.Indent(declaration).ToFullString();
        roots[sourceDocument.Id] = WithoutMember(roots[sourceDocument.Id], movedNode);

        var targetRoot = roots[targetDocument.Id];
        var targetNode = targetRoot.GetAnnotatedNodes(TargetKind).OfType<TypeDeclarationSyntax>().Single();
        targetRoot = targetRoot.ReplaceNode(targetNode, WithMember(targetNode, movedNode, sourceIndent, eol));
        foreach (var import in targetImports.Order(StringComparer.Ordinal))
            targetRoot = TransformRunner.WithUsing(targetRoot, import);
        roots[targetDocument.Id] = targetRoot;

        foreach (var (id, root) in roots)
        {
            var withImports = id == targetDocument.Id
                ? root
                : plans[id].Imports.Order(StringComparer.Ordinal).Aggregate(root, TransformRunner.WithUsing);
            after = after.WithDocumentSyntaxRoot(id, withImports);
        }

        if (await VerifyAsync(after, targetDocument.Id, plans.Keys, meanings, ct) is { } rebound)
            return new TransformRefusal($"Cannot move '{name}': {rebound}");
        return new TransformPlan(after);
    }

    // ---------------- Refusals ----------------

    private static string? Unsupported(IMethodSymbol method, INamedTypeSymbol source, INamedTypeSymbol target)
    {
        if (source.TypeKind is not (TypeKind.Class or TypeKind.Struct))
            return $"only methods of classes and structs move, and '{source.ToDisplayString()}' is {source.TypeKind.ToString().ToLowerInvariant()}";
        if (TransformRunner.IsSame(source.OriginalDefinition, target.OriginalDefinition))
            return $"it is already declared in '{target.ToDisplayString()}'";
        if (source.IsGenericType)
            return $"'{source.ToDisplayString()}' is generic, and its callers name type arguments the target does not take";
        if (target.IsGenericType)
            return $"'{target.ToDisplayString()}' is generic";
        if (method.DeclaringSyntaxReferences.Length != 1 || method.PartialDefinitionPart is not null || method.PartialImplementationPart is not null)
            return "a partial method does not move";
        if (method.IsExtensionMethod && !(target is { IsStatic: true, ContainingType: null }))
            return $"an extension method must live in a non-nested static class, and '{target.ToDisplayString()}' is not one";
        if (source.StaticConstructors.Any(c => !c.IsImplicitlyDeclared))
            return $"'{source.ToDisplayString()}' declares a static constructor, so moving a static method out of it changes type-initialization timing";
        if (target.StaticConstructors.Any(c => !c.IsImplicitlyDeclared))
            return $"'{target.ToDisplayString()}' declares a static constructor, so moving a static method into it changes type-initialization timing";
        return null;
    }

    private static string InstanceRefusal(string name, INamedTypeSymbol source, MethodDeclarationSyntax declaration,
        SemanticModel model, CancellationToken ct)
    {
        var state = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var node in declaration.DescendantNodes())
        {
            if (node is ThisExpressionSyntax or BaseExpressionSyntax)
            {
                if (node.Parent is not MemberAccessExpressionSyntax) state.Add(node.ToString());
                continue;
            }
            if (node is not SimpleNameSyntax simple) continue;
            if (simple.Parent is MemberAccessExpressionSyntax { Name: var right, Expression: not (ThisExpressionSyntax or BaseExpressionSyntax) } && right == simple) continue;
            if (simple.Parent is MemberBindingExpressionSyntax || simple.Parent is QualifiedNameSyntax { Right: var r } && r == simple) continue;
            if (model.GetSymbolInfo(simple, ct).Symbol is { IsStatic: false } member
                and (IFieldSymbol or IPropertySymbol or IEventSymbol or IMethodSymbol { MethodKind: MethodKind.Ordinary })
                && InHierarchy(member.ContainingType, source))
                state.Add(member.Name);
        }

        return state.Count == 0
            ? $"Cannot move instance method '{name}': make it static first (it uses no instance state of {source.Name}), then move it."
            : $"Cannot move instance method '{name}': it uses instance state of {source.Name} ({string.Join(", ", state)}). Pass what it needs as parameters and make it static first.";
    }

    private static string? Collision(IMethodSymbol method, INamedTypeSymbol target)
    {
        foreach (var member in target.GetMembers(method.Name))
        {
            if (member is not IMethodSymbol other)
                return $"'{target.ToDisplayString()}' already has a {member.Kind.ToString().ToLowerInvariant()} named '{method.Name}'";
            if (other.Arity == method.Arity && other.Parameters.Length == method.Parameters.Length
                && other.Parameters.Zip(method.Parameters).All(p => p.First.RefKind == p.Second.RefKind
                    && p.First.Type.ToDisplayString() == p.Second.Type.ToDisplayString()))
                return $"'{target.ToDisplayString()}' already declares {other.ToDisplayString()}";
        }
        return null;
    }

    // ---------------- Meaning ----------------

    /// <summary>Whether the moved body names <paramref name="symbol"/> as one of the source type's own statics or nested types.</summary>
    private static bool IsSourceMember(ISymbol symbol, INamedTypeSymbol source, IMethodSymbol method) => symbol switch
    {
        INamedTypeSymbol { ContainingType: { } outer } => InHierarchy(outer, source),
        IFieldSymbol or IPropertySymbol or IEventSymbol or IMethodSymbol { MethodKind: MethodKind.Ordinary } =>
            symbol.IsStatic && symbol.ContainingType is { } owner && InHierarchy(owner, source)
            && !TransformRunner.IsSame(symbol, method),
        _ => false
    };

    /// <summary>Whether <paramref name="type"/> is <paramref name="source"/> or one of its bases short of object.</summary>
    private static bool InHierarchy(INamedTypeSymbol type, INamedTypeSymbol source)
    {
        for (var t = source; t is not null && t.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType); t = t.BaseType)
            if (TransformRunner.IsSame(t.OriginalDefinition, type.OriginalDefinition)) return true;
        return false;
    }

    /// <summary>
    /// A local, parameter or type parameter is the same thing wherever the code sits, so only its
    /// kind and name count; the method itself becomes the moved method; anything else is its key.
    /// </summary>
    private static Meaning MeaningOf(ISymbol symbol, IMethodSymbol self) => symbol switch
    {
        ILocalSymbol or IParameterSymbol or ITypeParameterSymbol or IRangeVariableSymbol or ILabelSymbol or IDiscardSymbol
            or IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction } =>
            new($"{symbol.Kind}:{symbol.Name}", symbol.Name),
        IMethodSymbol m when TransformRunner.IsSame((m.ReducedFrom ?? m).OriginalDefinition, self) => new("self", "the moved method"),
        _ => new(MethodBehaviourMap.Key(symbol), symbol.ToDisplayString())
    };

    private static async Task<string?> VerifyAsync(Solution after, DocumentId targetDocument, IEnumerable<DocumentId> documents,
        List<Meaning> meanings, CancellationToken ct)
    {
        var target = after.GetDocument(targetDocument)!;
        var targetRoot = (await target.GetSyntaxRootAsync(ct))!;
        var targetModel = (await target.GetSemanticModelAsync(ct))!;
        var moved = targetModel.GetDeclaredSymbol(targetRoot.GetAnnotatedNodes(DeclarationKind).OfType<MethodDeclarationSyntax>().Single(), ct);
        if (moved is null) return null;

        foreach (var node in targetRoot.GetAnnotatedNodes(NameKind))
        {
            if (Bound(targetModel, node, ct) is not { } bound) continue;
            var expected = meanings[int.Parse(node.GetAnnotations(NameKind).First().Data!, System.Globalization.CultureInfo.InvariantCulture)];
            var actual = MeaningOf(bound, moved);
            if (actual.Key != expected.Key)
                return $"in its new place '{node}' (from {expected.Where}) would mean {actual.Display} instead of {expected.Display}.";
        }

        foreach (var id in documents)
        {
            var document = after.GetDocument(id)!;
            var root = (await document.GetSyntaxRootAsync(ct))!;
            var model = (await document.GetSemanticModelAsync(ct))!;
            foreach (var node in root.GetAnnotatedNodes(CallKind))
                if (Bound(model, node, ct) is IMethodSymbol bound && !TransformRunner.IsSame((bound.ReducedFrom ?? bound).OriginalDefinition, moved))
                    return $"the call at {node.GetAnnotations(CallKind).First().Data} would bind to '{bound.ToDisplayString()}' instead of the moved method.";
            foreach (var node in root.GetAnnotatedNodes(SiblingKind))
                if (Bound(model, node, ct) is IMethodSymbol bound && TransformRunner.IsSame((bound.ReducedFrom ?? bound).OriginalDefinition, moved))
                    return $"the existing call at {node.GetAnnotations(SiblingKind).First().Data} would silently redirect to the moved method.";
        }
        return null;

        static ISymbol? Bound(SemanticModel model, SyntaxNode node, CancellationToken ct) =>
            model.GetSymbolInfo(node, ct) is var info && info.Symbol is { } s ? s
                : info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null;
    }

    // ---------------- Syntax ----------------

    /// <summary><c>Name</c> as <c>Source.Name</c>: a qualified name where only a type can go, else a member access.</summary>
    private static ExpressionSyntax Qualified(SimpleNameSyntax name, string qualifier, bool typeOnly)
    {
        var bare = name.WithoutTrivia();
        ExpressionSyntax result = typeOnly
            ? SyntaxFactory.QualifiedName(SyntaxFactory.ParseName(qualifier), bare)
            : SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, SyntaxFactory.ParseExpression(qualifier), bare);
        return result.WithTriviaFrom(name);
    }

    /// <summary>Removes a member, and the blank line it leaves at the top of its type when it was first.</summary>
    private static CompilationUnitSyntax WithoutMember(CompilationUnitSyntax root, MemberDeclarationSyntax member)
    {
        var parent = (TypeDeclarationSyntax)member.Parent!;
        var index = parent.Members.IndexOf(member);
        var members = parent.Members.RemoveAt(index);
        if (index == 0 && members.Count > 0)
            members = members.Replace(members[0], members[0].WithLeadingTrivia(WithoutBlankLines(members[0].GetLeadingTrivia())));
        return root.ReplaceNode(parent, parent.WithMembers(members));
    }

    private static SyntaxTriviaList WithoutBlankLines(SyntaxTriviaList trivia)
    {
        var list = trivia.ToList();
        while (true)
        {
            if (list.Count > 0 && list[0].IsKind(SyntaxKind.EndOfLineTrivia)) list.RemoveAt(0);
            else if (list.Count > 1 && list[0].IsKind(SyntaxKind.WhitespaceTrivia) && list[1].IsKind(SyntaxKind.EndOfLineTrivia)) list.RemoveRange(0, 2);
            else return SyntaxFactory.TriviaList(list);
        }
    }

    /// <summary>Appends the method as the type's last member, re-indented to its members and set off by a blank line.</summary>
    private static TypeDeclarationSyntax WithMember(TypeDeclarationSyntax target, MethodDeclarationSyntax method, string fromIndent, SyntaxTrivia eol)
    {
        var (indent, declaration) = TransformRunner.MemberIndent(target, eol);
        if (declaration.Members.Count > 0) indent = TransformRunner.Indent(declaration.Members[^1]).ToFullString();

        MemberDeclarationSyntax member = method.WithLeadingTrivia(WithoutBlankLines(method.GetLeadingTrivia())).WithTrailingTrivia(eol);
        if (indent != fromIndent && Reindented(member, fromIndent, indent) is { } reindented)
            member = reindented;
        if (declaration.Members.Count > 0)
            member = member.WithLeadingTrivia(member.GetLeadingTrivia().Insert(0, eol));
        return declaration.AddMembers(member);
    }

    /// <summary>
    /// The member with each line's <paramref name="from"/> indentation replaced by <paramref name="to"/>,
    /// annotations kept; null when a multi-line string would change with it.
    /// </summary>
    private static MemberDeclarationSyntax? Reindented(MemberDeclarationSyntax member, string from, string to)
    {
        if (member.DescendantTokens().Any(t => t.IsKind(SyntaxKind.StringLiteralToken) || t.IsKind(SyntaxKind.InterpolatedStringTextToken)
                ? t.Text.Contains('\n', StringComparison.Ordinal) : false))
            return null;

        var lines = member.ToFullString().Split('\n');
        var text = string.Join('\n', lines.Select(l => l.StartsWith(from, StringComparison.Ordinal) ? to + l[from.Length..] : l));
        if (SyntaxFactory.ParseMemberDeclaration(text) is not { } parsed) return null;

        var originals = member.DescendantNodesAndSelf().ToList();
        var copies = parsed.DescendantNodesAndSelf().ToList();
        if (originals.Count != copies.Count || originals.Zip(copies).Any(p => p.First.RawKind != p.Second.RawKind))
            return null;
        var annotated = originals.Select((n, i) => (n, i)).Where(p => p.n.HasAnnotations([DeclarationKind, CallKind, NameKind]))
            .ToDictionary(p => copies[p.i], p => p.n.GetAnnotations([DeclarationKind, CallKind, NameKind]).ToArray());
        return parsed.ReplaceNodes(annotated.Keys, (original, current) => current.WithAdditionalAnnotations(annotated[original]));
    }

    private static bool InScope(string ns, INamedTypeSymbol target)
    {
        for (var n = target.ContainingNamespace; n is { IsGlobalNamespace: false }; n = n.ContainingNamespace)
            if (n.ToDisplayString() == ns) return true;
        return false;
    }

    private static string Where(Document document, int position, SourceText text) =>
        $"{Path.GetFileName(document.FilePath)}:{text.Lines.GetLineFromPosition(position).LineNumber + 1}";
}
