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
        if (Unsupported(method, method.ContainingType, target) is { } unsupported)
            return new TransformRefusal($"Cannot move '{name}': {unsupported}.");

        var targetReference = TransformRunner.PrimaryDeclaration(target);
        if (solution.GetDocument(method.DeclaringSyntaxReferences[0].SyntaxTree) is not { } sourceDocument
            || solution.GetDocument(targetReference.SyntaxTree) is not { } targetDocument)
            return new TransformRefusal($"Cannot move '{name}': it or '{target.ToDisplayString()}' is not in a document of this solution.");
        var declarationSpan = method.DeclaringSyntaxReferences[0].Span;
        var move = new Move(solution, method, target, ct)
        {
            SourceDocument = sourceDocument,
            TargetDocument = targetDocument,
            SourceModel = (await sourceDocument.GetSemanticModelAsync(ct))!,
            TargetModel = (await targetDocument.GetSemanticModelAsync(ct))!,
            Declaration = (await sourceDocument.GetSyntaxRootAsync(ct))!.DescendantNodes()
                .OfType<MethodDeclarationSyntax>().First(d => d.Span == declarationSpan),
            TargetDeclaration = (TypeDeclarationSyntax)await targetReference.GetSyntaxAsync(ct),
        };

        if ((await move.RefusalAsync() ?? await move.PointReferencesAsync()) is { } refusal)
            return new TransformRefusal(refusal);
        await move.MarkCompetingCallsAsync();
        await move.CarryNamesAsync();
        var after = await move.RewriteAsync();
        return (await move.ConditionalCompilationRefusalAsync(after) ?? await move.ReboundAsync(after) ?? await move.ImportReboundAsync()) is { } rebound
            ? new TransformRefusal($"Cannot move '{name}': {rebound}")
            : new TransformPlan(after);
    }

    /// <summary>One move: the method, its target, and the rewrites planned per document.</summary>
    private sealed class Move(Solution solution, IMethodSymbol method, INamedTypeSymbol target, CancellationToken ct)
    {
        public required Document SourceDocument { get; init; }
        public required Document TargetDocument { get; init; }
        public required SemanticModel SourceModel { get; init; }
        public required SemanticModel TargetModel { get; init; }
        public required MethodDeclarationSyntax Declaration { get; init; }
        public required TypeDeclarationSyntax TargetDeclaration { get; init; }

        private readonly string _name = method.ToDisplayString();
        private readonly Dictionary<DocumentId, DocumentPlan> _plans = [];
        private readonly Dictionary<string, DocumentId> _canonical = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly List<Meaning> _meanings = [];

        private DocumentPlan Plan(DocumentId id) => _plans.TryGetValue(id, out var p) ? p : _plans[id] = new DocumentPlan();

        private bool IsCanonical(Document d) => d.FilePath is null || (_canonical.TryAdd(d.FilePath, d.Id) || _canonical[d.FilePath] == d.Id);

        /// <summary>Why the method cannot move as declared; null when nothing stands in the way.</summary>
        public async Task<string?> RefusalAsync()
        {
            if (!method.IsStatic)
                return InstanceRefusal(_name, method.ContainingType, Declaration, SourceModel, ct);
            if (Declaration.GetLeadingTrivia().Any(t => t.IsDirective))
                return $"Cannot move '{_name}': a preprocessor directive (#region, #if) sits on it; move it by hand.";
            if (Directives(Declaration).Any(d => d is not (IfDirectiveTriviaSyntax or ElifDirectiveTriviaSyntax
                    or ElseDirectiveTriviaSyntax or EndIfDirectiveTriviaSyntax or RegionDirectiveTriviaSyntax or EndRegionDirectiveTriviaSyntax)
                || d.GetRelatedDirectives().Any(related => !Declaration.Span.Contains(related.Span))))
                return $"Cannot move '{_name}': a preprocessor directive affects code outside the method or changes its compilation context.";
            if (Collision(method, target) is { } collision)
                return $"Cannot move '{_name}': {collision}.";
            if (TransformRunner.RazorViewBlocker(solution, method, "move") is { } viewBlocker)
                return viewBlocker;
            if (await TransformRunner.DynamicCallBlockerAsync(solution, [method], $"move '{_name}'", ct) is { } dynamicBlocker)
                return dynamicBlocker;
            var (from, to) = (SourceDocument.Project, TargetDocument.Project);
            if (from.Id != to.Id && from.CompilationOptions?.CheckOverflow != to.CompilationOptions?.CheckOverflow)
                return $"Cannot move '{_name}': '{from.Name}' and '{to.Name}' have different overflow-checking settings (CheckForOverflowUnderflow).";
            return null;
        }

        /// <summary>Points every use of the method at the target; a refusal when one cannot be.</summary>
        public async Task<string?> PointReferencesAsync()
        {
            // A file compiled by several projects (target frameworks) is edited in one document; the
            // runner copies the result to the others.
            _ = IsCanonical(SourceDocument);
            _ = IsCanonical(TargetDocument);
            foreach (var referenced in await SymbolFinder.FindReferencesAsync(method, solution, ct))
                foreach (var reference in referenced.Locations)
                    if (await PointReferenceAsync(reference) is { } refusal)
                        return refusal;
            return null;
        }

        private async Task<string?> PointReferenceAsync(ReferenceLocation reference)
        {
            var document = reference.Document;
            if (reference.IsImplicit)
                return $"Cannot move '{_name}': it is used implicitly at {Where(document, reference.Location.SourceSpan.Start, await document.GetTextAsync(ct))}.";
            if (!IsCanonical(document)) return null;

            var root = (await document.GetSyntaxRootAsync(ct))!;
            var model = (await document.GetSemanticModelAsync(ct))!;
            var node = root.FindToken(reference.Location.SourceSpan.Start, findInsideTrivia: true).Parent!;
            var where = Where(document, node.SpanStart, await document.GetTextAsync(ct));
            var moved = document.Id == SourceDocument.Id && Declaration.Span.Contains(node.Span);
            // Inside the moved method the code will be in the target's file, so it is named from there.
            var (targetName, import) = moved
                ? TransformRunner.NameAt(TargetModel, TargetDeclaration.OpenBraceToken.Span.End, target)
                : TransformRunner.NameAt(model, node.SpanStart, target);
            var plan = Plan(document.Id);
            var imports = moved ? Plan(TargetDocument.Id).Imports : plan.Imports;

            bool named;
            if (node.FirstAncestorOrSelf<CrefSyntax>() is { } cref)
                named = PointCref(plan, cref, node, targetName, moved);
            else if (node is SimpleNameSyntax simple)
                named = PointName(plan, simple, model, targetName, where, moved);
            else
                return $"Cannot move '{_name}': the reference at {where} is not a name reforge can rewrite.";
            if (named && import is not null) imports.Add(import);
            return null;
        }

        /// <summary>Points a doc <c>cref</c> at the target; whether it now names the target.</summary>
        private static bool PointCref(DocumentPlan plan, CrefSyntax cref, SyntaxNode node, string targetName, bool moved)
        {
            if (cref.FirstAncestorOrSelf<QualifiedCrefSyntax>() is { } qualified)
                plan.Rewrite(qualified.Container, n => SyntaxFactory.ParseTypeName(targetName).WithTriviaFrom(n));
            else if (!moved && node.FirstAncestorOrSelf<NameMemberCrefSyntax>() is { } bare)
                plan.Rewrite(bare, n => SyntaxFactory.QualifiedCref(SyntaxFactory.ParseTypeName(targetName), (MemberCrefSyntax)n.WithoutTrivia()).WithTriviaFrom(n));
            else
                return false;
            return true;
        }

        /// <summary>Points a call or method group at the target; whether that needs the target's namespace.</summary>
        private bool PointName(DocumentPlan plan, SimpleNameSyntax simple, SemanticModel model, string targetName, string where, bool moved)
        {
            switch (simple.Parent)
            {
                case MemberAccessExpressionSyntax access when access.Name == simple
                    && model.GetSymbolInfo(access.Expression, ct).Symbol is ITypeSymbol:
                    plan.Rewrite(access.Expression, n => SyntaxFactory.ParseExpression(targetName).WithTriviaFrom(n));
                    plan.Annotate(simple, CallKind, where);
                    return true;
                case MemberAccessExpressionSyntax access when access.Name == simple:
                case MemberBindingExpressionSyntax:
                    // An extension method called on its receiver: the call stays; its class's namespace must be in scope.
                    plan.Annotate(simple, CallKind, where);
                    return true;
                default:
                    if (moved)
                    {
                        plan.Annotate(simple, CallKind, where);
                        return false;
                    }
                    plan.Rewrite(simple, n => SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
                            SyntaxFactory.ParseExpression(targetName),
                            ((SimpleNameSyntax)n.WithoutTrivia()).WithAdditionalAnnotations(new SyntaxAnnotation(CallKind, where)))
                        .WithTriviaFrom(n));
                    return true;
            }
        }

        /// <summary>
        /// Marks existing calls to the target's (or its base types') same-named methods, plus other extension
        /// methods of the same name when moving an extension method, which must not start calling the moved one.
        /// </summary>
        public async Task MarkCompetingCallsAsync()
        {
            var competing = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            for (INamedTypeSymbol? t = target; t is not null; t = t.BaseType)
                competing.UnionWith(t.GetMembers(method.Name).OfType<IMethodSymbol>().Select(m => m.OriginalDefinition));
            if (method.IsExtensionMethod)
                competing.UnionWith((await SymbolFinder.FindSourceDeclarationsAsync(solution, method.Name, ignoreCase: false, SymbolFilter.Member, ct))
                    .OfType<IMethodSymbol>().Where(m => m.IsExtensionMethod).Select(m => m.OriginalDefinition));
            competing.RemoveWhere(m => TransformRunner.IsSame(m, method.OriginalDefinition));

            foreach (var sibling in competing)
                foreach (var referenced in await SymbolFinder.FindReferencesAsync(sibling, solution, ct))
                    foreach (var reference in referenced.Locations)
                        await MarkCompetingCallAsync(reference);
        }

        private async Task MarkCompetingCallAsync(ReferenceLocation reference)
        {
            var document = reference.Document;
            if (reference.IsImplicit || !IsCanonical(document)) return;
            var root = (await document.GetSyntaxRootAsync(ct))!;
            if (root.FindToken(reference.Location.SourceSpan.Start).Parent is SimpleNameSyntax simple && !Plan(document.Id).Has(simple))
                Plan(document.Id).Annotate(simple, SiblingKind, Where(document, simple.SpanStart, await document.GetTextAsync(ct)));
        }

        /// <summary>The moved method's own names: qualifies the source type's statics, imports the rest, remembers each meaning.</summary>
        public async Task CarryNamesAsync()
        {
            var sourcePlan = Plan(SourceDocument.Id);
            var targetImports = Plan(TargetDocument.Id).Imports;
            var (sourceName, sourceImport) = TransformRunner.NameAt(TargetModel, TargetDeclaration.OpenBraceToken.Span.End, method.ContainingType);
            var sourceText = await SourceDocument.GetTextAsync(ct);
            foreach (var simple in Declaration.DescendantNodes().OfType<SimpleNameSyntax>())
            {
                if (sourcePlan.Has(simple) || Bound(SourceModel, simple, ct) is not { } bound) continue;

                var qualified = simple.Parent is MemberAccessExpressionSyntax { Name: var n1 } && n1 == simple
                    || simple.Parent is QualifiedNameSyntax { Right: var n2 } && n2 == simple
                    || simple.Parent is MemberBindingExpressionSyntax or AliasQualifiedNameSyntax;
                var annotation = new SyntaxAnnotation(NameKind, _meanings.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                _meanings.Add(MeaningOf(bound, method) with { Where = Where(SourceDocument, simple.SpanStart, sourceText) });

                if (!qualified && IsSourceMember(bound, method.ContainingType, method))
                {
                    if (sourceImport is not null) targetImports.Add(sourceImport);
                    var typeOnly = SyntaxFacts.IsInTypeOnlyContext(simple);
                    sourcePlan.Rewrite(simple, n => Qualified((SimpleNameSyntax)n, sourceName, typeOnly).WithAdditionalAnnotations(annotation));
                    continue;
                }
                if (ImportFor(bound, qualified) is { } import) targetImports.Add(import);
                sourcePlan.Rewrite(simple, n => n.WithAdditionalAnnotations(annotation));
            }
        }

        /// <summary>Rewrites every planned document, then lifts the method out of its type and into the target.</summary>
        public async Task<Solution> RewriteAsync()
        {
            var targetImports = Plan(TargetDocument.Id).Imports;
            targetImports.RemoveWhere(i => InScope(i, target));
            foreach (var (id, plan) in _plans)
            {
                var globalUsings = await TransformRunner.GlobalUsingsAsync(solution.GetDocument(id)!.Project, ct);
                plan.Imports.RemoveWhere(globalUsings.Contains);
            }
            Plan(SourceDocument.Id).Annotate(Declaration, DeclarationKind);
            Plan(TargetDocument.Id).Annotate(TargetDeclaration, TargetKind);

            var roots = new Dictionary<DocumentId, CompilationUnitSyntax>();
            foreach (var (id, plan) in _plans)
            {
                var root = (CompilationUnitSyntax)(await solution.GetDocument(id)!.GetSyntaxRootAsync(ct))!;
                var nodes = root.DescendantNodesAndSelf(descendIntoTrivia: true).Where(plan.Has).ToList();
                roots[id] = root.ReplaceNodes(nodes, (original, current) => plan.Rewrites[(original.Span, original.RawKind)](current));
            }

            var eol = SyntaxFactory.EndOfLine(TransformRunner.Eol(roots[TargetDocument.Id].ToFullString()));
            var movedNode = roots[SourceDocument.Id].GetAnnotatedNodes(DeclarationKind).OfType<MethodDeclarationSyntax>().Single();
            var sourceIndent = TransformRunner.Indent(Declaration).ToFullString();
            roots[SourceDocument.Id] = WithoutMember(roots[SourceDocument.Id], movedNode);

            var targetRoot = roots[TargetDocument.Id];
            var targetNode = targetRoot.GetAnnotatedNodes(TargetKind).OfType<TypeDeclarationSyntax>().Single();
            targetRoot = targetRoot.ReplaceNode(targetNode, WithMember(targetNode, movedNode, sourceIndent, eol));
            foreach (var import in targetImports.Order(StringComparer.Ordinal))
                targetRoot = TransformRunner.WithUsing(targetRoot, import);
            roots[TargetDocument.Id] = targetRoot;

            var after = solution;
            foreach (var (id, root) in roots)
            {
                var withImports = id == TargetDocument.Id
                    ? root
                    : _plans[id].Imports.Order(StringComparer.Ordinal).Aggregate(root, TransformRunner.WithUsing);
                after = after.WithDocumentSyntaxRoot(id, withImports);
            }
            return after;
        }

        /// <summary>Reparse the edited file with its own defines so moved trivia cannot carry stale active branches.</summary>
        public async Task<string?> ConditionalCompilationRefusalAsync(Solution after)
        {
            // AddMembers inserts just before the closing brace's leading trivia.
            // An enclosing #if can change the method's availability even when
            // there is no directive inside the method and no caller in that build.
            var sourceBranch = EnclosingBranch(Declaration.SyntaxTree, Declaration.SpanStart);
            var targetBranch = EnclosingBranch(TargetDeclaration.SyntaxTree, TargetDeclaration.CloseBraceToken.FullSpan.Start);
            if (sourceBranch != targetBranch)
                return "the move would cross a conditional compilation boundary.";

            var document = after.GetDocument(TargetDocument.Id)!;
            var root = (await document.GetSyntaxRootAsync(ct))!;
            var moved = root.GetAnnotatedNodes(DeclarationKind).OfType<MethodDeclarationSyntax>().Single();
            var text = await document.GetTextAsync(ct);
            var sourceViews = SourceDocument.GetLinkedDocumentIds().Append(SourceDocument.Id)
                .Select(id => solution.GetDocument(id)!).ToArray();

            foreach (var id in TargetDocument.GetLinkedDocumentIds().Append(TargetDocument.Id))
            {
                var targetView = after.GetDocument(id)!;
                var parsed = await CSharpSyntaxTree.ParseText(text, (CSharpParseOptions?)targetView.Project.ParseOptions,
                    targetView.FilePath ?? "", ct).GetRootAsync(ct);
                var destination = At(parsed, moved.SpanStart);
                var sameProject = sourceViews.FirstOrDefault(d => d.Project.Id == targetView.Project.Id);
                foreach (var sourceView in sameProject is null ? sourceViews : [sameProject])
                {
                    var source = At((await sourceView.GetSyntaxRootAsync(ct))!, Declaration.SpanStart);
                    if (source is null && destination is null && sameProject is not null) continue;
                    if (source is null || destination is null || !Branches(source).SequenceEqual(Branches(destination)))
                        return "preprocessor directives would change the active code in the destination file.";
                }
            }
            return null;

            static MethodDeclarationSyntax? At(SyntaxNode root, int start)
            {
                var method = root.FindToken(start).Parent?.FirstAncestorOrSelf<MethodDeclarationSyntax>();
                return method?.SpanStart == start ? method : null;
            }

            static IEnumerable<(int Kind, bool Active, bool Taken)> Branches(MethodDeclarationSyntax method) =>
                Directives(method).Select(d => (d.RawKind, d.IsActive, d is BranchingDirectiveTriviaSyntax { BranchTaken: true }));
        }

        private static (SyntaxTree Tree, int Start)? EnclosingBranch(SyntaxTree tree, int position)
        {
            var branches = new Stack<int>();
            foreach (var trivia in tree.GetRoot().DescendantTrivia())
            {
                if (trivia.SpanStart >= position) break;
                if (!trivia.IsDirective) continue;
                if (trivia.IsKind(SyntaxKind.EndIfDirectiveTrivia))
                    branches.TryPop(out _);
                else if (trivia.GetStructure() is BranchingDirectiveTriviaSyntax)
                {
                    if (!trivia.IsKind(SyntaxKind.IfDirectiveTrivia)) branches.TryPop(out _);
                    branches.Push(trivia.SpanStart);
                }
            }
            return branches.TryPeek(out var start) ? (tree, start) : null;
        }

        private static IEnumerable<DirectiveTriviaSyntax> Directives(MethodDeclarationSyntax method) =>
            method.DescendantTrivia(descendIntoTrivia: true).Where(t => t.IsDirective)
                .Select(t => t.GetStructure()).OfType<DirectiveTriviaSyntax>();

        /// <summary>The first name or call that <paramref name="after"/> binds differently; null when none.</summary>
        public async Task<string?> ReboundAsync(Solution after)
        {
            var document = after.GetDocument(TargetDocument.Id)!;
            var root = (await document.GetSyntaxRootAsync(ct))!;
            var model = (await document.GetSemanticModelAsync(ct))!;
            var moved = model.GetDeclaredSymbol(root.GetAnnotatedNodes(DeclarationKind).OfType<MethodDeclarationSyntax>().Single(), ct);
            if (moved is null) return null;

            foreach (var node in root.GetAnnotatedNodes(NameKind))
            {
                if (Bound(model, node, ct) is not { } bound) continue;
                var expected = _meanings[int.Parse(node.GetAnnotations(NameKind).First().Data!, System.Globalization.CultureInfo.InvariantCulture)];
                var actual = MeaningOf(bound, moved);
                if (actual.Key != expected.Key)
                    return $"in its new place '{node}' (from {expected.Where}) would mean {actual.Display} instead of {expected.Display}.";
            }

            foreach (var id in _plans.Keys)
                if (await RedirectedCallAsync(after.GetDocument(id)!, moved) is { } redirected)
                    return redirected;
            return null;
        }

        /// <summary>A using added to a file can hand one of its other calls to a closer extension method.</summary>
        public async Task<string?> ImportReboundAsync()
        {
            foreach (var (id, plan) in _plans.Where(p => p.Value.Imports.Count > 0))
                foreach (var viewId in solution.GetDocument(id)!.GetLinkedDocumentIds().Append(id))
                {
                    var view = solution.GetDocument(viewId)!;
                    var root = (CompilationUnitSyntax)(await view.GetSyntaxRootAsync(ct))!;
                    var imported = view.WithSyntaxRoot(plan.Imports.Order(StringComparer.Ordinal).Aggregate(root, TransformRunner.WithUsing));
                    if (await NarrowInterfaceCommand.RedirectedCallAsync(view, imported, ct) is { } redirected)
                        return $"the using it adds to {view.Name} changes that file: {redirected}";
                }
            return null;
        }

        private async Task<string?> RedirectedCallAsync(Document document, IMethodSymbol moved)
        {
            var root = (await document.GetSyntaxRootAsync(ct))!;
            var model = (await document.GetSemanticModelAsync(ct))!;
            foreach (var node in root.GetAnnotatedNodes(CallKind))
                if (Bound(model, node, ct) is IMethodSymbol bound && !TransformRunner.IsSame((bound.ReducedFrom ?? bound).OriginalDefinition, moved))
                    return $"the call at {node.GetAnnotations(CallKind).First().Data} would bind to '{bound.ToDisplayString()}' instead of the moved method.";
            foreach (var node in root.GetAnnotatedNodes(SiblingKind))
                if (Bound(model, node, ct) is IMethodSymbol bound && TransformRunner.IsSame((bound.ReducedFrom ?? bound).OriginalDefinition, moved))
                    return $"the existing call at {node.GetAnnotations(SiblingKind).First().Data} would silently redirect to the moved method.";
            return null;
        }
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

    /// <summary>What <paramref name="node"/> binds to: its symbol, else its only candidate.</summary>
    private static ISymbol? Bound(SemanticModel model, SyntaxNode node, CancellationToken ct) =>
        model.GetSymbolInfo(node, ct) is var info && info.Symbol is { } s ? s
            : info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null;

    /// <summary>The namespace the target must import for the moved body to still name <paramref name="bound"/>.</summary>
    private static string? ImportFor(ISymbol bound, bool qualified) => bound switch
    {
        INamedTypeSymbol { ContainingType: null, ContainingNamespace.IsGlobalNamespace: false } type when !qualified =>
            type.ContainingNamespace.ToDisplayString(),
        IMethodSymbol { ReducedFrom.ContainingType.ContainingNamespace: { IsGlobalNamespace: false } extensionNamespace } =>
            extensionNamespace.ToDisplayString(),
        IMethodSymbol { MethodKind: MethodKind.Constructor, ContainingType: { ContainingType: null, ContainingNamespace: { IsGlobalNamespace: false } attributeNamespace } } =>
            attributeNamespace.ToDisplayString(),
        _ => null
    };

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
