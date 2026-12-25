using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reforge;

// Cross-cutting rules that key off the solution rather than a single type: duplicate DbSet
// owners and interfaces with exactly one implementation that varies.
public sealed partial class SurfaceScoreEngine
{
    /// <summary>
    /// A table belongs to the section that declares its <c>DbSet</c> — i.e. the section of the
    /// declaring <c>DbContext</c>'s assembly. Any class in another section that reads or writes
    /// that DbSet, or holds it (a <c>DbSet&lt;TEntity&gt;</c> field, property or parameter), is a second
    /// owner. Ownership is read off the model, never off a config map, so it cannot drift; when a
    /// section extracts its own context the ownership moves with it.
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
        var tableByEntity = DbSetNamesByEntity(classified, ownerMap);

        foreach (var c in classified)
        {
            if (c.Type.TypeKind != TypeKind.Class) continue;

            // Wherever the class holds the context — field, property, constructor or primary
            // constructor parameter, local — only an access to an owned table's name can charge.
            var accesses = DbContextAnalyzer.FindDbSetAccessesAsync(c.Type, solution, ct, ownedNames).GetAwaiter().GetResult();
            var distinct = accesses.Select(a => a.DbSetName).Concat(HeldTables(c.Type, tableByEntity))
                .Distinct(StringComparer.OrdinalIgnoreCase);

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
                if (member is not IPropertySymbol prop || GeneratedCode.IsGenerated(prop)) continue;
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

    /// <summary>
    /// Entity type -> the owned DbSet property that holds it. An entity two contexts expose under
    /// different names has no single table, so it is dropped, as a contested name is.
    /// </summary>
    private static Dictionary<string, string> DbSetNamesByEntity(List<ClassifiedType> classified, Dictionary<string, string> ownerMap)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var contested = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in classified)
        {
            if (c.Type.TypeKind != TypeKind.Class || !DbContextAnalyzer.IsDbContextType(c.Type)) continue;
            foreach (var prop in c.Type.GetMembers().OfType<IPropertySymbol>())
            {
                if (!ownerMap.ContainsKey(prop.Name) || DbSetEntity(prop.Type) is not { } entity) continue;
                var key = SolutionClassifier.TypeKey(entity);
                if (names.TryGetValue(key, out var existing) && !string.Equals(existing, prop.Name, StringComparison.OrdinalIgnoreCase))
                    contested.Add(key);
                else
                    names[key] = prop.Name;
            }
        }
        foreach (var key in contested) names.Remove(key);
        return names;
    }

    /// <summary>
    /// The owned tables a class holds as a <c>DbSet&lt;TEntity&gt;</c> field, property or constructor
    /// or method parameter. Taking the table instead of the context is the same second owner, so
    /// holding it costs what reading it through the context does. A context declaring a table is
    /// its owner, not a holder.
    /// </summary>
    private static IEnumerable<string> HeldTables(INamedTypeSymbol type, Dictionary<string, string> tableByEntity)
    {
        if (tableByEntity.Count == 0 || DbContextAnalyzer.IsDbContextType(type)) yield break;
        foreach (var member in type.GetMembers())
        {
            if (member.IsImplicitlyDeclared && member is not IMethodSymbol { MethodKind: MethodKind.Constructor }) continue;
            if (GeneratedCode.IsGenerated(member)) continue;
            var held = member switch
            {
                IFieldSymbol f => [f.Type],
                IPropertySymbol { IsIndexer: false } p => [p.Type],
                IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.Ordinary } m => m.Parameters.Select(p => p.Type),
                _ => Enumerable.Empty<ITypeSymbol>()
            };
            foreach (var t in held)
                if (DbSetEntity(t) is { } entity && tableByEntity.TryGetValue(SolutionClassifier.TypeKey(entity), out var name))
                    yield return name;
        }
    }

    private static ITypeSymbol? DbSetEntity(ITypeSymbol type)
        => DbContextAnalyzer.IsDbSetType(type) && type is INamedTypeSymbol { TypeArguments: [var entity] } ? entity : null;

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
                if (t.TypeKind == TypeKind.Class && !GeneratedCode.IsGenerated(t)) classes.Add(t);
        if (interfaces.Count == 0 || classes.Count == 0) return;
        var productionCompilations = new Lazy<IReadOnlyList<Compilation>>(() => classified
            .Select(c => (c.Type.ContainingAssembly as ISourceAssemblySymbol)?.Compilation)
            .OfType<Compilation>()
            .Distinct()
            .ToList());

        foreach (var iface in interfaces)
        {
            // An internal interface with one implementation is an implementation choice, not a
            // published abstraction nobody varies.
            if (!iface.IsExported) continue;
            // An interface another assembly binds to is the section's door, which is what an
            // exported interface is for: one implementation behind it is the intended shape.
            if (behaviour.IsUsedExternally(iface.Type)) continue;

            // By definition: a closed IStore<string> implements the generic IStore<T>.
            var implementations = classes
                .Where(cls => cls.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, iface.Type.OriginalDefinition)))
                .ToList();
            if (implementations.Count == 0) continue;
            // A stub nothing constructs or registers is not variation: it adds a class, not a choice.
            var varying = implementations.Count == 1
                ? implementations
                : implementations.Where(cls => !IsUnusedStub(cls, productionCompilations.Value)).ToList();
            if (varying.Count > 1) continue;

            var only = varying.FirstOrDefault() ?? implementations[0];
            var stubs = implementations.Count > 1 ? "; the others are stubs nothing constructs" : "";
            AddEntry(report, iface.Group, "oneImplementationInterface", weight, iface.Type, iface.File, iface.Line,
                $"only {only.Name} implements {iface.Type.Name}{stubs}");
        }
    }

    /// <summary>
    /// An implementation whose every member does nothing — an empty body, a constant, a default, a
    /// framework static such as <c>DateTime.UnixEpoch</c>, or a throw — and that no production code
    /// names outside its own declaration, so nothing can construct, register or derive from it.
    /// </summary>
    private static bool IsUnusedStub(INamedTypeSymbol cls, IReadOnlyList<Compilation> production)
    {
        var inert = new Inert(production);
        if (cls.BaseType is { SpecialType: not SpecialType.System_Object }) return false;
        if (cls.ContainingAssembly is not ISourceAssemblySymbol { Compilation: var compilation }) return false;
        foreach (var member in cls.GetMembers())
        {
            if (member.IsImplicitlyDeclared || GeneratedCode.IsGenerated(member)) continue;
            if (member is IFieldSymbol or IPropertySymbol) continue;
            if (member is not IMethodSymbol m) return false;
            foreach (var r in m.DeclaringSyntaxReferences)
            {
                if (!compilation.ContainsSyntaxTree(r.SyntaxTree)) return false;
                if (!DoesNothing(r.GetSyntax(), compilation.GetSemanticModel(r.SyntaxTree), inert)) return false;
            }
        }
        return InitializersAreConstant(cls, inert) && !IsNamedOutsideItself(cls, production);
    }

    /// <summary>What one inertness check carries: where initializers can be read, and the types already being checked.</summary>
    private sealed record Inert(IReadOnlyList<Compilation> Production)
    {
        public HashSet<INamedTypeSymbol> Constructing { get; } = new(SymbolEqualityComparer.Default);
    }

    private static bool InitializersAreConstant(INamedTypeSymbol type, Inert inert)
    {
        foreach (var member in type.GetMembers())
        {
            if (member is not (IFieldSymbol or IPropertySymbol or IEventSymbol)
                || member.IsImplicitlyDeclared || GeneratedCode.IsGenerated(member)) continue;
            foreach (var r in member.DeclaringSyntaxReferences)
            {
                if (inert.Production.FirstOrDefault(c => c.ContainsSyntaxTree(r.SyntaxTree)) is not { } compilation) return false;
                var init = r.GetSyntax() switch
                {
                    PropertyDeclarationSyntax p => p.Initializer?.Value,
                    VariableDeclaratorSyntax v => v.Initializer?.Value,
                    _ => null
                };
                if (init is not null && !IsConstantValue(init, compilation.GetSemanticModel(r.SyntaxTree), inert))
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Whether <c>new T()</c> on a source type runs nothing: <c>T</c> and every base are source, declare no
    /// parameterless or static constructor, and initialize their members with constant values only.
    /// </summary>
    private static bool ConstructsInertly(INamedTypeSymbol type, Inert inert)
    {
        for (var t = type; t is { SpecialType: not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum) }; t = t.BaseType)
        {
            if (!t.Locations.Any(l => l.IsInSource)
                || t.InstanceConstructors.Any(c => c.Parameters.Length == 0 && !c.IsImplicitlyDeclared)
                || t.StaticConstructors.Any(c => !c.IsImplicitlyDeclared))
                return false;
            // A type already on the path is being checked further up: `static readonly T Empty = new();`.
            if (inert.Constructing.Add(t.OriginalDefinition) && !InitializersAreConstant(t, inert))
                return false;
        }
        return true;
    }

    private static bool DoesNothing(SyntaxNode declaration, SemanticModel model, Inert inert)
    {
        var (block, arrow) = declaration switch
        {
            BaseMethodDeclarationSyntax m => (m.Body, m.ExpressionBody),
            AccessorDeclarationSyntax a => (a.Body, a.ExpressionBody),
            ArrowExpressionClauseSyntax e => (null, e),
            _ => (null, null)
        };
        if (arrow is not null) return IsConstantValue(arrow.Expression, model, inert);
        if (block is null) return declaration is AccessorDeclarationSyntax;
        return block.Statements.All(st => st switch
        {
            ReturnStatementSyntax { Expression: null } => true,
            ReturnStatementSyntax ret => IsConstantValue(ret.Expression, model, inert),
            ThrowStatementSyntax => true,
            _ => false
        });
    }

    /// <summary>
    /// A value that ignores the instance, the arguments and the moment: a literal, a default, a throw,
    /// an empty construction, a framework constant or <c>static readonly</c> field
    /// (<c>DateTime.UnixEpoch</c>), or a framework empty value (<c>Task.CompletedTask</c>,
    /// <c>Array.Empty&lt;T&gt;()</c>, <c>Task.FromResult(0)</c>). <c>DateTime.UtcNow</c> is not one.
    /// </summary>
    private static bool IsConstantValue(ExpressionSyntax e, SemanticModel model, Inert inert) => e switch
    {
        LiteralExpressionSyntax or DefaultExpressionSyntax or ThrowExpressionSyntax => true,
        ParenthesizedExpressionSyntax p => IsConstantValue(p.Expression, model, inert),
        CastExpressionSyntax c => IsConstantValue(c.Expression, model, inert),
        PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } n => IsConstantValue(n.Operand, model, inert),
        BaseObjectCreationExpressionSyntax oc => IsConstantConstruction(oc, model, inert),
        InvocationExpressionSyntax inv => model.GetSymbolInfo(inv).Symbol is IMethodSymbol { IsStatic: true, Name: "Empty" or "FromResult" } m
            && !m.Locations.Any(l => l.IsInSource)
            && inv.ArgumentList.Arguments.All(a => IsConstantValue(a.Expression, model, inert)),
        IdentifierNameSyntax or MemberAccessExpressionSyntax => model.GetSymbolInfo(e).Symbol switch
        {
            IFieldSymbol { IsConst: true } => true,
            IFieldSymbol { IsStatic: true, IsReadOnly: true } f => !f.Locations.Any(l => l.IsInSource),
            IPropertySymbol { IsStatic: true, Name: "Empty" or "CompletedTask" } p => !p.Locations.Any(l => l.IsInSource),
            _ => false
        },
        _ => false
    };

    /// <summary>
    /// Whether <c>new T(...)</c> constructs a known inert value (primitive/value type in
    /// <c>System</c>, <c>object</c>, empty standard collection, or a source type that <see cref="ConstructsInertly"/>)
    /// rather than an effectful external type such as <c>FileStream</c>.
    /// </summary>
    private static bool IsConstantConstruction(BaseObjectCreationExpressionSyntax oc, SemanticModel model, Inert inert)
    {
        if (oc.Initializer is not null) return false;
        var args = oc.ArgumentList?.Arguments;
        if (args is not null && !args.Value.All(a => IsConstantValue(a.Expression, model, inert))) return false;
        if (model.GetTypeInfo(oc).Type is not INamedTypeSymbol type) return false;

        if (type.SpecialType == SpecialType.System_Object) return true;
        var ns = type.ContainingNamespace?.ToDisplayString();
        if (type.IsValueType && ns == "System" && !type.Locations.Any(l => l.IsInSource))
            return true;
        if (ns == "System.Collections.Generic" && (args is null || args.Value.Count == 0))
            return true;
        if (type.Locations.Any(l => l.IsInSource) && (args is null || args.Value.Count == 0))
            return ConstructsInertly(type, inert);
        return false;
    }

    /// <summary>Whether any production syntax outside the type's own declaration names it: a construction, a registration, a base list, a <c>typeof</c>.</summary>
    private static bool IsNamedOutsideItself(INamedTypeSymbol cls, IReadOnlyList<Compilation> production)
    {
        var own = cls.DeclaringSyntaxReferences.Select(r => (r.SyntaxTree.FilePath, r.Span)).ToList();
        var key = SolutionClassifier.TypeKey(cls.OriginalDefinition);
        foreach (var compilation in production)
            foreach (var tree in compilation.SyntaxTrees)
            {
                SemanticModel? model = null;
                foreach (var name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
                {
                    if (name.Identifier.Text != cls.Name) continue;
                    if (own.Any(o => o.FilePath == tree.FilePath && o.Span.Contains(name.Span))) continue;
                    model ??= compilation.GetSemanticModel(tree);
                    var symbol = model.GetSymbolInfo(name).Symbol;
                    var named = symbol as INamedTypeSymbol ?? (symbol as IMethodSymbol)?.ContainingType;
                    if (named is not null && SolutionClassifier.TypeKey(named.OriginalDefinition) == key) return true;
                }
            }
        return false;
    }

    private static IEnumerable<INamedTypeSymbol> NestedTypesAndSelf(INamedTypeSymbol type)
        => type.GetTypeMembers().SelectMany(NestedTypesAndSelf).Prepend(type);
}
