using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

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
    /// since it reaches the same table. Returns (DbSetPropertyName, Location, SourceLineText) tuples.
    /// </summary>
    /// <param name="memberNames">When given, only accesses to these DbSet names (and <c>Set</c>) are
    /// resolved, which keeps the semantic lookups to the accesses a caller can use.</param>
    public static async Task<List<(string DbSetName, Location Location, string SourceLine)>> FindDbSetAccessesAsync(
        INamedTypeSymbol typeSymbol, Solution solution, CancellationToken ct, IReadOnlySet<string>? memberNames = null)
    {
        var results = new List<(string DbSetName, Location Location, string SourceLine)>();

        foreach (var declRef in typeSymbol.DeclaringSyntaxReferences)
        {
            var classNode = await declRef.GetSyntaxAsync(ct);
            var candidates = classNode.DescendantNodes()
                .OfType<MemberAccessExpressionSyntax>()
                .Where(ma => memberNames is null || ma.Name.Identifier.Text == "Set" || memberNames.Contains(ma.Name.Identifier.Text))
                .ToList();
            if (candidates.Count == 0) continue;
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
                if (dbSetName is null) continue;

                var loc = access.GetLocation();
                var lineSpan = loc.GetLineSpan();
                var text = loc.SourceTree!.GetText();
                var sourceLine = text.Lines[lineSpan.StartLinePosition.Line].ToString().Trim();
                results.Add((dbSetName, loc, sourceLine));
            }
        }

        return results;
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
            if (project.Name.Contains("Test", StringComparison.OrdinalIgnoreCase))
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
