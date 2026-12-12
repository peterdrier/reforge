using System.CommandLine;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;

namespace Reforge.Commands;

/// <summary>
/// <c>narrow-visibility</c> — makes a type or member <c>internal</c> or <c>private</c>, the fix for
/// <c>exportedUnusedExternally</c>, <c>internalWiderThanUse</c> and <c>protectedWiderThanUse</c>.
/// Without <c>--to</c> it picks the narrowest accessibility the symbol's use allows.
/// </summary>
/// <remarks>
/// Only the accessibility keywords change: every partial declaration is edited, and doc comments,
/// attributes and the other modifiers keep their place. Overrides, interface implementations and
/// overridden members are refused rather than cascaded, since their accessibility is tied to
/// another declaration's.
/// </remarks>
public static class NarrowVisibilityCommand
{
    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption)
    {
        var symbolArg = new Argument<string>("symbol") { Description = "The type or member to narrow; a constructor is Type.Type" };
        var toOption = new Option<string?>("--to") { Description = "internal or private. Omitted: the narrowest its use allows" };
        toOption.AcceptOnlyFromAmong("internal", "private");
        var applyOption = TransformRunner.ApplyOption();
        var command = new Command("narrow-visibility",
            "Make a type or member internal or private. Prints the diff; --apply writes it once it compiles.")
        {
            symbolArg, toOption, applyOption
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var query = parseResult.GetValue(symbolArg)!;
            var to = parseResult.GetValue(toOption);
            Accessibility? target = to switch { "internal" => Accessibility.Internal, "private" => Accessibility.Private, _ => null };
            return await TransformRunner.RunAsync("narrow-visibility", parseResult.GetValue(solutionOption),
                to is null ? query : $"{query} --to {to}", parseResult.GetValue(formatOption), parseResult.GetValue(applyOption),
                (solution, token) => PlanAsync(solution, query, target, token), ct);
        });

        return command;
    }

    internal static async Task<TransformResult> PlanAsync(Solution solution, string query, Accessibility? to, CancellationToken ct)
    {
        // Constructors cannot be named by a query, so `Type.Type` means Type's constructor — unless
        // it already names something, such as type Type in namespace Type.
        if (ConstructedType(query) is { } typeQuery
            && await SymbolResolution.ResolveOrExplainAsync(solution, query) is SymbolResolution.NotFound)
            return await TransformRunner.ResolveThenAsync(solution, typeQuery,
                type => NarrowConstructorAsync(solution, type, to, ct), s => s is INamedTypeSymbol);

        return await TransformRunner.ResolveThenAsync(solution, query, symbol => NarrowAsync(solution, symbol, to, ct));
    }

    private static string? ConstructedType(string query)
    {
        var parts = query.Split('.');
        return parts.Length >= 2 && parts[^1] == parts[^2] ? string.Join('.', parts[..^1]) : null;
    }

    private static Task<TransformResult> NarrowConstructorAsync(Solution solution, ISymbol type, Accessibility? to, CancellationToken ct)
    {
        if (type is not INamedTypeSymbol named)
            return Refuse($"'{type.ToDisplayString()}' is not a type, so it has no constructor.");
        var constructors = named.InstanceConstructors.Where(c => !c.IsImplicitlyDeclared).ToList();
        return constructors.Count switch
        {
            0 => Refuse($"'{named.ToDisplayString()}' declares no constructor."),
            1 => NarrowAsync(solution, constructors[0], to, ct),
            _ => Refuse($"'{named.ToDisplayString()}' declares {constructors.Count} constructors " +
                        $"({string.Join(", ", constructors.Select(c => c.ToDisplayString()))}); narrow-visibility takes one.")
        };
    }

    private static Task<TransformResult> Refuse(string message) => Task.FromResult<TransformResult>(new TransformRefusal(message));

    private static async Task<TransformResult> NarrowAsync(Solution solution, ISymbol symbol, Accessibility? requested, CancellationToken ct)
    {
        var name = symbol.ToDisplayString();
        if (Unsupported(symbol) is { } unsupported)
            return new TransformRefusal($"Cannot narrow '{name}': {unsupported}.");

        if (await TransformRunner.DynamicCallBlockerAsync(solution, [symbol], $"narrow '{name}'", ct) is { } dynamicBlocker)
            return new TransformRefusal(dynamicBlocker);

        if ((await SymbolFinder.FindImplementedInterfaceMembersAsync(symbol, solution, cancellationToken: ct)).FirstOrDefault() is { } implemented)
            return new TransformRefusal(
                $"Cannot narrow '{name}': it implements {implemented.ToDisplayString()}, which requires it to be public.");

        var current = symbol.DeclaredAccessibility;
        var use = await UseAsync(solution, symbol, ct);
        Accessibility target;
        if (requested is { } explicitTarget)
        {
            if (!IsNarrowing(current, explicitTarget))
                return new TransformRefusal($"'{name}' is {Text(current)}; {Text(explicitTarget)} is not narrower.");
            if (Blocker(symbol, explicitTarget, use) is { } blocker)
                return new TransformRefusal($"Cannot make '{name}' {Text(explicitTarget)}: {blocker}.");
            target = explicitTarget;
        }
        else
        {
            var reasons = new List<string>();
            Accessibility? chosen = null;
            foreach (var candidate in new[] { Accessibility.Private, Accessibility.Internal })
            {
                if (!IsNarrowing(current, candidate)) continue;
                if (Blocker(symbol, candidate, use) is { } blocker)
                    reasons.Add($"not {Text(candidate)}: {blocker}");
                else
                {
                    chosen = candidate;
                    break;
                }
            }
            if (chosen is null)
                return new TransformRefusal(reasons.Count == 0
                    ? $"'{name}' is already {Text(current)}; nothing narrower applies."
                    : $"Cannot narrow '{name}' ({Text(current)}): {string.Join("; ", reasons)}.");
            target = chosen.Value;
        }

        var (declarations, refusal) = await DeclarationsAsync(symbol, ct);
        if (refusal is not null)
            return new TransformRefusal($"Cannot narrow '{name}': {refusal}.");

        // Found again by span in one root per document: a recoverable tree can hand out a fresh
        // root, so the declaration nodes above need not be that root's instances.
        var after = solution;
        foreach (var tree in declarations.GroupBy(d => d.SyntaxTree))
        {
            var document = solution.GetDocument(tree.Key)!;
            var spans = tree.Select(d => d.Span).ToHashSet();
            var root = (await document.GetSyntaxRootAsync(ct))!;
            var nodes = root.DescendantNodes().OfType<MemberDeclarationSyntax>().Where(n => spans.Contains(n.Span));
            after = after.WithDocumentSyntaxRoot(document.Id,
                root.ReplaceNodes(nodes, (_, rewritten) => WithAccessibility(rewritten, target)));
        }
        return new TransformPlan(after);
    }

    /// <summary>Why the symbol is not a kind whose accessibility this command can change, or null.</summary>
    private static string? Unsupported(ISymbol symbol)
    {
        if (!symbol.Locations.Any(l => l.IsInSource)) return "it is declared outside this solution";
        if (symbol.ContainingType is { TypeKind: TypeKind.Interface }) return "interface members take the interface's accessibility";
        if (symbol.IsOverride) return "an override keeps the accessibility of the member it overrides";
        return symbol switch
        {
            INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct or TypeKind.Interface or TypeKind.Enum or TypeKind.Delegate } => null,
            IMethodSymbol { ExplicitInterfaceImplementations.Length: > 0 } or IPropertySymbol { ExplicitInterfaceImplementations.Length: > 0 }
                or IEventSymbol { ExplicitInterfaceImplementations.Length: > 0 } => "explicit interface implementations have no accessibility",
            IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.Constructor } => null,
            IMethodSymbol => "only ordinary methods and constructors can be narrowed",
            IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } => "enum members take the enum's accessibility",
            IFieldSymbol or IPropertySymbol or IEventSymbol => null,
            _ => $"a {symbol.Kind} has no accessibility of its own"
        };
    }

    private static bool IsNarrowing(Accessibility from, Accessibility to) => to switch
    {
        Accessibility.Internal => from is Accessibility.Public or Accessibility.ProtectedOrInternal,
        Accessibility.Private => from is not (Accessibility.Private or Accessibility.NotApplicable),
        _ => false
    };

    private static string Text(Accessibility accessibility) => SyntaxFacts.GetText(accessibility);

    /// <param name="OutsideType">References from outside the containing type, which keep it from being private.</param>
    /// <param name="OutsideAssembly">References from assemblies without InternalsVisibleTo access, which keep it public.</param>
    /// <param name="NamedInOwnViews">Razor views of the declaring project name it; views are outside the compilation.</param>
    /// <param name="NamedInOtherViews">Razor views of a project depending on the declaring one name it.</param>
    private sealed record Use(List<Location> OutsideType, List<Location> OutsideAssembly, List<ISymbol> Overrides,
        bool NamedInOwnViews, bool NamedInOtherViews);

    private static async Task<Use> UseAsync(Solution solution, ISymbol symbol, CancellationToken ct)
    {
        var container = symbol.ContainingType?.OriginalDefinition;
        var assembly = symbol.ContainingAssembly;
        var outsideType = new List<Location>();
        var outsideAssembly = new List<Location>();

        foreach (var referenced in await SymbolFinder.FindReferencesAsync(symbol, solution, ct))
            foreach (var reference in referenced.Locations)
            {
                var project = reference.Document.Project;
                if (project.AssemblyName != assembly.Name
                    && await project.GetCompilationAsync(ct) is { } compilation && !assembly.GivesAccessTo(compilation.Assembly))
                    outsideAssembly.Add(reference.Location);

                if (container is null) continue;
                var model = await reference.Document.GetSemanticModelAsync(ct);
                if (!IsWithin(model?.GetEnclosingSymbol(reference.Location.SourceSpan.Start, ct), container))
                    outsideType.Add(reference.Location);
            }

        var overrides = symbol is INamedTypeSymbol || !(symbol.IsVirtual || symbol.IsAbstract)
            ? []
            : (await SymbolFinder.FindOverridesAsync(symbol, solution, cancellationToken: ct)).ToList();

        var viewName = symbol is IMethodSymbol { MethodKind: MethodKind.Constructor, ContainingType: { } type } ? type.Name : symbol.Name;
        var graph = solution.GetProjectDependencyGraph();
        var own = solution.Projects.Where(p => p.AssemblyName == assembly.Name).ToList();
        var dependents = own.SelectMany(p => graph.GetProjectsThatTransitivelyDependOnThisProject(p.Id))
            .Select(solution.GetProject).OfType<Project>().Where(p => p.AssemblyName != assembly.Name);

        return new Use(outsideType, outsideAssembly, overrides,
            own.Any(p => SurfaceScoreEngine.RazorNames(p).Contains(viewName)),
            dependents.DistinctBy(p => p.FilePath).Any(p => SurfaceScoreEngine.RazorNames(p).Contains(viewName)));
    }

    private static bool IsWithin(ISymbol? enclosing, INamedTypeSymbol container)
    {
        for (var type = enclosing as INamedTypeSymbol ?? enclosing?.ContainingType; type is not null; type = type.ContainingType)
            if (SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, container))
                return true;
        return false;
    }

    /// <summary>What keeps <paramref name="symbol"/> from being <paramref name="target"/>, or null.</summary>
    private static string? Blocker(ISymbol symbol, Accessibility target, Use use)
    {
        if (use.Overrides.Count > 0)
            return $"it is overridden by {use.Overrides[0].ToDisplayString()}, whose accessibility must match";

        if (target == Accessibility.Private)
        {
            if (symbol.ContainingType is null) return "a top-level type cannot be private";
            if (symbol is not INamedTypeSymbol && (symbol.IsVirtual || symbol.IsAbstract)) return "a virtual or abstract member cannot be private";
            if (use.OutsideType.Count > 0) return $"it is used outside {symbol.ContainingType.Name} at {Where(use.OutsideType)}";
            if (use.NamedInOwnViews || use.NamedInOtherViews) return "a Razor view names it, and views are outside the compilation";
            return null;
        }

        if (use.OutsideAssembly.Count > 0) return $"another assembly uses it at {Where(use.OutsideAssembly)}";
        if (use.NamedInOtherViews) return "a Razor view in another project names it, and views are outside the compilation";
        return null;
    }

    private static string Where(List<Location> locations)
    {
        var shown = locations.Take(3).Select(l =>
        {
            var span = l.GetLineSpan();
            return $"{Path.GetFileName(span.Path)}:{span.StartLinePosition.Line + 1}";
        });
        return string.Join(", ", shown) + (locations.Count > 3 ? $" and {locations.Count - 3} more" : "");
    }

    /// <summary>The member declarations carrying the symbol's modifiers: every partial part, one per field declarator.</summary>
    private static async Task<(List<MemberDeclarationSyntax> Declarations, string? Refusal)> DeclarationsAsync(ISymbol symbol, CancellationToken ct)
    {
        var references = symbol.DeclaringSyntaxReferences.ToList();
        switch (symbol)
        {
            case IMethodSymbol { PartialImplementationPart: { } part }: references.AddRange(part.DeclaringSyntaxReferences); break;
            case IMethodSymbol { PartialDefinitionPart: { } part }: references.AddRange(part.DeclaringSyntaxReferences); break;
            case IPropertySymbol { PartialImplementationPart: { } part }: references.AddRange(part.DeclaringSyntaxReferences); break;
            case IPropertySymbol { PartialDefinitionPart: { } part }: references.AddRange(part.DeclaringSyntaxReferences); break;
        }

        var declarations = new List<MemberDeclarationSyntax>();
        foreach (var reference in references.DistinctBy(r => (r.SyntaxTree, r.Span)))
        {
            switch (await reference.GetSyntaxAsync(ct))
            {
                case VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: BaseFieldDeclarationSyntax field } declaration }:
                    if (declaration.Variables.Count > 1)
                        return ([], $"it is declared together with {string.Join(", ", declaration.Variables.Where(v => v.Identifier.ValueText != symbol.Name).Select(v => v.Identifier.ValueText))}; split the declaration first");
                    declarations.Add(field);
                    break;
                case MemberDeclarationSyntax member when symbol is not IMethodSymbol || member is BaseMethodDeclarationSyntax:
                    declarations.Add(member);
                    break;
                default:
                    return ([], "it is declared by a primary constructor or record parameter, which has no modifiers of its own");
            }
        }
        return (declarations, null);
    }

    /// <summary>
    /// Replaces the accessibility keywords with <paramref name="target"/>'s, at the first one's
    /// position and with its trivia, so a doc comment or indentation on it is kept. A partial part
    /// that states no accessibility is returned unchanged.
    /// </summary>
    internal static MemberDeclarationSyntax WithAccessibility(MemberDeclarationSyntax member, Accessibility target)
    {
        var modifiers = member.Modifiers;
        var access = Enumerable.Range(0, modifiers.Count)
            .Where(i => modifiers[i].Kind() is SyntaxKind.PublicKeyword or SyntaxKind.InternalKeyword
                or SyntaxKind.ProtectedKeyword or SyntaxKind.PrivateKeyword)
            .ToList();
        if (access.Count == 0) return member;

        var first = modifiers[access[0]];
        var keyword = SyntaxFactory.Token(first.LeadingTrivia,
            target == Accessibility.Private ? SyntaxKind.PrivateKeyword : SyntaxKind.InternalKeyword, first.TrailingTrivia);
        var kept = new List<SyntaxToken>();
        for (int i = 0; i < modifiers.Count; i++)
        {
            if (i == access[0]) kept.Add(keyword);
            else if (!access.Contains(i)) kept.Add(modifiers[i]);
        }
        return member.WithModifiers(SyntaxFactory.TokenList(kept));
    }
}
