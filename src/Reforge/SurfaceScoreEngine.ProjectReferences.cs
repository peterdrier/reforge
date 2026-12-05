using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reforge;

// Project references: what a production project's code names in the rest of the solution, the
// references its csproj declares that it does not need, and the section structure those imply.
public sealed partial class SurfaceScoreEngine
{
    /// <summary>
    /// Charges <c>projectReference</c> once per other section the project's own code names, unless
    /// a constructor-dependency rule already charges that section pair; <c>unusedProjectReference</c>
    /// per <c>&lt;ProjectReference&gt;</c> in its csproj whose assembly the compilation does not
    /// use; <c>mutualSectionDependency</c> per pair of sections that name each other; and
    /// <c>foldableSatellite</c> per satellite assembly that could be merged into its home.
    /// </summary>
    /// <remarks>
    /// <para>"Names" is what the project's source binds: every symbol and expression type, unpacked
    /// to type arguments, element types and base types, plus what its Razor views name (views are
    /// not in the workspace's compilation). It is not the compiler's used set,
    /// <see cref="Compilation.GetUsedAssemblyReferences"/>, which is closed over use: a project that
    /// uses B is reported as using everything B uses. Sections reached only that way cost nothing
    /// and are reported per project (<see cref="ProjectReach.ClosureOnly"/>), so depending on a
    /// fat project costs what depending on its thin leaf does.</para>
    /// <para>An interface counts toward the section of its only production implementation, so
    /// moving a section's interfaces into a shared assembly does not move what naming them costs. One
    /// the naming project's own section declares stays there: it is that section's extension point.</para>
    /// <para><c>projectReference</c> is a floor on what reaching another section costs, not a
    /// surcharge, charged once per pair of sections however many projects each spans: an edge that
    /// already pays <c>crossSection*</c> pays nothing more, so the trade
    /// those rules are balanced against (copying the logic to drop the dependency) stays unprofitable.
    /// It is charged on any path, declared or transitive, so dropping a csproj line saves nothing;
    /// a named section with no csproj line is reported, not charged.</para>
    /// <para><c>unusedProjectReference</c> stays on the compiler's answer plus what views name: a
    /// reference the compiler needs but the code never names (a base type's assembly, say) is
    /// reported as declared but unnamed, not charged. An application's references are never judged
    /// unused: a host that discovers its modules at run time references them only to ship them.</para>
    /// <para>Test projects are not charged: they reference the code under test by construction, and
    /// nothing in a test project may move the main score.</para>
    /// </remarks>
    private async Task ScoreProjectReferencesAsync(Solution solution, ScoreReport report,
        HashSet<(string From, string To)> pricedSectionPairs, AssemblyStructure structure, CancellationToken ct)
    {
        var refWeight = _config.Weight("projectReference");
        var unusedWeight = _config.Weight("unusedProjectReference");

        var solutionAssemblies = new HashSet<string>(solution.Projects.Select(p => p.AssemblyName), StringComparer.Ordinal);
        var unused = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Production project graph without the references the compiler does not need, for the fold test.
        var edges = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var csprojOf = new Dictionary<string, string>(StringComparer.Ordinal);
        // section -> section it names -> csproj of the first project that does
        var dependsOn = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var project in solution.Projects.OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            if (SolutionClassifier.IsTestProject(project)) continue;
            // A multi-targeted project loads once per target framework; score it once.
            if (!seen.Add(project.FilePath ?? project.AssemblyName)) continue;
            var compilation = await project.GetCompilationAsync(ct);
            if (compilation is null) continue;

            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var reference in compilation.GetUsedAssemblyReferences(ct))
                if (compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol { Name: var name }
                    && name != project.AssemblyName && solutionAssemblies.Contains(name))
                    used.Add(name);

            var namedTypes = await NamedTypesAsync(compilation, solutionAssemblies, ct);
            var namedAssemblies = namedTypes.Select(t => t.ContainingAssembly.Name).ToHashSet(StringComparer.Ordinal);
            // section -> the assemblies whose types put it there
            var namedSections = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var ownSection = report.SectionByAssembly.GetValueOrDefault(project.AssemblyName);
            foreach (var type in namedTypes)
            {
                // An interface the project's own section declares is its own extension point, whoever implements it.
                var declaredIn = SectionOf(type.ContainingAssembly.Name);
                var target = string.Equals(declaredIn, ownSection, StringComparison.OrdinalIgnoreCase)
                    ? declaredIn
                    : SectionOf(structure.HomeAssemblyOf(type) ?? type.ContainingAssembly.Name);
                Sources(target).Add(type.ContainingAssembly.Name);
            }

            var csproj = project.FilePath is null ? "" : LocationHelper.NormalizePath(project.FilePath, _solutionDirectory);
            csprojOf[project.AssemblyName] = csproj;
            var declared = DeclaredProjectReferences(project, solution);
            // Razor views are not in the workspace's compilation, so what only a view names is
            // invisible to both the walk and the compiler; read the views for it, against every
            // solution assembly the compilation can see, since a view can name one nothing else uses.
            var unnamed = compilation.References.Select(compilation.GetAssemblyOrModuleSymbol).OfType<IAssemblySymbol>()
                .Select(a => a.Name).Where(a => solutionAssemblies.Contains(a) && a != project.AssemblyName)
                .Concat(declared.Select(d => d.Assembly)).Concat(used).Where(a => !namedAssemblies.Contains(a))
                .Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList();
            if (unnamed.Count > 0 && RazorNames(project) is { Count: > 0 } razorNames)
                foreach (var assembly in unnamed.Where(a => NamedIn(razorNames, compilation, a)))
                {
                    namedAssemblies.Add(assembly);
                    used.Add(assembly);
                    Sources(SectionOf(assembly)).Add(assembly);
                }
            // An application's references also decide what ships beside it, and a host that
            // discovers its modules at run time names none of them; the compiler cannot judge those.
            bool judgesUnused = compilation.Options.OutputKind is OutputKind.DynamicallyLinkedLibrary;
            edges[project.AssemblyName] = declared.Where(d => !judgesUnused || used.Contains(d.Assembly)).Select(d => d.Assembly).ToList();

            if (!report.SectionByAssembly.TryGetValue(project.AssemblyName, out var section)) continue;

            var undeclared = new List<string>();
            foreach (var (target, sources) in namedSections
                         .Where(kv => !string.Equals(kv.Key, section, StringComparison.OrdinalIgnoreCase))
                         .OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (!dependsOn.TryGetValue(section, out var targets))
                    dependsOn[section] = targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                targets.TryAdd(target, csproj);

                var direct = declared.FirstOrDefault(d => sources.Contains(d.Assembly)
                    || string.Equals(SectionOf(d.Assembly), target, StringComparison.OrdinalIgnoreCase));
                if (direct.Assembly is null) undeclared.Add(target);
                // Priced once per pair of sections: a section split over several projects pays as one.
                if (!pricedSectionPairs.Add((section, target))) continue;
                AddEntryByName(report, section, "projectReference", refWeight, target, csproj, direct.Line,
                    direct.Assembly is null ? $"{project.Name} -> {target} (undeclared)" : $"{project.Name} -> {target}");
            }

            foreach (var d in declared.Where(d => judgesUnused && !used.Contains(d.Assembly)))
            {
                AddEntryByName(report, section, "unusedProjectReference", unusedWeight, d.Name, csproj, d.Line,
                    $"{project.Name} -> {d.Name}: nothing in {project.Name} uses it");
                if (unusedWeight != 0) unused.Add($"{csproj}:{d.Line} -> {d.Name}");
            }

            var closureOnly = used.Where(a => !namedAssemblies.Contains(a)).Select(SectionOf)
                .Where(s => !string.Equals(s, section, StringComparison.OrdinalIgnoreCase) && !namedSections.ContainsKey(s))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.Ordinal).ToList();
            var declaredUnnamed = declared.Where(d => used.Contains(d.Assembly) && !namedAssemblies.Contains(d.Assembly))
                .Select(d => d.Name).ToList();
            var named = namedSections.Keys.Where(s => !string.Equals(s, section, StringComparison.OrdinalIgnoreCase))
                .OrderBy(s => s, StringComparer.Ordinal).ToList();
            report.ProjectReach.Add(new ProjectReach(project.Name, section, named, undeclared, closureOnly, declaredUnnamed));

            HashSet<string> Sources(string target)
            {
                if (!namedSections.TryGetValue(target, out var set))
                    namedSections[target] = set = new HashSet<string>(StringComparer.Ordinal);
                return set;
            }
        }

        if (unused.Count > 0)
            report.Diagnostics.Add(new ScoreDiagnostic("info", "unusedProjectReference",
                $"ProjectReferences nothing in the referencing project uses: {string.Join(", ", unused)}"));
        ReportReach(report);
        ScoreMutualSectionDependencies(report, dependsOn);
        ScoreSatellites(report, structure, edges, csprojOf);

        string SectionOf(string assembly) => report.SectionByAssembly.GetValueOrDefault(assembly) ?? assembly;
    }

    /// <summary>One info line per kind of uncharged reach, each a count with the projects behind it.</summary>
    private static void ReportReach(ScoreReport report)
    {
        var closure = report.ProjectReach.Where(r => r.ClosureOnly.Count > 0).ToList();
        if (closure.Count > 0)
            report.Diagnostics.Add(new ScoreDiagnostic("info", "closureOnlyReach",
                $"Sections a project's compilation uses only because a project it uses uses them, not charged: " +
                $"{closure.Sum(r => r.ClosureOnly.Count)} across {closure.Count} projects (projectReach in JSON lists them)."));
        var undeclared = report.ProjectReach.SelectMany(r => r.Undeclared.Select(t => $"{r.Project} -> {t}")).ToList();
        if (undeclared.Count > 0)
            report.Diagnostics.Add(new ScoreDiagnostic("info", "undeclaredProjectReference",
                $"Sections a project's code names without a ProjectReference of its own, charged as any named section: {string.Join(", ", undeclared)}"));
        var unnamed = report.ProjectReach.SelectMany(r => r.DeclaredUnnamed.Select(t => $"{r.Project} -> {t}")).ToList();
        if (unnamed.Count > 0)
            report.Diagnostics.Add(new ScoreDiagnostic("info", "declaredUnnamedProjectReference",
                $"ProjectReferences the compiler uses but the project's code never names, not charged: {string.Join(", ", unnamed)}"));
    }

    /// <summary>
    /// Charges <c>mutualSectionDependency</c> once per unordered pair of sections whose code names
    /// each other, half to each side. Direction is named use, the same test
    /// <c>projectReference</c> prices, so an edge counts here exactly when it costs there; a csproj
    /// reference nothing names already pays <c>unusedProjectReference</c>.
    /// </summary>
    private void ScoreMutualSectionDependencies(ScoreReport report, Dictionary<string, Dictionary<string, string>> dependsOn)
    {
        var weight = _config.Weight("mutualSectionDependency");
        foreach (var (a, targets) in dependsOn.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            foreach (var (b, csproj) in targets.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (StringComparer.OrdinalIgnoreCase.Compare(a, b) >= 0) continue;
                if (!dependsOn.TryGetValue(b, out var reverse) || !reverse.TryGetValue(a, out var back)) continue;
                AddEntryByName(report, a, "mutualSectionDependency", weight - weight / 2, b, csproj, 0, $"{a} <-> {b}: each names the other");
                AddEntryByName(report, b, "mutualSectionDependency", weight / 2, a, back, 0, $"{b} <-> {a}: each names the other");
            }
    }

    /// <summary>
    /// Charges <c>foldableSatellite</c> per satellite assembly (see <see cref="AssemblyStructure"/>)
    /// that could be merged into its home without a project-reference cycle, to the home's section.
    /// A satellite that breaks a cycle is free: it is the only way to publish that interface.
    /// References the compiler does not need are left out of the graph; they pay
    /// <c>unusedProjectReference</c> instead of blocking a fold.
    /// </summary>
    private void ScoreSatellites(ScoreReport report, AssemblyStructure structure,
        Dictionary<string, List<string>> edges, Dictionary<string, string> csprojOf)
    {
        var weight = _config.Weight("foldableSatellite");
        var forward = structure.Production.ToDictionary(a => a,
            a => edges.GetValueOrDefault(a)?.Where(structure.Production.Contains).ToList() ?? [], StringComparer.Ordinal);
        var backward = structure.Production.ToDictionary(a => a, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var (from, targets) in forward)
            foreach (var to in targets)
                backward[to].Add(from);

        var blocked = new List<string>();
        foreach (var (satellite, home) in structure.SatelliteHome.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var pair = new[] { satellite, home };
            var cycleVia = Reach(forward, pair).Intersect(Reach(backward, pair))
                .Where(a => a != satellite && a != home).OrderBy(a => a, StringComparer.Ordinal).FirstOrDefault();
            var section = report.SectionByAssembly.GetValueOrDefault(home) ?? home;
            report.Satellites.Add(new SatelliteFinding(satellite, home, section, cycleVia));
            if (cycleVia is not null)
                blocked.Add($"{satellite} -> {home} (cycle via {cycleVia})");
            else
                AddEntryByName(report, section, "foldableSatellite", weight, satellite, csprojOf.GetValueOrDefault(satellite) ?? "", 0,
                    $"{satellite} folds into {home}: merging them forms no project cycle");
        }
        if (blocked.Count > 0)
            report.Diagnostics.Add(new ScoreDiagnostic("info", "satelliteBreaksCycle",
                $"Satellites merging into their home would form a project cycle, not charged: {string.Join(", ", blocked)}"));
    }

    private static HashSet<string> Reach(Dictionary<string, List<string>> graph, IEnumerable<string> from)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>(from);
        while (pending.Count > 0)
            foreach (var next in graph.GetValueOrDefault(pending.Pop()) ?? [])
                if (seen.Add(next)) pending.Push(next);
        return seen;
    }

    /// <summary>
    /// The types of other solution assemblies the compilation's source names: every bound symbol
    /// and expression type, as original definitions, with type arguments, element types and base
    /// types unpacked. Members count as their containing type.
    /// </summary>
    internal static async Task<HashSet<INamedTypeSymbol>> NamedTypesAsync(Compilation compilation,
        IReadOnlySet<string> solutionAssemblies, CancellationToken ct)
    {
        var own = compilation.AssemblyName;
        var named = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var visited = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var node in (await tree.GetRootAsync(ct)).DescendantNodes())
            {
                if (node is not (ExpressionSyntax or AttributeSyntax or ConstructorInitializerSyntax or PrimaryConstructorBaseTypeSyntax)) continue;
                var info = model.GetSymbolInfo(node, ct);
                AddSymbol(info.Symbol);
                foreach (var candidate in info.CandidateSymbols) AddSymbol(candidate);
                if (node is ExpressionSyntax)
                {
                    var typeInfo = model.GetTypeInfo(node, ct);
                    AddType(typeInfo.Type);
                    AddType(typeInfo.ConvertedType);
                }
            }
        }
        return named;

        void AddSymbol(ISymbol? symbol)
        {
            switch (symbol)
            {
                case null or INamespaceSymbol: return;
                case ITypeSymbol type: AddType(type); return;
                case IAliasSymbol alias: AddSymbol(alias.Target); return;
                case IMethodSymbol method:
                    foreach (var argument in method.TypeArguments) AddType(argument);
                    break;
            }
            AddType(symbol.ContainingType);
        }

        void AddType(ITypeSymbol? type)
        {
            if (type is null || !visited.Add(type)) return;
            switch (type)
            {
                case IArrayTypeSymbol array: AddType(array.ElementType); return;
                case IPointerTypeSymbol pointer: AddType(pointer.PointedAtType); return;
                case INamedTypeSymbol namedType:
                    foreach (var argument in namedType.TypeArguments) AddType(argument);
                    var definition = namedType.OriginalDefinition;
                    if (definition.ContainingAssembly?.Name is not { } assembly
                        || assembly == own || !solutionAssemblies.Contains(assembly)) return;
                    named.Add(definition);
                    AddType(definition.BaseType);
                    AddType(namedType.ContainingType);
                    return;
            }
        }
    }

    /// <summary>
    /// The <c>&lt;ProjectReference&gt;</c> items written in the project's own csproj that the
    /// workspace also loaded (so an inactive conditional reference is not judged) and that reference
    /// an assembly (so an analyzer or build-order-only reference is not). References brought in by a
    /// <c>Directory.Build.props</c> are not the project's own declaration and are left out.
    /// </summary>
    internal static List<DeclaredProjectReference> DeclaredProjectReferences(Project project, Solution solution)
    {
        var result = new List<DeclaredProjectReference>();
        if (project.FilePath is not { } path || !File.Exists(path)) return result;

        XDocument doc;
        try { doc = XDocument.Load(path, LoadOptions.SetLineInfo); }
        catch (System.Xml.XmlException) { return result; }

        var loaded = new Dictionary<string, Project>(PathComparer);
        foreach (var reference in project.ProjectReferences)
            if (solution.GetProject(reference.ProjectId) is { FilePath: { } targetPath } target)
                loaded.TryAdd(Path.GetFullPath(targetPath), target);
        var dir = Path.GetDirectoryName(path)!;

        foreach (var element in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
        {
            if (Setting(element, "ReferenceOutputAssembly") is { } roa && roa.Equals("false", StringComparison.OrdinalIgnoreCase)) continue;
            if (Setting(element, "OutputItemType") is { } oit && oit.Contains("Analyzer", StringComparison.OrdinalIgnoreCase)) continue;
            var line = ((System.Xml.IXmlLineInfo)element).LineNumber;
            foreach (var include in (element.Attribute("Include")?.Value ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (include.Contains("$(", StringComparison.Ordinal)) continue;
                var full = Path.GetFullPath(Path.Combine(dir, include.Replace('\\', Path.DirectorySeparatorChar)));
                if (loaded.TryGetValue(full, out var target))
                    result.Add(new DeclaredProjectReference(target.Name, target.AssemblyName, line));
            }
        }
        return result;
    }

    private static readonly System.Text.RegularExpressions.Regex DottedName =
        new(@"[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Every identifier, dotted name and dotted-name prefix in the project's <c>.cshtml</c> and
    /// <c>.razor</c> files (bin, obj and nested projects skipped). Empty for a project without views.
    /// </summary>
    internal static HashSet<string> RazorNames(Project project)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (Path.GetDirectoryName(project.FilePath) is not { } root || !Directory.Exists(root)) return names;

        var pending = new Stack<string>([root]);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var leaf = Path.GetFileName(sub);
                if (leaf is "bin" or "obj" || leaf.StartsWith('.') || Directory.EnumerateFiles(sub, "*.csproj").Any()) continue;
                pending.Push(sub);
            }
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                if (!file.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase) && !file.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (System.Text.RegularExpressions.Match m in DottedName.Matches(File.ReadAllText(file)))
                {
                    var parts = m.Value.Split('.');
                    for (int i = 0; i < parts.Length; i++)
                    {
                        names.Add(parts[i]);
                        names.Add(string.Join('.', parts, 0, i + 1));
                    }
                }
            }
        }
        return names;
    }

    /// <summary>
    /// Whether a view names <paramref name="assembly"/>: its name (<c>@addTagHelper *, X</c>), a
    /// namespace it declares types in, or a non-private type it declares that the referencing
    /// project does not declare a type of the same name itself.
    /// </summary>
    private static bool NamedIn(HashSet<string> razorNames, Compilation compilation, string assembly)
    {
        if (razorNames.Contains(assembly)) return true;
        var target = compilation.References
            .Select(compilation.GetAssemblyOrModuleSymbol)
            .OfType<IAssemblySymbol>()
            .FirstOrDefault(a => a.Name == assembly);
        if (target is null) return false;

        var own = new HashSet<string>(TypesOf(compilation.Assembly.GlobalNamespace).Select(t => t.Name), StringComparer.Ordinal);
        foreach (var type in TypesOf(target.GlobalNamespace))
        {
            // A view can only name what the project can see; an internal type that shares a name
            // with a view's property is not a reference.
            if (!compilation.IsSymbolAccessibleWithin(type, compilation.Assembly)) continue;
            if (razorNames.Contains(type.ContainingNamespace.ToDisplayString())) return true;
            if (!own.Contains(type.Name) && razorNames.Contains(type.Name)) return true;
        }
        return false;
    }

    private static IEnumerable<INamedTypeSymbol> TypesOf(INamespaceSymbol ns)
    {
        foreach (var type in ns.GetTypeMembers())
            yield return type;
        foreach (var child in ns.GetNamespaceMembers())
            foreach (var type in TypesOf(child))
                yield return type;
    }

    private static string? Setting(XElement element, string name) =>
        element.Attribute(name)?.Value ?? element.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}

/// <summary>A <c>&lt;ProjectReference&gt;</c> in a csproj: the referenced project, its assembly, and the line.</summary>
internal readonly record struct DeclaredProjectReference(string Name, string Assembly, int Line);
