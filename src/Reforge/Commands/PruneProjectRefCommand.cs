using System.CommandLine;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace Reforge.Commands;

/// <summary>
/// <c>prune-project-ref</c> — removes the <c>&lt;ProjectReference&gt;</c> items
/// <c>unusedProjectReference</c> charges: ones whose assembly nothing in the referencing project
/// uses, by the compiler's account plus what its Razor views name.
/// </summary>
/// <remarks>
/// <para>Judges what <c>surface-score</c> judges: test projects and applications (Exe, WinExe, Web)
/// are skipped, since a host may reference a module only to ship it — unless <c>--project</c> names
/// one. A multi-targeted project's reference is removed only if no target uses it.</para>
/// <para>MSBuild flows a project's references to everything that references it, so the verified
/// solution also loses any reference a downstream project only had through a pruned one; a
/// project that relied on one fails to compile and the prune is refused.</para>
/// </remarks>
public static class PruneProjectRefCommand
{
    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption)
    {
        var projectOption = new Option<string?>("--project")
        {
            Description = "Only this project (name or csproj file name). Also admits a test or application project, which are otherwise skipped"
        };
        var applyOption = TransformRunner.ApplyOption();
        var command = new Command("prune-project-ref",
            "Remove ProjectReferences nothing in the referencing project uses. Prints the csproj diff; --apply writes it once the solution compiles without them.")
        {
            projectOption, applyOption
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var project = parseResult.GetValue(projectOption);
            return await TransformRunner.RunAsync("prune-project-ref", parseResult.GetValue(solutionOption), project ?? "",
                parseResult.GetValue(formatOption), parseResult.GetValue(applyOption),
                (solution, token) => PlanAsync(solution, project, token), ct);
        });

        return command;
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static async Task<TransformResult> PlanAsync(Solution solution, string? projectName, CancellationToken ct)
    {
        // One group per csproj: a multi-targeted project loads once per target framework.
        var groups = solution.Projects.Where(p => p.FilePath is not null)
            .GroupBy(p => Path.GetFullPath(p.FilePath!), PathComparer)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();
        if (projectName is not null)
        {
            groups = groups.Where(g => g.Any(p => string.Equals(p.Name, projectName, StringComparison.OrdinalIgnoreCase))
                || string.Equals(Path.GetFileNameWithoutExtension(g.Key), projectName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (groups.Count == 0)
                return new TransformRefusal($"No project named '{projectName}'. Projects: " +
                    string.Join(", ", solution.Projects.Select(p => p.Name).Distinct().Order(StringComparer.Ordinal)) + ".");
        }

        var solutionAssemblies = solution.Projects.Select(p => p.AssemblyName).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var projects = solution.Projects.Where(p => p.FilePath is not null).ToArray();
        var paths = projects.ToDictionary(p => p.Id, p => Path.GetFullPath(p.FilePath!));
        var declarations = new Dictionary<string, List<ReferenceItem>>(PathComparer);
        foreach (var path in paths.Values.Distinct(PathComparer))
        {
            var (text, _) = TransformRunner.ReadText(path);
            if (text is null) continue;
            try { declarations[path] = ReferenceItems(XDocument.Parse(text), path).ToList(); }
            catch (XmlException) { }
        }

        // Keep graph nodes per evaluated target framework. A reference flowing in one target
        // cannot establish an alternate route in a different target of the same csproj.
        var graph = ReferenceGraph(onlyUnconditional: false);
        var unconditional = ReferenceGraph(onlyUnconditional: true);

        var pruned = new List<(string From, string To)>();
        var fileEdits = new List<FileEdit>();
        foreach (var group in groups)
        {
            var first = group.First();
            if (projectName is null
                && (SolutionClassifier.IsTestProject(first) || first.CompilationOptions?.OutputKind is not OutputKind.DynamicallyLinkedLibrary))
                continue;

            var unused = new HashSet<string>(PathComparer);
            var firstTarget = true;
            foreach (var project in group)
            {
                if (await project.GetCompilationAsync(ct) is not { } compilation)
                    return new TransformRefusal($"Cannot prune {first.Name}: '{project.Name}' has no compilation.");
                var used = UsedAssemblies(project, compilation, solutionAssemblies, ct);
                var notUsed = unconditional[project.Id]
                    .Where(id => solution.GetProject(id)!.AssemblyName is { } name && !used.Contains(name))
                    .Select(id => paths[id]);
                if (firstTarget) unused.UnionWith(notUsed);
                else unused.IntersectWith(notUsed);
                firstTarget = false;
            }
            if (unused.Count == 0) continue;

            var (text, readError) = TransformRunner.ReadText(group.Key);
            if (text is null)
                return new TransformRefusal($"Cannot prune {first.Name}: {readError}.");
            var (newText, removedTargets, editError) = WithoutReferences(text, group.Key, unused);
            if (editError is not null)
                return new TransformRefusal($"Cannot prune {first.Name}: {editError}.");

            fileEdits.Add(new FileEdit(group.Key, text, newText));
            pruned.AddRange(removedTargets.Select(t => (group.Key, t)));
        }

        var (verifiedSolution, downstreamViewBlocker) = await WithoutFlowedReferencesAsync(solution, paths, graph, unconditional, pruned, ct);
        if (downstreamViewBlocker is not null)
            return new TransformRefusal(downstreamViewBlocker);
        return new TransformPlan(verifiedSolution, fileEdits);

        Dictionary<ProjectId, HashSet<ProjectId>> ReferenceGraph(bool onlyUnconditional) => projects.ToDictionary(p => p.Id, p =>
        {
            var items = declarations.GetValueOrDefault(paths[p.Id]) ?? [];
            var includes = items.Where(i => !onlyUnconditional || i.Unconditional).SelectMany(i => i.Paths).ToHashSet(PathComparer);
            return p.ProjectReferences.Select(r => r.ProjectId)
                .Where(id => paths.TryGetValue(id, out var path) && includes.Contains(path)).ToHashSet();
        });
    }

    /// <summary>
    /// The solution assemblies <paramref name="project"/> uses: the compiler's used set, plus any
    /// its Razor views name (views are outside the compilation). The same test
    /// <c>unusedProjectReference</c> applies.
    /// </summary>
    private static HashSet<string> UsedAssemblies(Project project, Compilation compilation,
        HashSet<string> solutionAssemblies, CancellationToken ct)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in compilation.GetUsedAssemblyReferences(ct))
            if (compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol { Name: var name } && solutionAssemblies.Contains(name))
                used.Add(name);

        if (SurfaceScoreEngine.RazorNames(project) is { Count: > 0 } razorNames)
            foreach (var assembly in compilation.References.Select(compilation.GetAssemblyOrModuleSymbol).OfType<IAssemblySymbol>())
                if (solutionAssemblies.Contains(assembly.Name) && NamedInViews(razorNames, compilation, assembly))
                    used.Add(assembly.Name);
        return used;
    }

    /// <summary>
    /// Whether a view names the assembly: its name (<c>@addTagHelper *, X</c>), a namespace it
    /// declares types in, or a type it declares that the project can see and does not declare a
    /// type of the same name itself. Mirrors the test <c>surface-score</c> applies.
    /// </summary>
    private static bool NamedInViews(HashSet<string> razorNames, Compilation compilation, IAssemblySymbol assembly)
    {
        if (razorNames.Contains(assembly.Name)) return true;
        var own = TypesOf(compilation.Assembly.GlobalNamespace).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        return TypesOf(assembly.GlobalNamespace).Any(type => compilation.IsSymbolAccessibleWithin(type, compilation.Assembly)
            && (razorNames.Contains(type.ContainingNamespace.ToDisplayString()) || (!own.Contains(type.Name) && razorNames.Contains(type.Name))));
    }

    private static IEnumerable<INamedTypeSymbol> TypesOf(INamespaceSymbol ns) =>
        ns.GetTypeMembers().Concat(ns.GetNamespaceMembers().SelectMany(TypesOf));

    /// <summary>
    /// Removes the pruned references from the workspace, and with them each reference a project
    /// only had because MSBuild flowed it through one: one its declared graph reached before the
    /// prune and no longer does.
    /// </summary>
    private static async Task<(Solution Solution, string? DownstreamViewBlocker)> WithoutFlowedReferencesAsync(
        Solution solution, Dictionary<ProjectId, string> paths,
        Dictionary<ProjectId, HashSet<ProjectId>> before, Dictionary<ProjectId, HashSet<ProjectId>> unconditional,
        List<(string From, string To)> pruned, CancellationToken ct)
    {
        if (pruned.Count == 0) return (solution, null);
        var after = before.ToDictionary(kv => kv.Key, kv => new HashSet<ProjectId>(kv.Value));
        var knownAfter = unconditional.ToDictionary(kv => kv.Key, kv => new HashSet<ProjectId>(kv.Value));
        var changed = new HashSet<ProjectId>();
        var possibleLoss = new HashSet<ProjectId>();
        var evaluated = solution.GetProjectDependencyGraph();
        foreach (var (from, to) in pruned)
            foreach (var id in after.Keys.Where(id => PathComparer.Equals(paths[id], from)))
            {
                var matching = knownAfter[id].Where(target => PathComparer.Equals(paths[target], to)).ToArray();
                if (matching.Length == 0)
                    return (solution, $"Cannot prune '{to}': the edited item in '{from}' does not match an evaluated project reference.");
                foreach (var target in matching)
                {
                    after[id].Remove(target);
                    knownAfter[id].Remove(target);
                    possibleLoss.Add(target);
                    possibleLoss.UnionWith(evaluated.GetProjectsThatThisProjectTransitivelyDependsOn(target));
                }
                changed.Add(id);
            }
        var affected = changed.Concat(changed.SelectMany(id => evaluated.GetProjectsThatTransitivelyDependOnThisProject(id)))
            .ToHashSet();

        // Parse transitive PackageReferences per csproj so we don't prune a project reference that
        // is a consumer's only path to a NuGet package (Roslyn keeps resolved MetadataReferences in
        // memory even after RemoveProjectReference, so the in-memory compile would falsely pass).
        var packagesByProject = new Dictionary<string, HashSet<string>>(PathComparer);
        foreach (var path in paths.Values.Distinct(PathComparer))
            packagesByProject[path] = TransitivePackageReferences(path);

        var result = solution;
        foreach (var id in affected)
        {
            var project = solution.GetProject(id)!;
            if (!paths.TryGetValue(id, out var path)) continue;
            var beforeReach = Reach(before, id);
            var afterReach = Reach(after, id);
            var lost = new HashSet<ProjectId>(beforeReach);
            lost.ExceptWith(afterReach);
            var knownReach = Reach(knownAfter, id);
            foreach (var reference in project.ProjectReferences)
            {
                var target = reference.ProjectId;
                if (possibleLoss.Contains(target) && !knownReach.Contains(target) && !lost.Contains(target))
                    return (solution, $"Cannot prune reference(s): the evaluated reference from {project.Name} to " +
                        $"{solution.GetProject(target)?.Name} has a conditional or imported path that cannot be verified.");
            }
            if (lost.Count == 0) continue;

            var remainingPackages = new HashSet<string>(packagesByProject.GetValueOrDefault(path) ?? [], StringComparer.OrdinalIgnoreCase);
            foreach (var keptPath in afterReach.Select(id => paths[id]))
                if (packagesByProject.TryGetValue(keptPath, out var keptPkgs))
                    remainingPackages.UnionWith(keptPkgs);

            var lostPackages = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var lostPath in lost.Select(id => paths[id]))
                if (packagesByProject.TryGetValue(lostPath, out var pkgs))
                    foreach (var pkg in pkgs)
                        if (!remainingPackages.Contains(pkg))
                            lostPackages.Add(pkg);

            if (lostPackages.Count > 0)
                return (solution, $"Cannot prune reference(s): {project.Name} would lose transitive PackageReference(s) ({string.Join(", ", lostPackages)}) supplied through pruned project reference(s). Add direct PackageReference(s) if needed.");

            var razorNames = SurfaceScoreEngine.RazorNames(project);
            Compilation? compilation = razorNames.Count > 0 ? await project.GetCompilationAsync(ct) : null;

            foreach (var reference in project.ProjectReferences)
            {
                if (!lost.Contains(reference.ProjectId)) continue;
                var targetProject = solution.GetProject(reference.ProjectId)!;

                if (compilation is not null && razorNames.Count > 0)
                {
                    var targetAssembly = compilation.References
                        .Select(compilation.GetAssemblyOrModuleSymbol)
                        .OfType<IAssemblySymbol>()
                        .FirstOrDefault(a => string.Equals(a.Name, targetProject.AssemblyName, StringComparison.Ordinal));
                    if (targetAssembly is not null && NamedInViews(razorNames, compilation, targetAssembly))
                        return (solution, $"Cannot prune reference(s): a Razor view in downstream project {project.Name} names {targetProject.AssemblyName}.");
                }
                result = result.RemoveProjectReference(project.Id, reference);
            }
        }
        return (result, null);
    }

    /// <summary>
    /// Package IDs declared via <c>&lt;PackageReference Include="..."/&gt;</c> in <paramref name="csprojPath"/>
    /// that flow transitively to referencing projects (excludes <c>PrivateAssets="all"</c> / <c>compile</c>).
    /// </summary>
    private static HashSet<string> TransitivePackageReferences(string csprojPath)
    {
        var packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(csprojPath)) return packages;
        XDocument doc;
        try { doc = XDocument.Load(csprojPath); }
        catch { return packages; }

        foreach (var element in doc.Descendants().Where(e => e.Name.LocalName == "PackageReference"))
        {
            var privateAssets = Setting(element, "PrivateAssets");
            if (privateAssets is not null)
            {
                var tokens = privateAssets.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Any(t => t.Equals("all", StringComparison.OrdinalIgnoreCase) || t.Equals("compile", StringComparison.OrdinalIgnoreCase)))
                    continue;
            }
            var include = element.Attribute("Include")?.Value;
            if (string.IsNullOrWhiteSpace(include)) continue;
            foreach (var id in include.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                packages.Add(id);
        }
        return packages;
    }

    private static HashSet<ProjectId> Reach(Dictionary<ProjectId, HashSet<ProjectId>> graph, ProjectId from)
    {
        var seen = new HashSet<ProjectId>();
        var pending = new Stack<ProjectId>([from]);
        while (pending.Count > 0)
            foreach (var next in graph.GetValueOrDefault(pending.Pop()) ?? [])
                if (seen.Add(next)) pending.Push(next);
        return seen;
    }

    /// <summary>
    /// The csproj text without the <c>&lt;ProjectReference&gt;</c> elements naming
    /// <paramref name="targets"/>: each cut out with its line when it has the line to itself, and
    /// an <c>&lt;ItemGroup&gt;</c> left with nothing in it cut out whole. Everything else is kept
    /// byte for byte.
    /// </summary>
    private static (string Text, HashSet<string> Removed, string? Error) WithoutReferences(string text, string csprojPath,
        IReadOnlySet<string> targets)
    {
        XDocument doc;
        try { doc = XDocument.Parse(text, LoadOptions.SetLineInfo | LoadOptions.PreserveWhitespace); }
        catch (XmlException e) { return (text, [], $"{csprojPath} is not well-formed XML: {e.Message}"); }

        var items = ReferenceItems(doc, csprojPath).ToArray();
        var blocked = items.Where(i => !i.Unconditional).SelectMany(i => i.Paths).ToHashSet(PathComparer);
        var removedTargets = new HashSet<string>(PathComparer);
        var removed = new List<XElement>();
        foreach (var item in items)
        {
            var matching = item.Paths.Count(p => targets.Contains(p) && !blocked.Contains(p));
            if (matching == 0) continue;
            if (matching < item.IncludeCount)
                return (text, [], $"the ProjectReference on line {((IXmlLineInfo)item.Element).LineNumber} also lists other projects or unverified references; split it first");
            removed.Add(item.Element);
            removedTargets.UnionWith(item.Paths);
        }

        if (removed.Count == 0) return (text, removedTargets, null);
        var lineStarts = LineStarts(text);
        var elements = ElementSpans(text, lineStarts);
        var spans = new List<(int Start, int End)>();
        foreach (var group in removed.GroupBy(e => e.Parent))
        {
            // An ItemGroup holding nothing else — no other element, no comment, no text — goes too.
            var parent = group.Key;
            var emptied = parent is { Name.LocalName: "ItemGroup" }
                && parent.Nodes().All(n => n is XElement e ? group.Contains(e) : n is XText t && string.IsNullOrWhiteSpace(t.Value));
            spans.AddRange(emptied
                ? [WithoutBlankLineBefore(text, LineSpan(text, Span(parent!)))]
                : group.Select(e => LineSpan(text, Span(e))));
        }

        var result = text;
        foreach (var (start, end) in spans.OrderByDescending(s => s.Start))
            result = result.Remove(start, end - start);
        try
        {
            var parsed = XDocument.Parse(result);
            var expected = items.Where(i => !removed.Contains(i.Element)).SelectMany(i => i.Paths).ToArray();
            var actual = ReferenceItems(parsed, csprojPath).SelectMany(i => i.Paths).ToArray();
            if (!expected.SequenceEqual(actual, PathComparer))
                return (text, [], "the edited project references do not match the planned removal");
        }
        catch (XmlException e) { return (text, [], $"the edited project is not well-formed XML: {e.Message}"); }
        return (result, removedTargets, null);

        (int Start, int End) Span(XElement element)
        {
            var info = (IXmlLineInfo)element;
            var start = lineStarts[info.LineNumber - 1] + info.LinePosition - 2;
            return (start, elements[start]);
        }
    }

    private sealed record ReferenceItem(XElement Element, string[] Paths, int IncludeCount, bool Unconditional);

    private static IEnumerable<ReferenceItem> ReferenceItems(XDocument doc, string path)
    {
        var dir = Path.GetDirectoryName(path)!;
        var references = doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference").ToArray();
        var altersReferences = references.Any(e => e.Attribute("Remove") is not null || e.Attribute("Update") is not null);
        foreach (var element in references)
        {
            // These references order builds or run analyzers without making their assembly available.
            if (Setting(element, "ReferenceOutputAssembly") is { } roa && roa.Equals("false", StringComparison.OrdinalIgnoreCase)) continue;
            if (Setting(element, "OutputItemType") is { } oit && oit.Contains("Analyzer", StringComparison.OrdinalIgnoreCase)) continue;
            var includes = (element.Attribute("Include")?.Value ?? "")
                .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var paths = includes.Where(i => i.IndexOfAny(['$', '@', '%', '*', '?']) < 0)
                .Select(i => Path.GetFullPath(Path.Combine(dir, i.Replace('\\', Path.DirectorySeparatorChar)))).ToArray();
            var unconditional = !altersReferences && element.Parent is { Name.LocalName: "ItemGroup" } group && group.Parent == doc.Root
                && element.Attribute("Exclude") is null
                && !element.Ancestors().Concat(element.DescendantsAndSelf()).Any(e => e.Attribute("Condition") is not null);
            yield return new ReferenceItem(element, paths, includes.Length, unconditional);
        }
    }

    private static string? Setting(XElement element, string name) =>
        element.Attribute(name)?.Value ?? element.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;

    private static List<int> LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            if (text[i] is '\n' or '\r') starts.Add(i + 1);
        }
        return starts;
    }

    /// <summary>Pairs real start and end tags, so comment text cannot be mistaken for an end tag.</summary>
    private static Dictionary<int, int> ElementSpans(string text, List<int> lineStarts)
    {
        using var source = new StringReader(text);
        using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Parse, XmlResolver = null });
        var info = (IXmlLineInfo)reader;
        var spans = new Dictionary<int, int>();
        var starts = new Stack<int>();
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                var start = lineStarts[info.LineNumber - 1] + info.LinePosition - 2;
                if (reader.IsEmptyElement) spans.Add(start, TagEnd(text, start) + 1);
                else starts.Push(start);
            }
            else if (reader.NodeType == XmlNodeType.EndElement)
            {
                var endTag = lineStarts[info.LineNumber - 1] + info.LinePosition - 3;
                spans.Add(starts.Pop(), TagEnd(text, endTag) + 1);
            }
        }
        return spans;
    }

    /// <summary>The '>' closing the tag opened at <paramref name="start"/>, skipping quoted attribute values.</summary>
    private static int TagEnd(string text, int start)
    {
        char quote = '\0';
        for (int i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; }
            else if (c is '"' or '\'') quote = c;
            else if (c == '>') return i;
        }
        return text.Length - 1;
    }

    /// <summary>Widens a span to its whole line(s), line break included, when only whitespace shares them.</summary>
    private static (int Start, int End) LineSpan(string text, (int Start, int End) span)
    {
        var lineStart = span.Start;
        while (lineStart > 0 && text[lineStart - 1] is ' ' or '\t') lineStart--;
        var lineEnd = span.End;
        while (lineEnd < text.Length && text[lineEnd] is ' ' or '\t') lineEnd++;

        var ownsLine = (lineStart == 0 || text[lineStart - 1] is '\n' or '\r')
            && (lineEnd == text.Length || text[lineEnd] is '\n' or '\r');
        if (!ownsLine) return span;

        if (lineEnd < text.Length && text[lineEnd] == '\r') lineEnd++;
        if (lineEnd < text.Length && text[lineEnd] == '\n') lineEnd++;
        return (lineStart, lineEnd);
    }

    /// <summary>
    /// Widens a removed block of whole lines over the blank line before it when a blank line or a
    /// closing tag follows, so dropping an ItemGroup does not leave two blank lines behind.
    /// </summary>
    private static (int Start, int End) WithoutBlankLineBefore(string text, (int Start, int End) span)
    {
        if (span.Start == 0 || text[span.Start - 1] is not ('\n' or '\r')) return span;
        var blankStart = span.Start - (span.Start >= 2 && text[span.Start - 2] == '\r' && text[span.Start - 1] == '\n' ? 2 : 1);
        while (blankStart > 0 && text[blankStart - 1] is ' ' or '\t') blankStart--;
        if (blankStart == 0 || text[blankStart - 1] is not ('\n' or '\r')) return span;

        var next = span.End;
        while (next < text.Length && text[next] is ' ' or '\t') next++;
        var followedByBlankOrClose = next == text.Length || text[next] is '\n' or '\r'
            || string.CompareOrdinal(text, next, "</", 0, 2) == 0;
        return followedByBlankOrClose ? (blankStart, span.End) : span;
    }
}
