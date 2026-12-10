using Microsoft.CodeAnalysis;

namespace Reforge;

// Cross-cutting rules that key off the solution rather than a single type: duplicate DbSet
// owners and interfaces with exactly one implementation.
public sealed partial class SurfaceScoreEngine
{
    /// <summary>
    /// A table belongs to the section that declares its <c>DbSet</c> — i.e. the section of the
    /// declaring <c>DbContext</c>'s assembly. Any class in another section that reads or writes
    /// that DbSet is a second owner. Ownership is read off the model, never off a config map, so
    /// it cannot drift; when a section extracts its own context the ownership moves with it.
    /// </summary>
    private void ScoreDuplicateDbSetOwners(
        List<ClassifiedType> classified,
        Solution solution,
        ScoreReport report,
        CancellationToken ct)
    {
        var weight = _config.Weight("duplicateDbSetOwner");
        if (weight == 0) return;

        var ownerMap = DbSetOwnersByDeclaringContext(classified);
        if (ownerMap.Count == 0) return;

        var alreadyReported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ownedNames = new HashSet<string>(ownerMap.Keys, StringComparer.Ordinal);

        foreach (var c in classified)
        {
            if (c.Type.TypeKind != TypeKind.Class) continue;

            // Wherever the class holds the context — field, property, constructor or primary
            // constructor parameter, local — only an access to an owned table's name can charge.
            var accesses = DbContextAnalyzer.FindDbSetAccessesAsync(c.Type, solution, ct, ownedNames).GetAwaiter().GetResult();
            var distinct = accesses.Select(a => a.DbSetName).Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var dbSet in distinct)
            {
                if (!ownerMap.TryGetValue(dbSet, out var owner)) continue;
                if (string.Equals(owner, c.Group, StringComparison.OrdinalIgnoreCase)) continue;

                var key = $"{c.Type.ToDisplayString()}|{dbSet}";
                if (!alreadyReported.Add(key)) continue;

                AddEntry(report, c.Group, "duplicateDbSetOwner", weight, c.Type, c.File, c.Line,
                    $"{c.Type.Name} touches {dbSet} (owned by {owner})");
                report.DuplicateOwners.Add($"{c.Type.ToDisplayString()} touches {dbSet} (owner: {owner})");
            }
        }
    }

    /// <summary>
    /// DbSet property name -> owning section, derived from every source-declared DbContext. When
    /// two contexts in different sections expose the same DbSet name the table has no single owner,
    /// so it is dropped rather than attributed to whichever context was enumerated first.
    /// </summary>
    private static Dictionary<string, string> DbSetOwnersByDeclaringContext(List<ClassifiedType> classified)
    {
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var contested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var c in classified)
        {
            if (c.Type.TypeKind != TypeKind.Class) continue;
            if (!DbContextAnalyzer.IsDbContextType(c.Type)) continue;

            foreach (var member in c.Type.GetMembers())
            {
                if (member is not IPropertySymbol prop) continue;
                if (!DbContextAnalyzer.IsDbSetType(prop.Type)) continue;

                if (owners.TryGetValue(prop.Name, out var existing)
                    && !string.Equals(existing, c.Group, StringComparison.OrdinalIgnoreCase))
                {
                    contested.Add(prop.Name);
                    continue;
                }
                owners[prop.Name] = c.Group;
            }
        }

        foreach (var name in contested) owners.Remove(name);
        return owners;
    }

    private void ScoreOneImplementationInterfaces(List<ClassifiedType> classified, ScoreReport report,
        MethodBehaviourMap behaviour)
    {
        var weight = _config.Weight("oneImplementationInterface");
        if (weight == 0) return;

        // For every classified interface, count the classes that implement it: classified ones,
        // and private nested ones, which are not corpus but implement the interface all the same.
        var interfaces = classified.Where(c => c.Type.TypeKind == TypeKind.Interface).ToList();
        var classes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var c in classified)
            foreach (var t in NestedTypesAndSelf(c.Type))
                if (t.TypeKind == TypeKind.Class) classes.Add(t);
        if (interfaces.Count == 0 || classes.Count == 0) return;

        foreach (var iface in interfaces)
        {
            // An internal interface with one implementation is an implementation choice, not a
            // published abstraction nobody varies.
            if (!iface.IsExported) continue;
            // An interface another assembly binds to is the section's door, which is what an
            // exported interface is for: one implementation behind it is the intended shape.
            if (behaviour.IsUsedExternally(iface.Type)) continue;

            int implCount = 0;
            INamedTypeSymbol? singleImpl = null;
            foreach (var cls in classes)
            {
                // By definition: a closed IStore<string> implements the generic IStore<T>.
                if (cls.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, iface.Type.OriginalDefinition)))
                {
                    implCount++;
                    singleImpl = cls;
                    if (implCount > 1) break;
                }
            }
            if (implCount == 1 && singleImpl is not null)
            {
                AddEntry(report, iface.Group, "oneImplementationInterface", weight, iface.Type, iface.File, iface.Line,
                    $"only {singleImpl.Name} implements {iface.Type.Name}");
            }
        }
    }

    private static IEnumerable<INamedTypeSymbol> NestedTypesAndSelf(INamedTypeSymbol type)
        => type.GetTypeMembers().SelectMany(NestedTypesAndSelf).Prepend(type);
}
