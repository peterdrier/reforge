using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reforge;

/// <summary>
/// Which production assembly implements each published interface, and which assemblies are
/// satellites of another. Read off symbols only (no syntax walk), once per <see cref="Solution"/>,
/// and shared by the section map and the project-reference rules.
/// </summary>
/// <remarks>
/// <para>Production means not a test project and not an analyzer or source generator: a fake in a
/// test project or a stub in an analyzer is not an implementation anything ships.</para>
/// <para><b>Satellite.</b> An assembly <c>S</c> that publishes interfaces for another assembly
/// <c>H</c> to implement, the shape of a <c>X.Contracts</c> project, recognised by structure rather
/// than by name. Each exported interface of <c>S</c> with a production implementer gives one unit of
/// credit, split evenly between the assemblies that implement it, so one extra implementation moves
/// half a unit rather than the whole interface. <c>H</c> is the assembly with the most credit, and
/// an interface nothing outside <c>S</c> consumes except <c>H</c>, and that <c>H</c> does not
/// implement, is an extension point of <c>H</c> and credits <c>H</c> whole (consumers are read off
/// member and parameter types; an interface no member holds counts as <c>H</c>'s when <c>H</c>'s
/// source or views name it). <c>S</c> is a satellite
/// of <c>H</c> when <c>H</c> holds more than half the credit and no interface of <c>S</c> is
/// implemented by <c>S</c> alone. A section that implements its own interfaces is never a
/// satellite, so neither is a shared base assembly.</para>
/// <para>Two shapes publish interfaces for others to implement without being contracts. A core
/// layer (<c>Domain</c>, <c>Application</c>) declares ports that Infrastructure implements, but it
/// also holds entities and handlers: an assembly declaring a behaviour-bearing class (see
/// <see cref="BearsBehaviour"/>) is never a satellite. And a marker interface (<c>IRequest</c>) has
/// nothing to implement, so tagging a type with it is no evidence of a home: markers earn no
/// credit.</para>
/// </remarks>
internal sealed class AssemblyStructure
{
    private static readonly ConditionalWeakTable<Solution, Task<AssemblyStructure>> Cache = new();

    /// <summary>Production assembly names.</summary>
    public required IReadOnlySet<string> Production { get; init; }

    /// <summary>Satellite assembly -> the assembly it is a satellite of.</summary>
    public required IReadOnlyDictionary<string, string> SatelliteHome { get; init; }

    /// <summary>Interface <see cref="SolutionClassifier.TypeKey"/> -> its only implementing production assembly.</summary>
    private Dictionary<string, string> SoleImplementer { get; init; } = new(StringComparer.Ordinal);

    public static Task<AssemblyStructure> GetAsync(Solution solution, CancellationToken ct) =>
        Cache.GetValue(solution, s => AnalyzeAsync(s, ct));

    /// <summary>
    /// The assembly an interface belongs to for section grouping: the one production assembly that
    /// implements it, or null when none or several do (it then belongs where it is declared).
    /// </summary>
    public string? HomeAssemblyOf(ITypeSymbol type) =>
        type is INamedTypeSymbol { TypeKind: TypeKind.Interface } i
        && SoleImplementer.TryGetValue(SolutionClassifier.TypeKey(i.OriginalDefinition), out var home)
            ? home
            : null;

    private static async Task<AssemblyStructure> AnalyzeAsync(Solution solution, CancellationToken ct)
    {
        var compilations = new Dictionary<string, Compilation>(StringComparer.Ordinal);
        var projects = new Dictionary<string, Project>(StringComparer.Ordinal);
        foreach (var project in solution.Projects.OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            if (SolutionClassifier.IsTestProject(project) || compilations.ContainsKey(project.AssemblyName)) continue;
            if (await project.GetCompilationAsync(ct) is not { } compilation || IsAnalyzer(compilation)) continue;
            compilations[project.AssemblyName] = compilation;
            projects[project.AssemblyName] = project;
        }
        var viewNames = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var production = compilations.Keys.ToHashSet(StringComparer.Ordinal);

        var published = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var behaviourBearing = new HashSet<string>(StringComparer.Ordinal);
        var interfaceByKey = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
        // interface -> implementing assembly -> types there that implement it
        var implementers = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        var consumers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (var (assembly, compilation) in compilations)
        {
            foreach (var type in SolutionClassifier.EnumerateAllTypes(compilation.Assembly.GlobalNamespace))
            {
                ct.ThrowIfCancellationRequested();
                if (type.IsImplicitlyDeclared || GeneratedCode.IsGenerated(type)) continue;
                if (type.TypeKind == TypeKind.Interface)
                {
                    if (SurfaceVisibility.IsExported(type) && !IsMarker(type))
                    {
                        Add(published, assembly, SolutionClassifier.TypeKey(type));
                        interfaceByKey[SolutionClassifier.TypeKey(type)] = type;
                    }
                }
                else
                {
                    if (BearsBehaviour(type)) behaviourBearing.Add(assembly);
                    foreach (var i in type.AllInterfaces)
                    {
                        if (i.ContainingAssembly?.Name is not { } declaring || !production.Contains(declaring)) continue;
                        var byAssembly = Get(implementers, SolutionClassifier.TypeKey(i.OriginalDefinition));
                        byAssembly[assembly] = byAssembly.GetValueOrDefault(assembly) + 1;
                    }
                }
                foreach (var mentioned in MemberTypes(type).SelectMany(Unpack))
                    if (mentioned.TypeKind == TypeKind.Interface && mentioned.ContainingAssembly?.Name is { } declaring
                        && production.Contains(declaring))
                        Get(consumers, SolutionClassifier.TypeKey(mentioned)).Add(assembly);
            }
        }

        var soleImplementer = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, byAssembly) in implementers)
            if (byAssembly.Count == 1)
                soleImplementer[key] = byAssembly.Keys.Single();

        var satelliteHome = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (satellite, interfaces) in published.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            if (!behaviourBearing.Contains(satellite) && HomeOf(satellite, interfaces, implementers, consumers,
                    (assembly, key) => NamesInSource(compilations[assembly], interfaceByKey[key], ct)
                        || ViewNames(assembly).Contains(interfaceByKey[key].Name)) is { } home)
                satelliteHome[satellite] = home;

        HashSet<string> ViewNames(string assembly)
        {
            if (!viewNames.TryGetValue(assembly, out var names))
                viewNames[assembly] = names = SurfaceScoreEngine.RazorNames(projects[assembly]);
            return names;
        }

        return new AssemblyStructure { Production = production, SatelliteHome = satelliteHome, SoleImplementer = soleImplementer };
    }

    private static string? HomeOf(string satellite, List<string> interfaces,
        Dictionary<string, Dictionary<string, int>> implementers, Dictionary<string, HashSet<string>> consumers,
        Func<string, string, bool> namesInSource)
    {
        var credit = new Dictionary<string, double>(StringComparer.Ordinal);
        var types = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var key in interfaces)
        {
            if (!implementers.TryGetValue(key, out var byAssembly)) continue;
            if (byAssembly.Count == 1 && byAssembly.ContainsKey(satellite)) return null;
            foreach (var (assembly, count) in byAssembly)
            {
                credit[assembly] = credit.GetValueOrDefault(assembly) + 1.0 / byAssembly.Count;
                types[assembly] = types.GetValueOrDefault(assembly) + count;
            }
        }
        var home = credit.Keys.Where(a => a != satellite)
            .OrderByDescending(a => credit[a]).ThenByDescending(a => types[a]).ThenBy(a => a, StringComparer.Ordinal)
            .FirstOrDefault();
        if (home is null) return null;

        double total = 0, homeCredit = 0;
        foreach (var key in interfaces)
        {
            var byAssembly = implementers.GetValueOrDefault(key);
            var outside = consumers.GetValueOrDefault(key)?
                .Where(a => a != satellite && byAssembly?.ContainsKey(a) != true).ToList() ?? [];
            if (byAssembly?.ContainsKey(home) != true
                && (outside is [var only] && only == home || outside.Count == 0 && namesInSource(home, key)))
            {
                total += 1;
                homeCredit += 1;
                continue;
            }
            if (byAssembly is null) continue;
            total += 1;
            if (byAssembly.ContainsKey(home)) homeCredit += 1.0 / byAssembly.Count;
        }
        return homeCredit * 2 > total ? home : null;
    }

    /// <summary>
    /// Whether the compilation's source names the interface anywhere, method bodies included: an
    /// extension point is often resolved inside a body (from a service provider, say) rather than
    /// held in a member. Only identifiers spelled like it are bound.
    /// </summary>
    private static bool NamesInSource(Compilation compilation, INamedTypeSymbol @interface, CancellationToken ct)
    {
        foreach (var tree in compilation.SyntaxTrees)
        {
            SemanticModel? model = null;
            foreach (var node in GeneratedCode.HandwrittenNodes(tree.GetRoot(ct), compilation).OfType<SimpleNameSyntax>())
            {
                if (node.Identifier.ValueText != @interface.Name) continue;
                model ??= compilation.GetSemanticModel(tree);
                if (model.GetSymbolInfo(node, ct).Symbol is INamedTypeSymbol named
                    && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, @interface))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// A class that does work rather than carry data: it declares an ordinary instance method with a
    /// body that overrides nothing. Handlers, services and entities do; interfaces, DTOs, records,
    /// enums, structs, exceptions and static helper or constant classes do not.
    /// </summary>
    private static bool BearsBehaviour(INamedTypeSymbol type) =>
        type is { TypeKind: TypeKind.Class, IsStatic: false, IsRecord: false }
        && MethodBehaviourAnalyzer.SourceMethods(type).Any(m => m is
        {
            MethodKind: MethodKind.Ordinary, IsStatic: false, IsAbstract: false, IsOverride: false
        });

    /// <summary>An interface with no members of its own or inherited, so nothing to implement.</summary>
    private static bool IsMarker(INamedTypeSymbol @interface) =>
        @interface.GetMembers().All(GeneratedCode.IsGenerated)
        && @interface.AllInterfaces.All(i => i.GetMembers().All(GeneratedCode.IsGenerated));

    /// <summary>The types a declaration's members are written in: fields, properties, events, parameters and returns.</summary>
    private static IEnumerable<ITypeSymbol> MemberTypes(INamedTypeSymbol type)
    {
        foreach (var member in type.GetMembers())
        {
            if (member.IsImplicitlyDeclared || GeneratedCode.IsGenerated(member)) continue;
            switch (member)
            {
                case IFieldSymbol f: yield return f.Type; break;
                case IPropertySymbol p:
                    yield return p.Type;
                    foreach (var parameter in p.Parameters) yield return parameter.Type;
                    break;
                case IEventSymbol e: yield return e.Type; break;
                case IMethodSymbol { AssociatedSymbol: null } m:
                    yield return m.ReturnType;
                    foreach (var parameter in m.Parameters) yield return parameter.Type;
                    break;
            }
        }
    }

    /// <summary>A type with its type arguments and element types, each as its original definition.</summary>
    internal static IEnumerable<INamedTypeSymbol> Unpack(ITypeSymbol type)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                foreach (var t in Unpack(array.ElementType)) yield return t;
                break;
            case IPointerTypeSymbol pointer:
                foreach (var t in Unpack(pointer.PointedAtType)) yield return t;
                break;
            case INamedTypeSymbol named:
                yield return named.OriginalDefinition;
                foreach (var argument in named.TypeArguments)
                    if (!SymbolEqualityComparer.Default.Equals(argument, named))
                        foreach (var t in Unpack(argument)) yield return t;
                break;
        }
    }

    /// <summary>A project that ships a Roslyn analyzer, code fix or source generator.</summary>
    private static bool IsAnalyzer(Compilation compilation) =>
        SolutionClassifier.EnumerateAllTypes(compilation.Assembly.GlobalNamespace).Any(t => t.GetAttributes().Any(a =>
            a.AttributeClass?.ToDisplayString() is "Microsoft.CodeAnalysis.Diagnostics.DiagnosticAnalyzerAttribute"
                or "Microsoft.CodeAnalysis.GeneratorAttribute"
                or "Microsoft.CodeAnalysis.CodeFixes.ExportCodeFixProviderAttribute"));

    private static void Add(Dictionary<string, List<string>> map, string key, string value)
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = new List<string>();
        list.Add(value);
    }

    private static TValue Get<TValue>(Dictionary<string, TValue> map, string key) where TValue : new()
    {
        if (!map.TryGetValue(key, out var value)) map[key] = value = new TValue();
        return value;
    }
}
