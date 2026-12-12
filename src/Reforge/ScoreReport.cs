// The shapes the engine produces. Split out of SurfaceScoreEngine.cs so the engine files
// hold rules and this one holds the contract every consumer (JSON, Markdown, baseline
// comparison) reads.

namespace Reforge;

/// <summary>
/// Single point on the score: the rule that fired, the symbol it fired against,
/// and the points it contributed. Surfaced in the Markdown report's top-offenders
/// section so the reader can act on the score.
/// </summary>
public sealed record ScoreEntry(
    string Rule,
    int Points,
    string Symbol,
    string Group,
    string File,
    int Line,
    string? Detail)
{
    /// <summary>
    /// Which assembly declared the scored symbol: <c>contracts</c> for an assembly named
    /// <c>&lt;Section&gt;.Contracts</c>, <c>main</c> for everything else. A satellite folds into its
    /// home's group (see <see cref="AssemblySections"/>); this keeps the origin the fold discards.
    /// </summary>
    public string Origin { get; init; } = ScoreOrigin.Main;

    /// <summary>
    /// True when the contracts-assembly multiplier was applied to <see cref="Points"/>. Recorded
    /// so a reader who sees a 10-point DTO property can tell a doubled 5 from a weight change.
    /// </summary>
    public bool Multiplied { get; init; }
}

/// <summary>Origins a <see cref="ScoreEntry"/> can carry. Strings, not an enum, to keep the JSON stable.</summary>
public static class ScoreOrigin
{
    public const string Main = "main";
    public const string Contracts = "contracts";
}

public sealed class GroupScore
{
    public string Name { get; init; } = "";
    /// <summary>Combined total (surface + implementation shape). Informational; not an optimization target.</summary>
    public int Total { get; set; }
    /// <summary>Durable public-surface + dependency-use + return-shape points.</summary>
    public int SurfaceTotal { get; set; }
    /// <summary>Implementation-complexity points (cognitive complexity, size, dispatchers).</summary>
    public int ImplementationShapeTotal { get; set; }
    public Dictionary<string, int> ByRule { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ScoreEntry> Entries { get; } = new();

    /// <summary>Surface points declared in the section's own assembly.</summary>
    public int MainSurfaceTotal { get; set; }

    /// <summary>
    /// Surface points declared in the section's satellite <c>&lt;Section&gt;.Contracts</c>
    /// assembly, after the multiplier. Reported beside <see cref="MainSurfaceTotal"/> rather than
    /// only summed into <see cref="SurfaceTotal"/>: a section can be small and publish a lot.
    /// </summary>
    public int ContractsSurfaceTotal { get; set; }

    /// <summary>
    /// Size and complexity of the section's corpus. Informational context for the score, never an
    /// input to it — see <see cref="SectionMetrics"/>. <see cref="SectionMetrics.Empty"/> when the
    /// report was built without a metrics pass (a hand-built report in a test, say).
    /// </summary>
    public SectionMetrics Metrics { get; set; } = SectionMetrics.Empty;

    /// <summary>
    /// Size of the section's test corpus — see <see cref="TestMass"/>. Informational, like
    /// <see cref="Metrics"/>: the test corpus is not scored at all.
    /// </summary>
    public TestMass Tests { get; set; } = TestMass.Empty;

    /// <summary>
    /// What the section exports, counted — see <see cref="SurfaceCensus"/>. Informational, like
    /// <see cref="Metrics"/>.
    /// </summary>
    public SurfaceCensus Surface { get; set; } = SurfaceCensus.Empty;

    /// <summary>
    /// Statement coverage of the section, read from a <c>--coverage</c> report — see
    /// <see cref="SectionCoverage"/>. <see cref="SectionCoverage.Empty"/> when no report was given
    /// or the report had nothing for this section.
    /// </summary>
    public SectionCoverage Coverage { get; set; } = SectionCoverage.Empty;
}

public sealed class ScoreReport
{
    /// <summary>Combined total (surface + implementation shape). Informational; not an optimization target.</summary>
    public int Total { get; set; }
    public int SurfaceTotal { get; set; }
    public int ImplementationShapeTotal { get; set; }
    public Dictionary<string, GroupScore> Groups { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> ByRule { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> DuplicateOwners { get; } = new();
    public List<ScoreDiagnostic> Diagnostics { get; } = new();
    public string? ConfigPath { get; set; }
    public string? ConfigHash { get; set; }
    /// <summary>Whether the run scored the solution as a library (see <see cref="SurfaceScoreConfig.LibraryMode"/>).</summary>
    public bool LibraryMode { get; init; }
    public int TypesAnalyzed { get; set; }
    /// <summary>
    /// Solution-level size/complexity rollup, over the pooled sample rather than an average of the
    /// sections' averages. Informational — the score formula never reads it.
    /// </summary>
    public SectionMetrics Metrics { get; set; } = SectionMetrics.Empty;
    /// <summary>
    /// Metrics for every section in the corpus, including sections that scored nothing and so have
    /// no <see cref="GroupScore"/>. Keyed by section name.
    /// </summary>
    public Dictionary<string, SectionMetrics> MetricsBySection { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Solution-level contents census — see <see cref="ContentsCensus"/>. Informational.</summary>
    public ContentsCensus Contents { get; } = new();
    /// <summary>Contents census per section that declares any code. Keyed by section name.</summary>
    public Dictionary<string, ContentsCensus> ContentsBySection { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Solution-level surface census — see <see cref="SurfaceCensus"/>. Informational.</summary>
    public SurfaceCensus Surface { get; set; } = SurfaceCensus.Empty;
    /// <summary>Surface census for every section in the corpus, scored or not. Keyed by section name.</summary>
    public Dictionary<string, SurfaceCensus> SurfaceBySection { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Cross-section reference edges counted in the census walk — see <see cref="SectionEdge"/>.</summary>
    public List<SectionEdge> Edges { get; } = new();
    /// <summary>Analyzed assembly name -> section name, the mapping every per-section block uses.</summary>
    public Dictionary<string, string> SectionByAssembly { get; } = new(StringComparer.Ordinal);
    /// <summary>Coverage rollup over the assemblies a <c>--coverage</c> report matched; Empty without one.</summary>
    public SectionCoverage Coverage { get; set; } = SectionCoverage.Empty;
    /// <summary>Coverage per section with data in the report. Keyed by section name.</summary>
    public Dictionary<string, SectionCoverage> CoverageBySection { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary><c>cobertura</c> or <c>dotcover</c>; null when no report was given.</summary>
    public string? CoverageFormat { get; set; }

    /// <summary>
    /// Attaches a coverage report to the sections. Diagnostics name the report's assemblies that
    /// are not in the solution and the sections the report says nothing about.
    /// </summary>
    public void AttachCoverage(CoverageIngest ingest)
    {
        CoverageFormat = ingest.Format;
        Coverage = ingest.Solution;
        foreach (var (section, coverage) in ingest.BySection)
        {
            CoverageBySection[section] = coverage;
            if (Groups.TryGetValue(section, out var group)) group.Coverage = coverage;
        }
        if (ingest.UnmatchedAssemblies.Count > 0)
            Diagnostics.Add(new ScoreDiagnostic("info", "coverage-unmatched-assembly",
                $"Coverage report assemblies not in the analyzed solution, left out of every column: {string.Join(", ", ingest.UnmatchedAssemblies)}"));
        var uncovered = ConfiguredSections.Where(s => !ingest.BySection.ContainsKey(s)).ToList();
        if (uncovered.Count > 0)
            Diagnostics.Add(new ScoreDiagnostic("info", "coverage-missing-section",
                $"Sections the coverage report says nothing about: {string.Join(", ", uncovered)}"));
    }
    /// <summary>Token figures, exact where counted or cached and estimated elsewhere; the size rules price them.</summary>
    public TokenCensus? Tokens { get; set; }
    /// <summary>The test score (<c>testSize</c>) summed over sections. Never part of <see cref="Total"/>.</summary>
    public int TestTotal { get; set; }
    /// <summary>The test score per section with token figures. Keyed by section name.</summary>
    public Dictionary<string, int> TestScoreBySection { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The test value of <paramref name="section"/>, or of the solution when null.</summary>
    public TestValue TestValueOf(string? section)
    {
        if (section is null)
            return TestValue.Of(TestTotal, Tests, Metrics.Classes,
                Tokens?.BySection.Values.Sum(t => t.Tests.Value) ?? 0, Tokens?.Total.Value ?? 0, Coverage);
        var tokens = Tokens?.BySection.GetValueOrDefault(section);
        return TestValue.Of(TestScoreBySection.GetValueOrDefault(section),
            TestsBySection.GetValueOrDefault(section) ?? TestMass.Empty,
            MetricsBySection.GetValueOrDefault(section)?.Classes ?? 0,
            tokens?.Tests.Value ?? 0, tokens?.Total.Value ?? 0,
            CoverageBySection.GetValueOrDefault(section) ?? SectionCoverage.Empty);
    }
    /// <summary>
    /// Solution-level test-corpus rollup, including the mass of test projects no section claimed.
    /// </summary>
    public TestMass Tests { get; set; } = TestMass.Empty;
    /// <summary>
    /// Test mass per section, including sections that scored nothing. Keyed by section name.
    /// </summary>
    public Dictionary<string, TestMass> TestsBySection { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// Test projects whose non-test project references named no section, or named several with
    /// nothing to break the tie. Their mass is in <see cref="Tests"/> and in no section.
    /// </summary>
    public List<string> UnattributedTestProjects { get; } = new();
    /// <summary>
    /// Per section, the write-capable service interfaces its assembly exports. Reported, never
    /// scored — no weight reads it. Recorded where <c>fullServiceInterfaceMethod</c> is charged, so
    /// the population is the one the engine prices; per section rather than per interface because
    /// the per-interface distribution on the only corpus available is one outlier and a constant.
    /// </summary>
    public Dictionary<string, List<string>> PublicWriteSurface { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// Compilation health of the analyzed solution. Defaults to a non-degraded value
    /// so the JSON `build` object is always present. Populated by ScoreAsync.
    /// </summary>
    public BuildHealth BuildHealth { get; set; } = new(false, 0, 0, false);
    /// <summary>
    /// The solution's section names (one per analyzed assembly, satellites folded in):
    /// used by --list-groups and the missing-section diagnostic. Serialized as
    /// <c>configuredSections</c> for downstream consumers.
    /// </summary>
    public List<string> ConfiguredSections { get; } = new();
    /// <summary>
    /// Populated only when a <c>--baseline</c> is supplied. Each entry is a scope (solution or
    /// a group) where surface improved but implementation shape worsened past the threshold —
    /// the score-driven-consolidation smell. Empty otherwise.
    /// </summary>
    public List<SuspiciousImprovement> SuspiciousImprovements { get; } = new();
    /// <summary>
    /// Per-section conservation anchors (canonical DTOs + read/full interfaces) the Plan C gate
    /// holds refactors to. Always emitted (report-level, independent of any top-symbols cap).
    /// </summary>
    public List<ConservationAnchor> ConservationAnchors { get; set; } = new();
    /// <summary>
    /// Stateless sink classes (static/extension/fieldless) and their public methods — the baseline
    /// conservation gate diffs these against the baseline to detect a NEW helper absorbing a
    /// removed read/service method (helper-extraction gaming).
    /// </summary>
    public List<HelperCandidate> HelperCandidates { get; set; } = new();
    /// <summary>What each production project's code names in other sections, and what it reaches without naming.</summary>
    public List<ProjectReach> ProjectReach { get; } = new();
    /// <summary>Satellite assemblies, with the home each one folds into and whether folding it is possible.</summary>
    public List<SatelliteFinding> Satellites { get; } = new();
}

/// <summary>
/// One production project's reach into other sections. <see cref="Named"/> sections are what
/// <c>projectReference</c> prices; the lists are reported and cost nothing.
/// </summary>
/// <param name="Undeclared">Named sections the csproj has no ProjectReference into.</param>
/// <param name="ClosureOnly">Sections the compiler uses only because a used project uses them.</param>
/// <param name="DeclaredUnnamed">csproj ProjectReferences the compiler uses but the code never names.</param>
public sealed record ProjectReach(
    string Project,
    string Section,
    IReadOnlyList<string> Named,
    IReadOnlyList<string> Undeclared,
    IReadOnlyList<string> ClosureOnly,
    IReadOnlyList<string> DeclaredUnnamed);

/// <summary>
/// A satellite assembly and its home (see <see cref="AssemblyStructure"/>). Foldable when
/// <see cref="CycleVia"/> is null: merging it into its home would leave the project graph acyclic.
/// </summary>
public sealed record SatelliteFinding(string Satellite, string Home, string Section, string? CycleVia)
{
    public bool Foldable => CycleVia is null;
}

public sealed record ScoreDiagnostic(string Level, string Code, string Message);

/// <summary>
/// A scope where a baseline comparison shows surface dropping while complexity rises past
/// the gate — i.e. the change looks like progress on the surface axis but is not an
/// improvement. <see cref="Improvement"/> is the authoritative verdict the loop should read.
/// </summary>
public sealed record SuspiciousImprovement(
    string Scope,
    string Kind,
    string Message,
    int SurfaceDelta,
    int ShapeDelta,
    bool Improvement);

public sealed record ConservationAnchorMethod(string Name, string Returns);

/// <summary>
/// A stateless sink (static class, extension holder, or fieldless non-interface-backed class) and
/// its public method names — a candidate destination for helper-extraction gaming that the
/// baseline conservation gate watches for (a removed read method reappearing on a new helper).
/// </summary>
public sealed record HelperCandidate(string Display, IReadOnlyList<string> Methods);

/// <summary>
/// A fully-qualified, section-keyed anchor the conservation gate can hold a refactor to: a
/// canonical DTO (with its recursive member paths) or a read/full service interface (with its
/// method signatures). <see cref="ByRule"/> carries the surface points attributed to the anchor.
/// </summary>
public sealed record ConservationAnchor(
    string Key,
    string Section,
    string Role,
    IReadOnlyList<string> Paths,
    IReadOnlyList<ConservationAnchorMethod> Methods,
    Dictionary<string, int> ByRule);
