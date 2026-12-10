using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reforge;

// Pass 2 — dependency use: what a class reaches for, wherever it declares the reach. Charges for
// the coupling a use creates, whether or not the consumer itself is exported.
public sealed partial class SurfaceScoreEngine
{
    /// <summary>
    /// Deliberately NOT gated on <see cref="ClassifiedType.IsExported"/>, unlike the durable-surface
    /// rules. This pass charges for a <b>use</b>, not a declaration: an internal class injecting
    /// another section's repository still forces the assembly reference and still calls across the
    /// boundary. Marking the consumer internal changes nothing about that coupling, so gating here
    /// would have turned "make it internal" into a way to shed the penalty for free — the same
    /// gaming the effective-accessibility rule exists to close. Same reasoning for
    /// writeCapableInterfaceUsedReadOnly and duplicateDbSetOwner.
    /// <para>A dependency is charged once per consumer, wherever the class takes it: a constructor
    /// parameter, a field or property (settable, <c>required</c> or <c>[Inject]</c> included), a
    /// method parameter, a <c>GetService</c> lookup in its body, or a cast or type test that recovers it
    /// from an <c>object</c>. Moving the injection point between these changes nothing about the
    /// coupling, so none of them is cheaper.</para>
    /// <para>An interface belongs to the section of its only production implementation (see
    /// <see cref="AssemblyStructure.HomeAssemblyOf"/>), wherever it is declared: parking a section's
    /// interface in a shared assembly does not make injecting it cheaper. One the caller's own section
    /// declares stays the caller's: it is an extension point the caller consumes.</para>
    /// <para>An interface no classification names is priced by what it publishes: as a full service
    /// when any member writes, as a read interface otherwise. So the charge follows the dependency
    /// through a rename out of every name pattern, and an unnamed read interface costs what a named
    /// one does.</para>
    /// </summary>
    /// <returns>The (consumer section, dependency section) pairs charged, which already price the
    /// project reference between them.</returns>
    private async Task<HashSet<(string From, string To)>> ScoreDependencyUseAsync(
        List<ClassifiedType> classified,
        Dictionary<string, ClassifiedType> typesByDisplay,
        ScoreReport report,
        AssemblyStructure structure,
        Solution solution,
        MethodBehaviourMap behaviour,
        CancellationToken ct)
    {
        var priced = new HashSet<(string From, string To)>(SectionPairComparer.Instance);
        foreach (var c in classified)
        {
            if (c.Type.TypeKind != TypeKind.Class) continue;

            var charged = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in await DependencySourcesAsync(c.Type, solution, ct))
            {
                var depDisplay = SolutionClassifier.TypeKey(DependencyType(source.Type));
                if (!typesByDisplay.TryGetValue(depDisplay, out var dep)) continue;
                if (!charged.Add(depDisplay)) continue;

                // An interface the caller's own section declares stays there: it is the caller's extension point.
                var depGroup = !string.Equals(dep.Group, c.Group, StringComparison.OrdinalIgnoreCase)
                    && structure.HomeAssemblyOf(dep.Type) is { } home
                    && report.SectionByAssembly.TryGetValue(home, out var homeGroup) ? homeGroup : dep.Group;
                // Same-group dependencies don't cost anything (or are zero-weighted).
                var sameGroup = string.Equals(depGroup, c.Group, StringComparison.OrdinalIgnoreCase);

                string? rule = null;
                if (dep.Tags.Contains("repositoryInterface") || dep.Tags.Contains("repositoryImplementation"))
                    rule = sameGroup ? null : "crossSectionRepository";
                else if (dep.Tags.Contains("readServiceInterface"))
                    rule = sameGroup ? "sameSectionReadService" : "crossSectionReadInterface";
                else if (dep.Tags.Contains("fullServiceInterface") || dep.Tags.Contains("applicationService"))
                    // A concrete class is the widest door: every public member, no seam, and the
                    // implementation's own section pinned. It costs more than the interface.
                    rule = sameGroup ? null
                        : dep.Type.TypeKind == TypeKind.Interface ? "crossSectionFullService" : "crossSectionConcreteService";
                else if (!sameGroup)
                    rule = UnclassifiedInterfaceRule(dep, behaviour);
                bool unclassified = rule is not null && dep.Tags.Count == 0;

                if (rule is null) continue;
                var weight = _config.Weight(rule);
                if (weight == 0) continue;

                var (file, line) = LocateMember(source.Location, c);
                var via = (source.Via is null ? "" : $" via {source.Via}") + (unclassified ? " (unclassified interface, priced by what it publishes)" : "");
                AddEntry(report, c.Group, rule, weight, c.Type, file, line,
                    $"{c.Type.Name} <- {source.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}{via}");
                if (!sameGroup) priced.Add((c.Group, depGroup));
            }
        }
        return priced;
    }

    /// <summary>
    /// The dependency rule for an interface no classification names, read off its published members
    /// (base interfaces included): <c>crossSectionFullService</c> when a method writes or a property
    /// can be set, <c>crossSectionReadInterface</c> when it only reads, null when it publishes no
    /// operation at all (a marker) or is not a behavioural interface (a DTO, a controller contract).
    /// </summary>
    private static string? UnclassifiedInterfaceRule(ClassifiedType dep, MethodBehaviourMap behaviour)
    {
        if (dep.Type.TypeKind != TypeKind.Interface || dep.Tags.Count > 0) return null;
        bool any = false;
        foreach (var member in dep.Type.AllInterfaces.Prepend(dep.Type).SelectMany(i => i.GetMembers()))
        {
            if (member.IsStatic || member.DeclaredAccessibility != Accessibility.Public) continue;
            switch (member)
            {
                case IMethodSymbol { MethodKind: MethodKind.Ordinary } m:
                    if (behaviour.IsWrite(m)) return "crossSectionFullService";
                    any = true;
                    break;
                case IPropertySymbol { SetMethod: not null } or IEventSymbol:
                    return "crossSectionFullService";
                case IPropertySymbol:
                    any = true;
                    break;
            }
        }
        return any ? "crossSectionReadInterface" : null;
    }

    /// <summary>A type a class takes a dependency through, and where. <c>Via</c> is null for a constructor parameter.</summary>
    private readonly record struct DependencySource(ITypeSymbol Type, string? Via, Location? Location);

    /// <summary>
    /// Every type <paramref name="type"/> holds or receives as a collaborator, constructor parameters
    /// first: constructor parameters (primary constructors included), fields and properties, then
    /// ordinary method parameters, then the types its own bodies look up, cast to or test for (see
    /// <see cref="BodySourcesAsync"/>). Declared types, not yet unwrapped — see
    /// <see cref="DependencyType"/>.
    /// </summary>
    private static async Task<List<DependencySource>> DependencySourcesAsync(
        INamedTypeSymbol type, Solution solution, CancellationToken ct)
    {
        var sources = InjectedSources(type);
        foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
            if (method.MethodKind == MethodKind.Ordinary && !method.IsImplicitlyDeclared)
                foreach (var p in method.Parameters)
                    sources.Add(new DependencySource(p.Type, $"parameter of {method.Name}", method.Locations.FirstOrDefault(l => l.IsInSource)));
        sources.AddRange(await BodySourcesAsync(type, solution, ct));
        return sources;
    }

    /// <summary>Constructor parameters, then fields and properties: what an instance holds from construction on.</summary>
    private static List<DependencySource> InjectedSources(INamedTypeSymbol type)
    {
        var sources = new List<DependencySource>();
        foreach (var ctor in type.Constructors)
        {
            if (ctor.IsImplicitlyDeclared) continue;
            var loc = ctor.Locations.FirstOrDefault(l => l.IsInSource);
            foreach (var p in ctor.Parameters)
                sources.Add(new DependencySource(p.Type, null, loc));
        }
        foreach (var member in type.GetMembers())
        {
            if (member.IsImplicitlyDeclared) continue;
            var loc = member.Locations.FirstOrDefault(l => l.IsInSource);
            if (member is IFieldSymbol field)
                sources.Add(new DependencySource(field.Type, $"field {field.Name}", loc));
            else if (member is IPropertySymbol { IsIndexer: false } property)
                sources.Add(new DependencySource(property.Type, $"property {property.Name}", loc));
        }
        return sources;
    }

    private static readonly HashSet<string> ServiceLocatorMethods = new(StringComparer.Ordinal) { "GetService", "GetRequiredService" };

    /// <summary>
    /// Dependencies named only inside the type's own bodies: <c>GetService(typeof(T))</c>,
    /// <c>GetService&lt;T&gt;()</c> and <c>GetRequiredService&lt;T&gt;()</c> lookups, and casts, <c>as</c>
    /// and type tests (<c>(T)x</c>, <c>x as T</c>, <c>x is T t</c>). A lookup is the same dependency as
    /// a constructor parameter, only undeclared; holding a collaborator as <c>object</c> and casting it
    /// back at the call is the same dependency with its declaration erased.
    /// </summary>
    private static async Task<List<DependencySource>> BodySourcesAsync(
        INamedTypeSymbol type, Solution solution, CancellationToken ct)
    {
        var sources = new List<DependencySource>();
        foreach (var declRef in type.DeclaringSyntaxReferences)
        {
            if (await declRef.GetSyntaxAsync(ct) is not TypeDeclarationSyntax declaration) continue;
            var named = new List<(TypeSyntax Type, string Via, SyntaxNode At)>();
            foreach (var node in declaration.DescendantNodes(n => n == declaration || n is not BaseTypeDeclarationSyntax))
            {
                switch (node)
                {
                    case InvocationExpressionSyntax inv when ServiceLocatorMethods.Contains(InvokedName(inv.Expression)?.Identifier.Text ?? ""):
                        TypeSyntax? requested = InvokedName(inv.Expression) is GenericNameSyntax { TypeArgumentList.Arguments.Count: 1 } generic
                            ? generic.TypeArgumentList.Arguments[0]
                            : inv.ArgumentList.Arguments.FirstOrDefault()?.Expression is TypeOfExpressionSyntax typeOf ? typeOf.Type : null;
                        if (requested is not null) named.Add((requested, InvokedName(inv.Expression)!.Identifier.Text, inv));
                        break;
                    case CastExpressionSyntax cast:
                        named.Add((cast.Type, "cast", cast));
                        break;
                    case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AsExpression or (int)SyntaxKind.IsExpression, Right: TypeSyntax tested } test:
                        named.Add((tested, "type test", test));
                        break;
                    case DeclarationPatternSyntax pattern:
                        named.Add((pattern.Type, "type test", pattern));
                        break;
                    case TypePatternSyntax pattern:
                        named.Add((pattern.Type, "type test", pattern));
                        break;
                    case RecursivePatternSyntax { Type: { } patternType } pattern:
                        named.Add((patternType, "type test", pattern));
                        break;
                }
            }
            if (named.Count == 0) continue;
            if (solution.GetDocument(declaration.SyntaxTree) is not { } doc) continue;
            if (await doc.GetSemanticModelAsync(ct) is not { } model) continue;

            foreach (var (typeSyntax, via, at) in named)
                if (model.GetTypeInfo(typeSyntax, ct).Type is { } t)
                    sources.Add(new DependencySource(t, via, at.GetLocation()));
        }
        return sources;
    }

    private static SimpleNameSyntax? InvokedName(ExpressionSyntax expression) => expression switch
    {
        MemberAccessExpressionSyntax ma => ma.Name,
        SimpleNameSyntax name => name,
        _ => null,
    };

    /// <summary>
    /// The collaborator a member or parameter of <paramref name="type"/> stands for: the type itself,
    /// or what a wrapper defers or multiplies — <c>Lazy&lt;T&gt;</c>, <c>Func&lt;…, T&gt;</c>,
    /// <c>IEnumerable&lt;T&gt;</c> and its list and collection interfaces, <c>T[]</c>, <c>T?</c>.
    /// Holding a <c>Lazy&lt;IRepository&gt;</c> is holding the repository.
    /// </summary>
    internal static ITypeSymbol DependencyType(ITypeSymbol type)
    {
        while (true)
        {
            if (type is IArrayTypeSymbol array)
                type = array.ElementType;
            else if (type is INamedTypeSymbol { IsGenericType: true } named && IsDependencyWrapper(named.OriginalDefinition))
                type = named.TypeArguments[^1];
            else
                return type.WithNullableAnnotation(NullableAnnotation.None);
        }
    }

    private static bool IsDependencyWrapper(INamedTypeSymbol definition)
    {
        if (definition.SpecialType is SpecialType.System_Nullable_T
            or SpecialType.System_Collections_Generic_IEnumerable_T
            or SpecialType.System_Collections_Generic_IList_T
            or SpecialType.System_Collections_Generic_ICollection_T
            or SpecialType.System_Collections_Generic_IReadOnlyList_T
            or SpecialType.System_Collections_Generic_IReadOnlyCollection_T)
            return true;
        return definition.ContainingNamespace?.ToDisplayString() == "System"
            && (definition is { Name: "Lazy", Arity: 1 } || definition.Name == "Func");
    }

    private sealed class SectionPairComparer : IEqualityComparer<(string From, string To)>
    {
        public static readonly SectionPairComparer Instance = new();
        public bool Equals((string From, string To) x, (string From, string To) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.From, y.From) && StringComparer.OrdinalIgnoreCase.Equals(x.To, y.To);
        public int GetHashCode((string From, string To) p) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(p.From), StringComparer.OrdinalIgnoreCase.GetHashCode(p.To));
    }
}
