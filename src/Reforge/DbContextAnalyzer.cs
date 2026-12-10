using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Reforge;

/// <summary>
/// Shared analysis logic for DbContext field/property accesses.
/// Used by dbset-usage, ownership-violations, and service-map commands.
/// </summary>
public static class DbContextAnalyzer
{
    /// <summary>
    /// Finds all DbSet accesses within a class, through any expression of DbContext type: a field,
    /// property, constructor or primary-constructor parameter, method parameter or local. A
    /// <c>Set&lt;TEntity&gt;()</c> call counts as the context's <c>DbSet&lt;TEntity&gt;</c> property,
    /// since it reaches the same table, and so does a call to a generic helper whose body calls
    /// <c>Set&lt;T&gt;()</c> on its type parameter (<c>Table&lt;TEntity&gt;(_db)</c>): the call site
    /// supplies the table. A nested type that is not private is walked on its own, so its accesses are
    /// not charged to its container as well. Returns (DbSetPropertyName, Location, SourceLineText) tuples.
    /// </summary>
    /// <param name="memberNames">When given, only accesses to these DbSet names (and <c>Set</c>) are
    /// resolved, which keeps the semantic lookups to the accesses a caller can use.</param>
    public static async Task<List<(string DbSetName, Location Location, string SourceLine)>> FindDbSetAccessesAsync(
        INamedTypeSymbol typeSymbol, Solution solution, CancellationToken ct, IReadOnlySet<string>? memberNames = null)
    {
        var results = new List<(string DbSetName, Location Location, string SourceLine)>();
        var walkedSeparately = NestedTypesWalkedSeparately(typeSymbol);

        foreach (var declRef in typeSymbol.DeclaringSyntaxReferences)
        {
            var classNode = await declRef.GetSyntaxAsync(ct);
            var nodes = classNode
                .DescendantNodes(n => n == classNode || n is not BaseTypeDeclarationSyntax || !walkedSeparately.Contains((n.SyntaxTree, n.Span)))
                .ToList();
            var candidates = nodes
                .OfType<MemberAccessExpressionSyntax>()
                .Where(ma => memberNames is null || ma.Name.Identifier.Text == "Set" || memberNames.Contains(ma.Name.Identifier.Text))
                .ToList();
            var genericCalls = nodes
                .OfType<InvocationExpressionSyntax>()
                .Where(inv => inv.Expression.DescendantNodesAndSelf().OfType<GenericNameSyntax>().Any())
                .ToList();
            if (candidates.Count == 0 && genericCalls.Count == 0) continue;
            if (solution.GetDocument(classNode.SyntaxTree) is not { } document) continue;
            if (await document.GetSemanticModelAsync(ct) is not { } semanticModel) continue;

            foreach (var access in candidates)
            {
                if (semanticModel.GetTypeInfo(access.Expression, ct).Type is not { } receiver || !IsDbContextType(receiver))
                    continue;
                var dbSetName = semanticModel.GetSymbolInfo(access, ct).Symbol switch
                {
                    IPropertySymbol prop when IsDbSetType(prop.Type) => prop.Name,
                    IMethodSymbol { Name: "Set", TypeArguments: [var entity] } => DbSetPropertyFor(receiver, entity),
                    _ => null
                };
                if (dbSetName is not null) results.Add(Access(dbSetName, access));
            }

            foreach (var call in genericCalls)
            {
                var dbSetName = await TableThroughGenericHelperAsync(call, semanticModel, typeSymbol, solution, ct);
                if (dbSetName is not null && (memberNames is null || memberNames.Contains(dbSetName)))
                    results.Add(Access(dbSetName, call));
            }
        }

        return results;
    }

    private static (string DbSetName, Location Location, string SourceLine) Access(string dbSetName, SyntaxNode node)
    {
        var loc = node.GetLocation();
        var line = loc.SourceTree!.GetText().Lines[loc.GetLineSpan().StartLinePosition.Line].ToString().Trim();
        return (dbSetName, loc, line);
    }

    /// <summary>
    /// Declarations of the types nested directly in <paramref name="type"/> that are classified, and
    /// so walked, on their own: every one that is not private. A private nested type is priced under
    /// its container, and everything nested in it is private too.
    /// </summary>
    private static HashSet<(SyntaxTree, TextSpan)> NestedTypesWalkedSeparately(INamedTypeSymbol type)
    {
        var spans = new HashSet<(SyntaxTree, TextSpan)>();
        for (INamedTypeSymbol? t = type; t is not null; t = t.ContainingType)
            if (t.DeclaredAccessibility == Accessibility.Private) return spans;
        foreach (var nested in type.GetTypeMembers())
            if (nested.DeclaredAccessibility != Accessibility.Private)
                foreach (var r in nested.DeclaringSyntaxReferences)
                    spans.Add((r.SyntaxTree, r.Span));
        return spans;
    }

    /// <summary>
    /// The table a call to a generic helper reaches, one hop deep: the helper's body calls
    /// <c>Set&lt;T&gt;()</c> on a DbContext with one of its type parameters, and the call site binds
    /// that parameter to an entity. The context is the one the helper calls it on when that declares
    /// the table; otherwise a context the call site passes or the calling type holds.
    /// </summary>
    private static async Task<string?> TableThroughGenericHelperAsync(InvocationExpressionSyntax call, SemanticModel model,
        INamedTypeSymbol caller, Solution solution, CancellationToken ct)
    {
        if (model.GetSymbolInfo(call, ct).Symbol is not IMethodSymbol target) return null;
        if (target.Name == "Set" && IsDbContextType(target.ContainingType)) return null; // a direct access, resolved above
        target = target.GetConstructedReducedFrom() ?? target;
        var definition = target.OriginalDefinition;

        foreach (var r in (definition.PartialImplementationPart ?? definition).DeclaringSyntaxReferences)
        {
            var body = await r.GetSyntaxAsync(ct);
            if (solution.GetDocument(body.SyntaxTree) is not { } doc) continue;
            if (await doc.GetSemanticModelAsync(ct) is not { } helperModel) continue;

            foreach (var inner in body.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (helperModel.GetSymbolInfo(inner, ct).Symbol is not IMethodSymbol { Name: "Set", TypeArguments: [ITypeParameterSymbol tp] } set
                    || !IsDbContextType(set.ContainingType))
                    continue;
                if (BoundAt(tp, target) is not { } entity || entity is ITypeParameterSymbol) continue;

                var helperReceiver = inner.Expression is MemberAccessExpressionSyntax ma
                    ? helperModel.GetTypeInfo(ma.Expression, ct).Type
                    : set.ContainingType;
                foreach (var context in ContextsInReach(helperReceiver, call, model, caller, ct))
                    if (DbSetPropertyFor(context, entity) is { } name)
                        return name;
            }
        }
        return null;
    }

    /// <summary>The type argument the call <paramref name="target"/> binds to the helper's type parameter <paramref name="tp"/>.</summary>
    private static ITypeSymbol? BoundAt(ITypeParameterSymbol tp, IMethodSymbol target) => tp.TypeParameterKind switch
    {
        TypeParameterKind.Method when SymbolEqualityComparer.Default.Equals(tp.DeclaringMethod?.OriginalDefinition, target.OriginalDefinition)
            => target.TypeArguments[tp.Ordinal],
        TypeParameterKind.Type when SymbolEqualityComparer.Default.Equals(tp.DeclaringType?.OriginalDefinition, target.ContainingType.OriginalDefinition)
            => target.ContainingType.TypeArguments[tp.Ordinal],
        _ => null
    };

    /// <summary>The contexts a helper's <c>Set&lt;T&gt;()</c> could be reading: its own receiver, then what the call site passes, then what the caller holds.</summary>
    private static IEnumerable<ITypeSymbol> ContextsInReach(ITypeSymbol? helperReceiver, InvocationExpressionSyntax call,
        SemanticModel model, INamedTypeSymbol caller, CancellationToken ct)
    {
        if (helperReceiver is not null) yield return helperReceiver;
        if (call.Expression is MemberAccessExpressionSyntax ma && model.GetTypeInfo(ma.Expression, ct).Type is { } receiver
            && IsDbContextType(receiver))
            yield return receiver;
        foreach (var arg in call.ArgumentList.Arguments)
            if (model.GetTypeInfo(arg.Expression, ct).Type is { } t && IsDbContextType(t))
                yield return t;
        for (var t = caller; t is not null; t = t.BaseType)
            foreach (var member in t.GetMembers())
            {
                var held = member switch
                {
                    IFieldSymbol f => f.Type,
                    IPropertySymbol p => p.Type,
                    IMethodSymbol { MethodKind: MethodKind.Constructor } c => c.Parameters.Select(p => p.Type).FirstOrDefault(IsDbContextType),
                    _ => null
                };
                if (held is not null && IsDbContextType(held)) yield return held;
            }
    }

    /// <summary>The name of the context's <c>DbSet&lt;entity&gt;</c> property, searching base contexts too; null when it declares none.</summary>
    private static string? DbSetPropertyFor(ITypeSymbol context, ITypeSymbol entity)
    {
        for (var t = context; t is not null; t = t.BaseType)
            foreach (var prop in t.GetMembers().OfType<IPropertySymbol>())
                if (IsDbSetType(prop.Type) && prop.Type is INamedTypeSymbol { TypeArguments: [var set] }
                    && SymbolEqualityComparer.Default.Equals(set, entity))
                    return prop.Name;
        return null;
    }

    /// <summary>
    /// Checks if a type is or inherits from DbContext (by name convention).
    /// Matches types named "DbContext" or whose name ends with "DbContext",
    /// or any type in their inheritance chain matching that pattern.
    /// </summary>
    public static bool IsDbContextType(ITypeSymbol type)
    {
        var current = type;
        while (current != null)
        {
            if (current.Name == "DbContext" || current.Name.EndsWith("DbContext"))
                return true;
            current = current.BaseType;
        }
        return false;
    }

    /// <summary>
    /// Checks if a type is DbSet&lt;T&gt; (by name).
    /// Also matches List&lt;T&gt; for test solutions that stub DbSet with List.
    /// </summary>
    public static bool IsDbSetType(ITypeSymbol type)
    {
        if (type.Name == "DbSet")
            return true;
        if (type is INamedTypeSymbol named && named.ConstructedFrom?.Name == "DbSet")
            return true;
        return false;
    }

    /// <summary>
    /// Gets all types in the solution that have a DbContext constructor parameter.
    /// These are "services" that consume a DbContext.
    /// Skips test projects and types in bin/obj.
    /// </summary>
    public static async Task<List<(INamedTypeSymbol Type, IParameterSymbol DbContextParam)>> FindDbContextConsumersAsync(
        Solution solution, CancellationToken ct)
    {
        var results = new List<(INamedTypeSymbol, IParameterSymbol)>();
        var seen = new HashSet<string>();

        foreach (var project in solution.Projects)
        {
            // Skip test projects
            if (SolutionClassifier.IsTestProject(project))
                continue;

            var compilation = await project.GetCompilationAsync(ct);
            if (compilation is null)
                continue;

            foreach (var type in GetAllTypes(compilation.GlobalNamespace))
            {
                // Skip types not defined in source
                if (!type.Locations.Any(l => l.IsInSource))
                    continue;

                // Dedup across projects
                var key = type.ToDisplayString();
                if (!seen.Add(key))
                    continue;

                foreach (var ctor in type.Constructors)
                {
                    if (ctor.IsImplicitlyDeclared)
                        continue;

                    foreach (var param in ctor.Parameters)
                    {
                        if (IsDbContextType(param.Type))
                        {
                            results.Add((type, param));
                            goto nextType; // Only need to find one DbContext param per type
                        }
                    }
                }
                nextType:;
            }
        }

        return results;
    }

    /// <summary>
    /// Recursively walks all namespaces and collects every named type symbol.
    /// </summary>
    private static IEnumerable<INamedTypeSymbol> GetAllTypes(INamespaceSymbol ns)
    {
        foreach (var member in ns.GetMembers())
        {
            switch (member)
            {
                case INamespaceSymbol childNs:
                    foreach (var type in GetAllTypes(childNs))
                        yield return type;
                    break;

                case INamedTypeSymbol type:
                    yield return type;
                    foreach (var nested in type.GetTypeMembers())
                        yield return nested;
                    break;
            }
        }
    }
}
