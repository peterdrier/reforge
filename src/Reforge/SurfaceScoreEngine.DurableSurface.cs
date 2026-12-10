using Microsoft.CodeAnalysis;

namespace Reforge;

// Pass 1 — durable surface: what an assembly exports and therefore cannot change without
// breaking a consumer. DTO members, service/repository interface methods, controller actions.
public sealed partial class SurfaceScoreEngine
{
    private void ScoreDurableSurface(List<ClassifiedType> classified, ScoreReport report,
        HashSet<string> analyzedAssemblies, MethodBehaviourMap behaviour)
    {
        // Types that get their own ScoreDtoSurface call. A DTO deriving from another scored DTO
        // must not be charged for the base's properties as well — the base already pays for them.
        var scoredDtos = new HashSet<string>(
            classified
                .Where(x => x.IsExported && x.Tags.Contains("dto") && LooksLikeDataCarrier(x.Type, analyzedAssemblies))
                .Select(x => SolutionClassifier.TypeKey(x.Type.OriginalDefinition)),
            StringComparer.Ordinal);

        foreach (var c in classified)
        {
            // Durable surface is what the assembly exports. An internal type's members cannot be
            // called from another section, so they are not API — no consumer can be broken by
            // changing them. Their implementation still scores on the implementation-shape axis.
            if (!c.IsExported) continue;
            // Nobody can withdraw surface nobody wrote: a type, or a member below, declared only in
            // generated files (a source generator's half of a partial type, say) is not charged.
            if (GeneratedCode.IsGenerated(c.Type)) continue;

            if (c.Tags.Contains("dto") && LooksLikeDataCarrier(c.Type, analyzedAssemblies))
                ScoreDtoSurface(c, report, scoredDtos, analyzedAssemblies);

            if (c.Tags.Contains("repositoryInterface"))
            {
                AddEntry(report, c.Group, "newRepositoryInterface",
                    _config.Weight("newRepositoryInterface"), c.Type, c.File, c.Line, null);
                ScoreInterfaceMethods(c, "repositoryInterfaceMethod", report);
            }
            else if (c.Tags.Contains("repositoryImplementation"))
            {
                AddEntry(report, c.Group, "newRepositoryImplementation",
                    _config.Weight("newRepositoryImplementation"), c.Type, c.File, c.Line, null);
                ScorePublicMethods(c, "repositoryImplementationMethod", report);
            }
            else if (c.Tags.Contains("controller"))
                ScoreControllerActions(c, report);
            else if (c.Tags.Contains("backgroundJob"))
                AddEntry(report, c.Group, "backgroundJob",
                    _config.Weight("backgroundJob"), c.Type, c.File, c.Line, null);
            else if (!c.Tags.Contains("dto") || !LooksLikeDataCarrier(c.Type, analyzedAssemblies))
                ScoreExportedMethods(c, report, behaviour, analyzedAssemblies);
        }
    }

    /// <summary>
    /// Charges every public method an exported type publishes, priced by what the method does
    /// rather than what its type is called: <c>exportedWriteMethod</c> when it mutates state
    /// (decided per <see cref="MethodBehaviourMap"/>, following calls), <c>exportedReadMethod</c>
    /// otherwise, and <c>exportedUnusedExternally</c> on top when no other production assembly
    /// names it. The last is the cheapest surface there is to withdraw: make it internal and
    /// every charge on it goes away, which is the edit the rule exists to prompt.
    /// </summary>
    /// <remarks>
    /// Applies to any exported class or interface that is not a data carrier and has no role rule
    /// of its own (repositories, controllers and background jobs keep theirs). An operation is
    /// priced once: a class method implementing a member of an exported interface in the solution
    /// does not pay the read or write price again, since the interface already does. It still pays
    /// <c>exportedUnusedExternally</c> when nothing outside names it, because a public class is a
    /// second door to the same operation and making it internal is the fix.
    /// </remarks>
    private void ScoreExportedMethods(ClassifiedType c, ScoreReport report, MethodBehaviourMap behaviour,
        HashSet<string> analyzedAssemblies)
    {
        var readWeight = _config.Weight("exportedReadMethod");
        var writeWeight = _config.Weight("exportedWriteMethod");
        var unusedWeight = UnusedExternallyWeight;
        bool publishesWrite = false;

        foreach (var m in MethodBehaviourAnalyzer.CorpusMethods(c.Type))
        {
            // Interface members are implicitly public, but C# 8 allows private/internal ones —
            // those are implementation detail of the interface, not part of what it exports.
            if (m.DeclaredAccessibility != Accessibility.Public) continue;
            if (GeneratedCode.IsGenerated(m)) continue;

            var loc = m.Locations.FirstOrDefault(l => l.IsInSource);
            var (file, line) = LocateMember(loc, c);

            bool write = behaviour.IsWrite(m);
            publishesWrite |= write;
            if (!ImplementsExportedInterfaceMember(c.Type, m, analyzedAssemblies))
                AddEntry(report, c.Group, write ? "exportedWriteMethod" : "exportedReadMethod",
                    write ? writeWeight : readWeight, m, file, line, m.Name);

            if (!behaviour.IsUsedExternally(m))
                AddEntry(report, c.Group, "exportedUnusedExternally", unusedWeight, m, file, line,
                    $"{m.Name}: no other production assembly names it");
        }

        // Reported, not scored: the interfaces through which a section publishes mutation.
        if (publishesWrite && c.Type.TypeKind == TypeKind.Interface)
        {
            if (!report.PublicWriteSurface.TryGetValue(c.Group, out var published))
                report.PublicWriteSurface[c.Group] = published = new List<string>();
            published.Add(c.Type.Name);
        }
    }

    /// <summary>
    /// What an exported method nothing else in the solution names pays on top of its own charge:
    /// nothing in library mode, where its consumers are outside the solution.
    /// </summary>
    private int UnusedExternallyWeight => _config.LibraryMode ? 0 : _config.Weight("exportedUnusedExternally");

    /// <summary>
    /// Whether an exported interface in the solution already pays for <paramref name="m"/>. A generated
    /// interface or member pays nothing (see <see cref="ScoreDurableSurface"/>), so the handwritten
    /// implementation is the operation's only price.
    /// </summary>
    private static bool ImplementsExportedInterfaceMember(INamedTypeSymbol type, IMethodSymbol m,
        HashSet<string> analyzedAssemblies)
    {
        if (type.TypeKind == TypeKind.Interface) return false;
        foreach (var iface in type.AllInterfaces)
        {
            if (!SurfaceVisibility.IsExported(iface) || !IsInAnalyzedSolution(iface, analyzedAssemblies)) continue;
            if (GeneratedCode.IsGenerated(iface.OriginalDefinition)) continue;
            foreach (var im in iface.GetMembers())
                if (SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(im), m)
                    && !GeneratedCode.IsGenerated(im.OriginalDefinition))
                    return true;
        }
        return false;
    }

    /// <summary>
    /// Charges a DTO's published shape: the type itself, and every public property a consumer can
    /// read off it — declared on the type or <b>inherited</b>.
    /// </summary>
    /// <remarks>
    /// Inherited properties are charged because they are published just as surely as declared ones,
    /// and scoring only <c>GetMembers()</c> (which does not return inherited members) made the
    /// charge avoidable by moving the properties up to a base class whose name matches no DTO
    /// pattern. Nothing about the exported shape changes under that edit — see issue #29 (3b).
    /// <para>
    /// The walk stops at three places, each for its own reason: at <c>object</c>; at the first base
    /// declared outside the solution, because a framework base's properties are not this section's
    /// surface to withdraw; and at a base that is itself a separately scored DTO, which already
    /// pays for its own properties. A property redeclared in a derived type is charged once.
    /// </para>
    /// </remarks>
    private void ScoreDtoSurface(ClassifiedType c, ScoreReport report, HashSet<string> scoredDtos,
        HashSet<string> analyzedAssemblies)
    {
        AddEntry(report, c.Group, "publicDtoType", _config.Weight("publicDtoType"), c.Type, c.File, c.Line, null);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (INamedTypeSymbol? t = c.Type; t is not null; t = t.BaseType)
        {
            if (!ReferenceEquals(t, c.Type))
            {
                if (t.SpecialType == SpecialType.System_Object) break;
                if (!IsInAnalyzedSolution(t, analyzedAssemblies)) break;
                // OriginalDefinition: a constructed generic base (`BaseResponse<int>`) has a
                // different display string from the declaration the set was built from
                // (`BaseResponse<T>`), so querying with the constructed form misses and the
                // derived DTO pays a second time for properties the base already paid for.
                if (scoredDtos.Contains(SolutionClassifier.TypeKey(t.OriginalDefinition))) break;
            }

            foreach (var member in t.GetMembers())
            {
                if (member is not IPropertySymbol prop) continue;
                if (prop.DeclaredAccessibility != Accessibility.Public) continue;
                if (GeneratedCode.IsGenerated(prop)) continue;
                // Keyed on the signature, not the name. Indexer overloads (`this[int]`,
                // `this[string]`) are all named `Item`, and they are distinct published
                // properties — a name-only key would charge only the first. Ordinary properties
                // have no parameters, so an override or `new` declaration still collapses.
                if (!seen.Add(PropertyKey(prop))) continue;

                var loc = prop.Locations.FirstOrDefault(l => l.IsInSource);
                var (file, line) = LocateMember(loc, c);

                var (rule, weight) = ClassifyDtoProperty(prop, analyzedAssemblies);
                var detail = prop.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
                // Name the base so a reader is not left wondering why a type is charged for a
                // property its own declaration does not contain.
                if (!ReferenceEquals(t, c.Type)) detail += $" (inherited from {t.Name})";
                AddEntry(report, c.Group, rule, weight, prop, file, line, detail);
            }
        }
    }

    /// <summary>
    /// Whether a type belongs to the analysed solution, decided by declaring assembly rather than
    /// by source location. The two agree only for the common project layout — see the comment where
    /// the set is built in <see cref="ScoreAsync"/>.
    /// </summary>
    private static bool IsInAnalyzedSolution(ISymbol t, HashSet<string> analyzedAssemblies) =>
        t.ContainingAssembly?.Name is { } name && analyzedAssemblies.Contains(name);

    /// <summary>
    /// Identity of a published property for de-duplication across a base chain: its name plus, for
    /// an indexer, its parameter types. A derived declaration shadowing or overriding a base one
    /// collapses; two indexer overloads do not.
    /// </summary>
    private static string PropertyKey(IPropertySymbol prop) =>
        prop.Parameters.Length == 0
            ? prop.Name
            : $"{prop.Name}({string.Join(",", prop.Parameters.Select(p => p.Type.ToDisplayString()))})";

    private (string Rule, int Weight) ClassifyDtoProperty(IPropertySymbol prop, HashSet<string> analyzedAssemblies)
    {
        var t = prop.Type;
        if (IsCollectionType(t))
            return ("dtoCollectionProperty", _config.Weight("dtoCollectionProperty"));
        if (IsNestedDtoType(t, analyzedAssemblies))
            return ("dtoNestedProperty", _config.Weight("dtoNestedProperty"));
        return ("dtoScalarProperty", _config.Weight("dtoScalarProperty"));
    }

    private static bool IsCollectionType(ITypeSymbol t)
    {
        if (t is IArrayTypeSymbol) return true;
        if (t is INamedTypeSymbol n)
        {
            var n2 = n.OriginalDefinition.ToDisplayString();
            return n2.StartsWith("System.Collections.Generic.", StringComparison.Ordinal)
                || n2 == "System.Collections.IEnumerable"
                || n2.StartsWith("System.Collections.Immutable.", StringComparison.Ordinal);
        }
        return false;
    }

    private static bool IsNestedDtoType(ITypeSymbol t, HashSet<string> analyzedAssemblies)
    {
        if (t.SpecialType != SpecialType.None) return false;
        if (t.TypeKind != TypeKind.Class && t.TypeKind != TypeKind.Struct) return false;
        if (t.ContainingNamespace?.ToDisplayString().StartsWith("System", StringComparison.Ordinal) == true) return false;
        // Same boundary as the base-chain walks, for the same reason: a solution type reached
        // through a compiled DLL reference has no source location, and treating it as foreign
        // would price a nested DTO property (3) as a scalar one (1).
        if (!IsInAnalyzedSolution(t, analyzedAssemblies)) return false;
        return true;
    }

    /// <summary>
    /// Whether a type is a pure data carrier: carried data, and nothing a consumer can invoke.
    /// A type only counts as a DTO if it carries data and no behaviour, which keeps static
    /// command-registration classes and services that happen to match a name pattern out of the
    /// DTO score.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Stated as an <b>allowlist</b> — is every member carried data, or invisible to a consumer? —
    /// rather than as a list of behaviour shapes to reject. The reject-list framing loses, and lost
    /// here four times in a row: ordinary methods, then inherited events, then non-abstract default
    /// interface methods, then explicit interface implementations (which Roslyn reports as
    /// <c>private</c> while anyone who casts can call them). Each miss silently published a
    /// behavioural type as DTO surface. Asking the closed question instead means an unrecognised
    /// member shape disqualifies by default, so the next one nobody thought of fails safe.
    /// <see cref="CanonicalReadDtoSet.IsCarriedData"/> and
    /// <see cref="CanonicalReadDtoSet.IsInvisibleToConsumers"/> are the shared answer.
    /// </para>
    /// <para>
    /// <c>countIndexersAsData</c> is the one difference from the shared predicate: an indexer is not
    /// a nameable inventory path, but <see cref="ScoreDtoSurface"/> charges indexers, so a type whose
    /// only properties are indexers would otherwise score nothing at all.
    /// </para>
    /// </remarks>
    private static bool LooksLikeDataCarrier(INamedTypeSymbol type, HashSet<string> analyzedAssemblies)
        => CanonicalReadDtoSet.IsDataCarrier(type, analyzedAssemblies, countIndexersAsData: true);

    private void ScoreInterfaceMethods(ClassifiedType c, string ruleKey, ScoreReport report)
    {
        var weight = _config.Weight(ruleKey);
        foreach (var member in c.Type.GetMembers())
        {
            if (member is not IMethodSymbol m) continue;
            if (m.MethodKind != MethodKind.Ordinary) continue;
            if (m.AssociatedSymbol is not null) continue;
            if (m.IsImplicitlyDeclared) continue;
            // Interface members are implicitly public, but C# 8 allows private/internal ones —
            // those are implementation detail of the interface, not part of what it exports.
            if (m.DeclaredAccessibility != Accessibility.Public) continue;
            if (GeneratedCode.IsGenerated(m)) continue;

            var loc = m.Locations.FirstOrDefault(l => l.IsInSource);
            var (file, line) = LocateMember(loc, c);
            AddEntry(report, c.Group, ruleKey, weight, m, file, line, m.Name);
        }
    }

    private void ScorePublicMethods(ClassifiedType c, string ruleKey, ScoreReport report)
    {
        var weight = _config.Weight(ruleKey);
        foreach (var member in c.Type.GetMembers())
        {
            if (member is not IMethodSymbol m) continue;
            if (m.MethodKind != MethodKind.Ordinary) continue;
            if (m.AssociatedSymbol is not null) continue;
            if (m.IsImplicitlyDeclared) continue;
            if (m.DeclaredAccessibility != Accessibility.Public) continue;
            if (GeneratedCode.IsGenerated(m)) continue;

            var loc = m.Locations.FirstOrDefault(l => l.IsInSource);
            var (file, line) = LocateMember(loc, c);
            AddEntry(report, c.Group, ruleKey, weight, m, file, line, m.Name);
        }
    }

    private void ScoreControllerActions(ClassifiedType c, ScoreReport report)
    {
        var weight = _config.Weight("controllerAction");
        foreach (var member in c.Type.GetMembers())
        {
            if (member is not IMethodSymbol m) continue;
            if (m.MethodKind != MethodKind.Ordinary) continue;
            if (m.DeclaredAccessibility != Accessibility.Public) continue;
            if (m.IsImplicitlyDeclared) continue;
            if (GeneratedCode.IsGenerated(m)) continue;

            var loc = m.Locations.FirstOrDefault(l => l.IsInSource);
            var (file, line) = LocateMember(loc, c);
            AddEntry(report, c.Group, "controllerAction", weight, m, file, line, m.Name);
        }
    }
}
