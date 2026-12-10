namespace Reforge;

/// <summary>
/// One-sentence factual description of each surface-score rule. Surfaced in the
/// report (filtered to only rules that fired) so AI agents and human readers can
/// understand what each rule key represents without consulting external docs.
///
/// Descriptions intentionally state WHAT triggers the rule, not WHAT TO DO about it.
/// Refactoring is the agent's judgement call — generic advice would be followed too
/// blindly and miss the point of the finding. The one exception is the per-entry
/// <c>detail</c> field, which can carry concrete remediation hints (e.g. the read
/// interface to swap to) because those derive from the specific symbol pair, not
/// from generic guidance.
/// </summary>
public static class SurfaceScoreRuleGlossary
{
    public static readonly IReadOnlyDictionary<string, string> Descriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        // Durable surface
        ["dtoScalarProperty"] = "A public scalar property on a type classified as a DTO.",
        ["dtoCollectionProperty"] = "A public collection-typed property on a DTO.",
        ["dtoNestedProperty"] = "A public property on a DTO whose type is another non-primitive (often another DTO).",
        ["publicDtoType"] = "A public type classified as a DTO with at least one public property and no business-logic methods.",
        ["exportedReadMethod"] = "A public method on an exported class or interface that reads: no persistence commit in its body or in any corpus method it calls, and it returns data.",
        ["exportedWriteMethod"] = "A public method on an exported class or interface that writes: its body or a corpus method it calls commits persistent state (through private helpers and interface calls too), it changes its own type's state (assigns a field or property, or calls Add/Remove/Clear and the like on one), or it is command-shaped (returns no data) and not a pure guard that only throws. An interface method takes the verdict of its implementations.",
        ["exportedUnusedExternally"] = "A public method on an exported type that no other production assembly names in source; the cheapest fix is to make it internal, which also clears its exported charge.",
        ["repositoryInterfaceMethod"] = "A method declared on a repository interface.",
        ["repositoryImplementationMethod"] = "A public method on a repository implementation class.",
        ["newRepositoryInterface"] = "A repository interface type — each is durable infrastructure surface.",
        ["newRepositoryImplementation"] = "A repository implementation class.",
        ["controllerAction"] = "A public action method on a controller.",
        ["backgroundJob"] = "A background job, hosted service, or worker class.",
        ["duplicateDbSetOwner"] = "A class reads or writes a DbSet, through its property or DbContext.Set<T>(), on a context held any way (field, property, constructor or primary-constructor parameter, local), that is owned by a different section.",
        ["publicInputWithHiddenState"] = "A public boundary input/command/request type used as a public method parameter exposes most of its carried state through non-public accessors, so callers and decorators cannot inspect the data crossing the boundary.",
        ["parameterBagInput"] = "An input/command/request type with four or more data members, a direct-assignment constructor, and no behavior (overriding ToString, Equals or GetHashCode is not behavior), used as the sole or near-sole parameter of a public method — a long method signature folded into an object without adding invariants or domain semantics. A method that only checks and throws is behavior once production code calls it.",
        ["inlineParameterObjectConstruction"] = "A public method call constructs an input/request/options object inline from a long argument list (or into a local it passes on), moving the argument bundle from the method signature to the construction site.",

        // Dependency use
        ["sameSectionReadService"] = "A dependency on a read-service interface in the same section. A dependency is anything a class takes a collaborator through, charged once per class: a constructor or primary-constructor parameter, a field or property, a method parameter, or a GetService/GetRequiredService lookup; Lazy<T>, Func<T>, IEnumerable<T> and list interfaces, arrays and T? count as T.",
        ["crossSectionReadInterface"] = "A dependency (see sameSectionReadService) on a read-service interface owned by a different section, or on any interface of a different section that no classification names and whose members only read.",
        ["crossSectionConcreteService"] = "A class depends (see sameSectionReadService) on a concrete service class from another section rather than on an interface it publishes. Dearer than crossSectionFullService: the consumer binds the whole implementation.",
        ["crossSectionFullService"] = "A dependency (see sameSectionReadService) on a full-service interface owned by a different section, or on any interface of a different section that no classification names and that has a member that writes.",
        ["crossSectionRepository"] = "A dependency (see sameSectionReadService) on a repository interface or implementation owned by a different section.",
        ["projectReference"] = "A production project's code names a type of another section (a bound symbol or expression type, type arguments and base types included, or a name in its views), through a declared or a transitive ProjectReference, and no dependency rule already charges that pair; charged once per section named. An interface belongs to the section of its only production implementation. Sections reached only through what a named project itself needs are reported, not charged.",
        ["unusedProjectReference"] = "A ProjectReference in a production project's csproj whose assembly nothing in that project's compilation uses.",
        ["foldableSatellite"] = "An assembly that only publishes interfaces another production assembly (its home) implements could be merged into that home without forming a project-reference cycle; charged to the home's section. A satellite that breaks a cycle is free.",
        ["mutualSectionDependency"] = "Two sections whose code names each other; charged once per pair, half to each section.",
        ["writeCapableInterfaceUsedReadOnly"] = "A class injects (constructor, field or property) a full-service interface that is paired (by inheritance or by a same-namespace 'Read'-suffixed sibling) with a read-only interface, and every observed invocation on the injected dependency targets a method that also exists on the read interface; calls to object members (GetHashCode, ToString, Equals, GetType) are neither.",

        // Signature shape
        ["methodParameterOverflow"] = "A public method has more than two parameters; points scale per parameter beyond two. A trailing params object[] counts as the positions the body reads from it.",
        ["internalWiderThanUse"] = "A method visible to its whole assembly (internal, or public on a type the assembly does not export) that nothing outside its own type names; it could be private. Overridden members, overrides, interface implementations and attributed methods are exempt.",
        ["protectedWiderThanUse"] = "A protected method that no derived type names or overrides; it could be private. Cheaper than internalWiderThanUse, which is cheaper than public surface.",
        ["booleanParameter"] = "A public method has a flag parameter: a boolean, nullable or not, or an enum with exactly two members. A flag that a write branches on, or hands to another member of its own type, is charged BooleanParameterWritePoints (default 20) in place of the weight: the method is two operations behind one signature.",
        ["tupleReturn"] = "A public method's return type is a value tuple, a System.Tuple or a KeyValuePair.",
        ["optionsBag"] = "A public method takes a single parameter whose type aggregates many public properties or fields (heuristic: name ends in 'Options' with 4+ members, or any type with 6+).",
        ["oneImplementationInterface"] = "A classified interface has exactly one class implementing it, private nested classes and closed constructions of a generic interface included. A stub (every member empty, constant or throwing, no base class) that no production code names does not count as a second implementation.",

        // Implementation-shape axis
        ["methodComplexity"] = "Every declaration that carries code (method, constructor, operator, computed property or accessor, delegate-valued field), whatever its accessibility, is charged for its own SonarSource cognitive complexity (&& and || runs count wherever they appear, not only in conditions): linearly up to a threshold (default 10), plus a tax on the excess that grows faster than it, so a method far past the threshold costs more than the same branching held in several methods near it.",
        ["methodCount"] = "A flat charge per declaration that carries code, local functions included, whatever its accessibility; reported once per type. Below the complexity threshold it is the only charge that depends on how many declarations hold the logic.",
        ["actionDispatcher"] = "A method, read or write, branches on a selector (a parameter that is an enum, a bool or bool?, or named or typed like a mode; a type parameter; such a member of a parameter object; or a local copied from any of these) with a switch, an if-chain, or a table of delegates indexed by it, whose arms are operations of their own: each calls a solution method no other arm calls, touches state of the type no other arm touches, or writes state. Arms are judged by what they do, inline or delegated alike. Each arm past the first pays the surface price of the method it replaces, each inline arm pays the flat charge its own method would (less the nesting it carries only for sitting in the branch), plus a surcharge of 20, more for an action/mode selector (see mutationModeParameter), a generic verb (Apply/Handle/Process/Execute/Create/Save) and an application service. Arms that only project shared work are exempt, and so are state-machine entry points: bodies that check the selector against current state (a field, property, or a local loaded from one or from a call) in one condition, switch subject or table key. Flagged on both the implementation and any interface method it implements.",
        ["mutationModeParameter"] = "A public mutation method takes an action/mode selector — an enum parameter named like a mode, an enum of three or more members that the body branches on whatever it is named, a string or integer parameter named like a mode and compared to literals, or a mode enum read off a parameter object — that selects behavior, even when the body is small and does not delegate; the parameter folds multiple distinct operations behind one signature.",
        ["flagsControlFlow"] = "A method that mutates state branches on a [Flags] enum parameter via HasFlag or bitwise tests, charged per test what a boolean steering the write is; read methods are exempt.",
        ["sectionSize"] = "A section's production and contracts files, summed whole, exceed a free allowance of tokens (default 50k): points per thousand tokens above it, plus a tax that grows faster than linear past a second threshold (default 100k). Exact where counted, estimated elsewhere.",
        ["classSize"] = "A class's declarations, summed across every partial file, exceed a free allowance of tokens (default 8k): points per thousand tokens above it, plus a tax that grows faster than linear past a second threshold (default 25k). Exact where counted, estimated elsewhere.",
        ["testSize"] = "A section's test files hold more tokens than a share (default 100%) of its production and contracts tokens: points per thousand tokens of the excess, linear. Exact where counted, estimated elsewhere. This is the test score, reported apart and never in the main total."
    };

    /// <summary>
    /// Returns descriptions for the subset of rules that actually fired in the given report.
    /// Output ordering matches <paramref name="firedRules"/>'s enumeration order so callers
    /// can sort by score, alphabetic, etc.
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, string>> ForFiredRules(IEnumerable<string> firedRules)
    {
        var result = new List<KeyValuePair<string, string>>();
        foreach (var rule in firedRules)
        {
            if (Descriptions.TryGetValue(rule, out var desc))
                result.Add(new KeyValuePair<string, string>(rule, desc));
        }
        return result;
    }
}
