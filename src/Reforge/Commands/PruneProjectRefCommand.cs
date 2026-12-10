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

        var pathOfAssembly = solution.Projects.Where(p => p.FilePath is not null)
            .GroupBy(p => p.AssemblyName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => Path.GetFullPath(g.First().FilePath!), StringComparer.Ordinal);
        var solutionAssemblies = pathOfAssembly.Keys.ToHashSet(StringComparer.Ordinal);

        // csproj -> referenced csproj, as declared, for the MSBuild flow below.
        var declared = new Dictionary<string, HashSet<string>>(PathComparer);
        foreach (var project in solution.Projects.Where(p => p.FilePath is not null))
        {
            var path = Path.GetFullPath(project.FilePath!);
            if (!declared.TryGetValue(path, out var targets))
                declared[path] = targets = new HashSet<string>(PathComparer);
            foreach (var reference in SurfaceScoreEngine.DeclaredProjectReferences(project, solution))
                if (pathOfAssembly.TryGetValue(reference.Assembly, out var target)) targets.Add(target);
        }

        var pruned = new List<(string From, string To)>();
        var fileEdits = new List<FileEdit>();
        foreach (var group in groups)
        {
            var first = group.First();
            if (projectName is null
                && (SolutionClassifier.IsTestProject(first) || first.CompilationOptions?.OutputKind is not OutputKind.DynamicallyLinkedLibrary))
                continue;

            var unused = new HashSet<string>(StringComparer.Ordinal);
            var firstTarget = true;
            foreach (var project in group)
            {
                if (await project.GetCompilationAsync(ct) is not { } compilation) continue;
                var used = UsedAssemblies(project, compilation, solutionAssemblies, ct);
                var notUsed = SurfaceScoreEngine.DeclaredProjectReferences(project, solution)
                    .Select(d => d.Assembly).Where(a => !used.Contains(a));
                if (firstTarget) unused.UnionWith(notUsed);
                else unused.IntersectWith(notUsed);
                firstTarget = false;
            }
            if (unused.Count == 0) continue;

            var targets = unused.Select(a => pathOfAssembly[a]).ToHashSet(PathComparer);
            var (text, readError) = TransformRunner.ReadText(group.Key);
            if (text is null)
                return new TransformRefusal($"Cannot prune {first.Name}: {readError}.");
            var (newText, editError) = WithoutReferences(text, group.Key, targets);
            if (editError is not null)
                return new TransformRefusal($"Cannot prune {first.Name}: {editError}.");

            fileEdits.Add(new FileEdit(group.Key, text, newText));
            pruned.AddRange(targets.Select(t => (group.Key, t)));
        }

        var (verifiedSolution, downstreamViewBlocker) = await WithoutFlowedReferencesAsync(solution, declared, pruned, ct);
        if (downstreamViewBlocker is not null)
            return new TransformRefusal(downstreamViewBlocker);
        return new TransformPlan(verifiedSolution, fileEdits);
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
        Solution solution, Dictionary<string, HashSet<string>> declared,
        List<(string From, string To)> pruned, CancellationToken ct)
    {
        if (pruned.Count == 0) return (solution, null);
        var after = declared.ToDictionary(kv => kv.Key, kv => new HashSet<string>(kv.Value, PathComparer), PathComparer);
        foreach (var (from, to) in pruned) after[from].Remove(to);

        // Parse transitive PackageReferences per csproj so we don't prune a project reference that
        // is a consumer's only path to a NuGet package (Roslyn keeps resolved MetadataReferences in
        // memory even after RemoveProjectReference, so the in-memory compile would falsely pass).
        var packagesByProject = new Dictionary<string, HashSet<string>>(PathComparer);
        foreach (var path in declared.Keys)
            packagesByProject[path] = TransitivePackageReferences(path);

        var result = solution;
        foreach (var project in solution.Projects.Where(p => p.FilePath is not null))
        {
            var path = Path.GetFullPath(project.FilePath!);
            var beforeReach = Reach(declared, path);
            var afterReach = Reach(after, path);
            var lost = new HashSet<string>(beforeReach, PathComparer);
            lost.ExceptWith(afterReach);
            if (lost.Count == 0) continue;

            var remainingPackages = new HashSet<string>(packagesByProject.GetValueOrDefault(path) ?? [], StringComparer.OrdinalIgnoreCase);
            foreach (var keptPath in afterReach)
                if (packagesByProject.TryGetValue(keptPath, out var keptPkgs))
                    remainingPackages.UnionWith(keptPkgs);

            var lostPackages = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var lostPath in lost)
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
                if (solution.GetProject(reference.ProjectId) is not { FilePath: { } targetPath } targetProject) continue;
                if (!lost.Contains(Path.GetFullPath(targetPath))) continue;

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

    private static HashSet<string> Reach(Dictionary<string, HashSet<string>> graph, string from)
    {
        var seen = new HashSet<string>(PathComparer);
        var pending = new Stack<string>([from]);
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
    internal static (string Text, string? Error) WithoutReferences(string text, string csprojPath, IReadOnlySet<string> targets)
    {
        XDocument doc;
        try { doc = XDocument.Parse(text, LoadOptions.SetLineInfo | LoadOptions.PreserveWhitespace); }
        catch (XmlException e) { return (text, $"{csprojPath} is not well-formed XML: {e.Message}"); }

        var dir = Path.GetDirectoryName(csprojPath)!;
        var removed = new List<XElement>();
        foreach (var element in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
        {
            // Not an assembly reference, so never one DeclaredProjectReferences judged unused.
            if (Setting(element, "ReferenceOutputAssembly") is { } roa && roa.Equals("false", StringComparison.OrdinalIgnoreCase)) continue;
            if (Setting(element, "OutputItemType") is { } oit && oit.Contains("Analyzer", StringComparison.OrdinalIgnoreCase)) continue;
            var includes = (element.Attribute("Include")?.Value ?? "")
                .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var matching = includes.Count(i => !i.Contains("$(", StringComparison.Ordinal)
                && targets.Contains(Path.GetFullPath(Path.Combine(dir, i.Replace('\\', Path.DirectorySeparatorChar)))));
            if (matching == 0) continue;
            if (matching < includes.Length)
                return (text, $"the ProjectReference on line {((IXmlLineInfo)element).LineNumber} also lists other projects; split it first");
            removed.Add(element);
        }

        var lineStarts = LineStarts(text);
        var spans = new List<(int Start, int End)>();
        foreach (var group in removed.GroupBy(e => e.Parent))
        {
            // An ItemGroup holding nothing else — no other element, no comment, no text — goes too.
            var parent = group.Key;
            var emptied = parent is { Name.LocalName: "ItemGroup" }
                && parent.Nodes().All(n => n is XElement e ? group.Contains(e) : n is XText t && string.IsNullOrWhiteSpace(t.Value));
            spans.AddRange(emptied
                ? [WithoutBlankLineBefore(text, LineSpan(text, ElementSpan(text, lineStarts, parent!)))]
                : group.Select(e => LineSpan(text, ElementSpan(text, lineStarts, e))));
        }

        var result = text;
        foreach (var (start, end) in spans.OrderByDescending(s => s.Start))
            result = result.Remove(start, end - start);
        return (result, null);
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

    /// <summary>The element from its <c>&lt;</c> to the end of its end tag, or of its start tag if self-closing.</summary>
    private static (int Start, int End) ElementSpan(string text, List<int> lineStarts, XElement element)
    {
        var info = (IXmlLineInfo)element;
        // The line position is that of the name, one past the '<'.
        var start = lineStarts[info.LineNumber - 1] + info.LinePosition - 2;
        var close = TagEnd(text, start);
        if (text[close - 1] == '/') return (start, close + 1);

        var endTag = text.IndexOf("</" + element.Name.LocalName, close, StringComparison.Ordinal);
        return (start, text.IndexOf('>', endTag) + 1);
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
