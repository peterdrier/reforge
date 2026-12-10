using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reforge;

/// <summary>
/// Size of one section's test corpus. Non-blank lines, files, and the number of test projects that
/// resolved to the section, plus the same LOC as a percentage of the section's production LOC.
/// </summary>
/// <remarks>Size only. The test score built on it is <see cref="TestValue"/>, kept out of the main total.</remarks>
public sealed record TestMass(int Loc, int Files, int Projects, int LocVsProdPercent, int Methods = 0)
{
    public static readonly TestMass Empty = new(0, 0, 0, 0);
}

/// <summary>
/// A section's test value: its test mass and coverage beside production, and a test score of its
/// own. The test score is the <c>testSize</c> charge, test tokens past the free share of production;
/// it is reported apart and never enters the main total, so tests and coverage (given or not)
/// cannot move the main score.
/// </summary>
public sealed record TestValue(int Score, TestMass Mass, double? MethodsPerClass, double? TokenRatio, int? CoveragePercent)
{
    /// <summary>Ratios are null where production has nothing to divide by.</summary>
    public static TestValue Of(int score, TestMass mass, int prodClasses, int testTokens, int prodTokens, SectionCoverage coverage) => new(
        score, mass,
        prodClasses == 0 ? null : Math.Round((double)mass.Methods / prodClasses, 3),
        prodTokens == 0 ? null : Math.Round((double)testTokens / prodTokens, 3),
        coverage.HasData ? coverage.Percent : null);
}

/// <summary>
/// Measures the test corpus the scoring passes never see and attributes it to sections.
/// </summary>
/// <remarks>
/// <para>Test projects are excluded from the classified corpus by construction — everything in one
/// is public, so every surface rule would fire on code no other section can call. That exclusion
/// also means a section's test mass is invisible in a report that otherwise describes its whole
/// size, which is what this fills in.</para>
/// <para>A test project's section comes from its <b>non-test project references</b>, never from its
/// own name: <c>X.Tests</c> and <c>X.IntegrationTests</c> must land in the same place, and a test
/// project named after nothing in particular still tests something. Where the references span
/// several sections the project name breaks the tie, then the section its own source names most;
/// where nothing breaks it the project is reported unattributed rather than folded into whichever
/// section sorted first.</para>
/// </remarks>
public static class TestMassAnalyzer
{
    /// <summary>
    /// Test mass per section, the solution rollup, and the test projects that could not be
    /// attributed (project name + the reason, for the diagnostic).
    /// </summary>
    public static async Task<(Dictionary<string, TestMass> BySection, TestMass Solution, List<string> Unattributed)>
        AnalyzeAsync(
            Solution solution,
            IReadOnlyList<ClassifiedType> classified,
            Dictionary<string, SectionMetrics> metricsBySection,
            CancellationToken ct)
    {
        // Assembly -> section, read off the classified corpus rather than re-derived: that map is
        // what every score in the report was grouped by, so an attribution computed a second way
        // could disagree with it.
        var sectionByAssembly = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in classified)
        {
            var assembly = c.Type.ContainingAssembly?.Name;
            if (assembly is not null) sectionByAssembly[assembly] = c.Group;
        }

        var loc = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var methods = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var projects = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var unattributed = new List<string>();
        int solutionLoc = 0, solutionFiles = 0, solutionProjects = 0, solutionMethods = 0;

        foreach (var group in SolutionWalker.GroupByProjectFile(solution))
        {
            if (ct.IsCancellationRequested) break;
            var project = group[0];
            if (!SolutionClassifier.IsTestProject(project)) continue;

            var (projectLoc, projectFiles, projectMethods) = await MeasureAsync(group, ct);
            if (projectFiles == 0) continue;

            solutionLoc += projectLoc;
            solutionMethods += projectMethods;
            solutionFiles += projectFiles;
            solutionProjects++;

            var section = await AttributeAsync(group, solution, sectionByAssembly, ct);
            if (section is null)
            {
                unattributed.Add(project.Name);
                continue;
            }

            loc[section] = loc.GetValueOrDefault(section) + projectLoc;
            methods[section] = methods.GetValueOrDefault(section) + projectMethods;
            files[section] = files.GetValueOrDefault(section) + projectFiles;
            projects[section] = projects.GetValueOrDefault(section) + 1;
        }

        var bySection = loc.Keys.ToDictionary(
            s => s,
            s => new TestMass(loc[s], files[s], projects[s], Ratio(loc[s], metricsBySection.GetValueOrDefault(s)?.LocProd ?? 0), methods[s]),
            StringComparer.OrdinalIgnoreCase);

        int prodLoc = metricsBySection.Values.Sum(m => m.LocProd);
        return (bySection, new TestMass(solutionLoc, solutionFiles, solutionProjects, Ratio(solutionLoc, prodLoc), solutionMethods), unattributed);
    }

    /// <summary>
    /// The text of every handwritten file in each section's attributed test projects, by the same
    /// filters and attribution <see cref="AnalyzeAsync"/> measures LOC with. Unattributed projects
    /// are left out. Feeds the token figures that <c>testSize</c> prices.
    /// </summary>
    public static async Task<Dictionary<string, List<(string Path, string Text)>>> CollectFilesAsync(
        Solution solution, IReadOnlyList<ClassifiedType> classified, CancellationToken ct)
    {
        var sectionByAssembly = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in classified)
            if (c.Type.ContainingAssembly?.Name is { } assembly) sectionByAssembly[assembly] = c.Group;

        var result = new Dictionary<string, List<(string, string)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in SolutionWalker.GroupByProjectFile(solution))
        {
            var project = group[0];
            if (!SolutionClassifier.IsTestProject(project)) continue;
            if (await AttributeAsync(group, solution, sectionByAssembly, ct) is not { } section) continue;
            if (!result.TryGetValue(section, out var files)) result[section] = files = new List<(string, string)>();
            foreach (var document in await HandwrittenDocumentsAsync(group, ct))
                files.Add((document.FilePath!, (await document.GetTextAsync(ct)).ToString()));
        }
        return result;
    }

    /// <summary>
    /// Test LOC as a percentage of production LOC. 0 when the section has no production LOC — the
    /// ratio is undefined there, and reporting a large number for "tests against nothing" would
    /// read as the opposite of what it is.
    /// </summary>
    private static int Ratio(int testLoc, int prodLoc) =>
        prodLoc == 0 ? 0 : (int)Math.Round(testLoc * 100.0 / prodLoc);

    /// <summary>
    /// Non-blank lines, file count and test methods for one test project, excluding generated files
    /// (the same exclusion <see cref="SectionMetricsAnalyzer"/> applies to production code).
    /// </summary>
    private static async Task<(int Loc, int Files, int Methods)> MeasureAsync(IReadOnlyList<Project> copies, CancellationToken ct)
    {
        int loc = 0, files = 0, methods = 0;
        foreach (var document in await HandwrittenDocumentsAsync(copies, ct))
        {
            if (ct.IsCancellationRequested) break;
            var text = await document.GetTextAsync(ct);
            files++;
            foreach (var line in text.Lines)
                if (!string.IsNullOrWhiteSpace(line.ToString())) loc++;
            if (await document.GetSyntaxRootAsync(ct) is not { } root) continue;
            var attributed = root.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => m.AttributeLists.Count > 0).ToList();
            if (attributed.Count == 0) continue;
            var model = await document.GetSemanticModelAsync(ct);
            methods += attributed.Count(m => IsTestMethod(m, model));
        }
        return (loc, files, methods);
    }

    private static async Task<List<Document>> HandwrittenDocumentsAsync(IReadOnlyList<Project> copies, CancellationToken ct)
    {
        var seen = new HashSet<string>(SolutionWalker.PathComparer);
        var documents = new List<Document>();
        foreach (var project in copies)
            foreach (var document in await HandwrittenDocumentsAsync(project, ct))
                if (seen.Add(Path.GetFullPath(document.FilePath!)))
                    documents.Add(document);
        return documents;
    }

    /// <summary>xUnit, NUnit and MSTest test attributes, by fully qualified name.</summary>
    private static readonly HashSet<string> KnownTestAttributes = new(StringComparer.Ordinal)
    {
        "Xunit.FactAttribute", "Xunit.TheoryAttribute",
        "NUnit.Framework.TestAttribute", "NUnit.Framework.TestCaseAttribute", "NUnit.Framework.TestCaseSourceAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.DataTestMethodAttribute",
    };

    /// <summary>
    /// Test attribute simple names without the <c>Attribute</c> suffix, for attributes the semantic
    /// model cannot resolve (missing reference, degraded build).
    /// </summary>
    private static readonly HashSet<string> TestAttributeNames = new(StringComparer.Ordinal)
    {
        "Fact", "Theory", "SkippableFact", "SkippableTheory",
        "Test", "TestCase", "TestCaseSource", "TestMethod", "DataTestMethod",
    };

    private static readonly SymbolDisplayFormat QualifiedName = SymbolDisplayFormat.FullyQualifiedFormat
        .WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted);

    /// <summary>
    /// A method carrying a test attribute: a parameterized test counts once. With a semantic model
    /// the attribute counts when it or a class in its base chain is a known test attribute, so a
    /// project's own <c>[MyFact] : FactAttribute</c> counts and an unrelated <c>TestAttribute</c> does
    /// not. An attribute (or base) that does not resolve falls back to its name.
    /// </summary>
    internal static bool IsTestMethod(MethodDeclarationSyntax method, SemanticModel? model) =>
        method.AttributeLists.SelectMany(l => l.Attributes).Any(a =>
            model?.GetTypeInfo(a).Type is INamedTypeSymbol { TypeKind: not TypeKind.Error } type
                ? IsTestAttribute(type)
                : TestAttributeNames.Contains(StripSuffix(SimpleName(a.Name))));

    private static bool IsTestAttribute(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? t = type; t is not null; t = t.BaseType)
        {
            if (t.TypeKind == TypeKind.Error) return TestAttributeNames.Contains(StripSuffix(t.Name));
            if (KnownTestAttributes.Contains(t.OriginalDefinition.ToDisplayString(QualifiedName))) return true;
        }
        return false;
    }

    private static string SimpleName(NameSyntax name) => name switch
    {
        QualifiedNameSyntax q => q.Right.Identifier.Text,
        AliasQualifiedNameSyntax q => q.Name.Identifier.Text,
        SimpleNameSyntax n => n.Identifier.Text,
        _ => "",
    };

    private static string StripSuffix(string name) =>
        name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name;

    private static async Task<List<Document>> HandwrittenDocumentsAsync(Project project, CancellationToken ct)
    {
        // Build intermediates too. This walks a project's documents rather than its symbols, so it
        // sees what the SDK adds under obj/ (AssemblyInfo, InternalsVisibleTo shims), which is not
        // test code anyone wrote and would otherwise be counted per project.
        var documents = new List<Document>();
        foreach (var d in project.Documents)
            if (d.FilePath is not null && !IsBuildIntermediate(d.FilePath)
                && await d.GetSyntaxTreeAsync(ct) is { } tree && !GeneratedCode.IsGenerated(tree))
                documents.Add(d);
        return documents;
    }

    private static bool IsBuildIntermediate(string path)
    {
        var p = path.Replace('\\', '/');
        return p.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/bin/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The section a test project tests, or null when its references don't say.
    /// </summary>
    /// <remarks>
    /// Candidates are the sections of its non-test project references. One candidate is the answer.
    /// Several — a test project referencing three sections' assemblies — are broken by which
    /// candidate the project's own name names as a run of whole dotted segments, so
    /// <c>Humans.Shifts.IntegrationTests</c> referencing Shifts and Users resolves to Shifts. That
    /// is the name used as a tie-break only, never as the attribution itself. A name that names none
    /// falls to <see cref="MostNamedAsync"/>.
    /// </remarks>
    private static async Task<string?> AttributeAsync(
        IReadOnlyList<Project> copies, Solution solution, Dictionary<string, string> sectionByAssembly, CancellationToken ct)
    {
        var project = copies[0];
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var reference in project.ProjectReferences)
        {
            var referenced = solution.GetProject(reference.ProjectId);
            if (referenced is null || SolutionClassifier.IsTestProject(referenced)) continue;
            if (sectionByAssembly.TryGetValue(referenced.AssemblyName, out var section)) candidates.Add(section);
        }

        if (candidates.Count == 0) return null;
        if (candidates.Count == 1) return candidates.First();

        var named = candidates
            .Where(s => NamesSection(project.Name, s))
            .OrderByDescending(s => s.Length)
            .ToList();
        return named.Count > 0 ? named[0] : await MostNamedAsync(copies, candidates, sectionByAssembly, ct);
    }

    /// <summary>
    /// The candidate section whose types and members the test project's own source names most often,
    /// or null when two lead with the same count or none is named at all. A layered repo's
    /// <c>Ordering.Tests</c> references Domain, Application and Infrastructure alike; what it calls is
    /// what it tests.
    /// </summary>
    private static async Task<string?> MostNamedAsync(IReadOnlyList<Project> copies, HashSet<string> candidates,
        Dictionary<string, string> sectionByAssembly, CancellationToken ct)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var document in await HandwrittenDocumentsAsync(copies, ct))
        {
            if (await document.GetSyntaxRootAsync(ct) is not { } root
                || await document.GetSemanticModelAsync(ct) is not { } model) continue;
            foreach (var name in root.DescendantNodes().OfType<SimpleNameSyntax>())
            {
                if (name is IdentifierNameSyntax { IsVar: true }) continue;
                var symbol = model.GetSymbolInfo(name, ct).Symbol;
                if (symbol is null or INamespaceSymbol
                    || symbol.ContainingAssembly?.Name is not { } assembly
                    || !sectionByAssembly.TryGetValue(assembly, out var section)
                    || !candidates.Contains(section)) continue;
                counts[section] = counts.GetValueOrDefault(section) + 1;
            }
        }

        var ranked = counts.OrderByDescending(kv => kv.Value).Take(2).ToList();
        return ranked.Count > 0 && (ranked.Count == 1 || ranked[0].Value > ranked[1].Value) ? ranked[0].Key : null;
    }

    /// <summary>
    /// Whether a project name names a section as a run of whole dotted segments —
    /// <c>Humans.Shifts.Tests</c> names <c>Shifts</c>, <c>Humans.Campus.Tests</c> does not name
    /// <c>Camp</c>. A substring test would attribute the second one's entire LOC to a section it
    /// never references by name, and the tie-break has no other check to catch it.
    /// </summary>
    private static bool NamesSection(string projectName, string section) =>
        $".{projectName}.".Contains($".{section}.", StringComparison.OrdinalIgnoreCase);
}
