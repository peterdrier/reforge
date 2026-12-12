using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Reforge;

/// <summary>
/// One <c>snapshot --by-assembly</c> row: a section's size, complexity, surface census, tokens,
/// score and test value at one commit. The section named <c>(solution)</c> is the pooled rollup.
/// </summary>
/// <remarks>
/// Columns are the per-section blocks <c>surface-score</c> reports, flattened so a history run can
/// append one file per commit and chart any column per section without parsing a score report.
/// <c>ReforgeVersion</c> and <c>ConfigHash</c> tell rows scored under different rules apart. The
/// main score columns are filled by a full scoring pass unless the run passed <c>--no-score</c>,
/// which leaves them null; the size charges and the test score are priced off the token census either way.
/// The build columns say whether the semantic model was complete: a row with <c>Clean</c> false was
/// written under <c>--allow-degraded</c> and its numbers under-count whatever failed to resolve.
/// </remarks>
public sealed record SectionSnapshotRow(
    string CommitDate,
    string Commit,
    string Solution,
    string Section,
    string ReforgeVersion,
    string ConfigHash,
    int LoadFailures,
    int ProjectsLoaded,
    int ProjectsTotal,
    int CompileErrors,
    int UnresolvedRefs,
    bool Clean,
    int LocProd,
    int Files,
    int Classes,
    int Interfaces,
    int Methods,
    double CognitiveAvg,
    int CognitiveP95,
    int CognitiveMax,
    double CyclomaticAvg,
    int CyclomaticP95,
    int CyclomaticMax,
    int MaxClassLoc,
    string MaxClassLocName,
    int ExportedTypes,
    int InternalTypes,
    int ExportedReadMethods,
    int ExportedWriteMethods,
    int InternalReadMethods,
    int InternalWriteMethods,
    int ExportedTypesUnusedExternally,
    int ExportedMethodsUnusedExternally,
    int ExportedWriteMethodsUnusedExternally,
    int TokensProd,
    string TokensProdSource,
    int TokensContracts,
    string TokensContractsSource,
    int? ScoreSurface,
    int? ScoreImplementation,
    int? ScoreTotal,
    int SectionSizeCharge,
    int ClassSizeCharge,
    int TestScore,
    int TestLoc,
    int TestFiles,
    int TestMethods,
    double? TestMethodsPerClass,
    int TokensTests,
    string TokensTestsSource,
    double? TestTokenRatio,
    /// <summary>Null when no coverage report was given or it said nothing about the section.</summary>
    int? CoverageCovered,
    int? CoverageTotal,
    int? CoveragePercent,
    /// <summary>
    /// The section's files ranked by reach, then fan-out: JSON only, never a CSV column. Empty
    /// unless the run asked for them.
    /// </summary>
    IReadOnlyList<TopFile> TopFiles);

/// <summary>
/// A file in a row's <c>topFiles</c>. <c>Reach</c> counts the files it depends on transitively and
/// <c>FanOut</c> the files it names directly, the values <c>snapshot</c>'s <c>maxReach</c> and
/// <c>maxFanOut</c> are drawn from. <c>File</c> is solution-relative.
/// </summary>
public sealed record TopFile(string File, int Reach, int FanOut);

public static class SectionSnapshotAnalyzer
{
    public const string SolutionRow = "(solution)";

    /// <summary>
    /// One row per section plus the rollup. With <paramref name="score"/> (the default) the full
    /// engine runs and every column comes off its report; without, only the passes the columns other
    /// than the main score need, about half the cost. A positive <paramref name="topFiles"/> builds
    /// the file dependency graph and lists that many files per row.
    /// </summary>
    public static async Task<List<SectionSnapshotRow>> AnalyzeAsync(Solution solution, string? coveragePath, CancellationToken ct,
        bool score = true, TokenMeasurer? tokens = null, SurfaceScoreConfig? config = null, int topFiles = 0, BuildHealth? buildHealth = null)
    {
        var dir = LocationHelper.GetSolutionDirectory(solution);
        config ??= SurfaceScoreConfig.LoadOrDefault(null, dir, out _);
        var report = score
            ? await new SurfaceScoreEngine(config, dir) { Tokens = tokens, KnownBuildHealth = buildHealth }.ScoreAsync(solution, ct)
            : await CensusAsync(solution, config, dir, tokens, ct);
        if (!score) report.BuildHealth = buildHealth ?? await BuildInspector.InspectAsync(solution, 25, ct);

        if (coveragePath is not null)
        {
            var ingest = CoverageReportReader.Read(coveragePath, report.SectionByAssembly);
            report.AttachCoverage(ingest);
            if (ingest.UnmatchedAssemblies.Count > 0)
                Console.Error.WriteLine($"coverage: assemblies not in the solution, left out: {string.Join(", ", ingest.UnmatchedAssemblies)}");
        }

        var stamp = new Stamp(
            SnapshotAnalyzer.TryGetGitCommitDate(solution),
            SnapshotAnalyzer.TryGetGitCommit(solution, full: true),
            Path.GetFileName(solution.FilePath ?? ""),
            ReforgeVersion(),
            ConfigHash(config),
            report.BuildHealth);

        var (topBySection, topOfSolution) = topFiles > 0
            ? await RankFilesAsync(solution, report.SectionByAssembly, topFiles, ct)
            : (new Dictionary<string, IReadOnlyList<TopFile>>(), NoFiles);

        // One row per section of the corpus, not per section with metrics: a section whose every
        // declaration is generated has no metrics entry but is still a section with a census.
        var rows = new List<SectionSnapshotRow>();
        foreach (var section in report.ConfiguredSections.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            var group = report.Groups.GetValueOrDefault(section);
            var tokensOf = report.Tokens?.BySection.GetValueOrDefault(section);
            rows.Add(Row(stamp, section,
                report.MetricsBySection.GetValueOrDefault(section) ?? SectionMetrics.Empty,
                report.SurfaceBySection.GetValueOrDefault(section) ?? SurfaceCensus.Empty,
                tokensOf?.Main ?? default, tokensOf?.Contracts ?? default, tokensOf?.Tests ?? default,
                score ? (group?.SurfaceTotal ?? 0, group?.ImplementationShapeTotal ?? 0, group?.Total ?? 0) : null,
                tokensOf is null ? default : SizePricing.ForSection(tokensOf, config),
                report.TestValueOf(section),
                report.CoverageBySection.GetValueOrDefault(section) ?? SectionCoverage.Empty,
                topBySection.GetValueOrDefault(section) ?? NoFiles));
        }

        var all = report.Tokens?.BySection.Values.ToList() ?? [];
        var charges = all.Select(t => SizePricing.ForSection(t, config)).ToList();
        rows.Add(Row(stamp, SolutionRow, report.Metrics, report.Surface,
            TokenFigure.Sum(all.Select(t => t.Main)), TokenFigure.Sum(all.Select(t => t.Contracts)), TokenFigure.Sum(all.Select(t => t.Tests)),
            score ? (report.SurfaceTotal, report.ImplementationShapeTotal, report.Total) : null,
            new SizeCharges(charges.Sum(c => c.Section), charges.Sum(c => c.Classes), charges.Sum(c => c.Tests)),
            report.TestValueOf(null), report.Coverage, topOfSolution));
        return rows;
    }

    private static readonly IReadOnlyList<TopFile> NoFiles = Array.Empty<TopFile>();

    /// <summary>
    /// Every prod file ranked by reach, then fan-out, then path; the first <paramref name="n"/> of
    /// each section (by the file's assembly) and of the whole solution. A file whose assembly maps to
    /// no section counts only in the solution's list.
    /// </summary>
    private static async Task<(Dictionary<string, IReadOnlyList<TopFile>> BySection, IReadOnlyList<TopFile> Solution)> RankFilesAsync(
        Solution solution, IReadOnlyDictionary<string, string> sectionByAssembly, int n, CancellationToken ct)
    {
        var graph = await FileDependencyGraph.BuildAsync(solution, ct);
        var reach = StructuralAnalysis.ComputeReachCounts(graph.Adj, StructuralAnalysis.FindStronglyConnectedComponents(graph.Adj));
        var ranked = Enumerable.Range(0, graph.Files.Count)
            .Select(i => (Section: sectionByAssembly.GetValueOrDefault(graph.Assemblies[i]), File: new TopFile(graph.Files[i], reach[i], graph.Adj[i].Count)))
            .OrderByDescending(r => r.File.Reach)
            .ThenByDescending(r => r.File.FanOut)
            .ThenBy(r => r.File.File, StringComparer.Ordinal)
            .ToList();
        var bySection = ranked
            .Where(r => r.Section is not null)
            .GroupBy(r => r.Section!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<TopFile>)g.Take(n).Select(r => r.File).ToList(), StringComparer.OrdinalIgnoreCase);
        return (bySection, ranked.Take(n).Select(r => r.File).ToList());
    }

    /// <summary>
    /// The report blocks the columns read, without the scoring passes: metrics, surface census,
    /// test mass and tokens, with the test score priced off the tokens as the engine prices it.
    /// </summary>
    private static async Task<ScoreReport> CensusAsync(Solution solution, SurfaceScoreConfig config, string dir, TokenMeasurer? tokens, CancellationToken ct)
    {
        var classified = await SolutionClassifier.ClassifyAsync(solution, config, dir, ct);
        var report = new ScoreReport();
        report.ConfiguredSections.AddRange(classified.Select(c => c.Group).Distinct(StringComparer.OrdinalIgnoreCase));
        foreach (var c in classified)
            if (c.Type.ContainingAssembly?.Name is { } assembly) report.SectionByAssembly[assembly] = c.Group;

        var (metricsBySection, solutionMetrics) = SectionMetricsAnalyzer.Analyze(classified, ct);
        report.Metrics = solutionMetrics;
        foreach (var (section, m) in metricsBySection) report.MetricsBySection[section] = m;

        var behaviour = await MethodBehaviourAnalyzer.AnalyzeAsync(solution, classified, ct);
        var census = SurfaceCensusAnalyzer.Analyze(classified, behaviour);
        report.Surface = census.Solution;
        foreach (var (section, s) in census.BySection) report.SurfaceBySection[section] = s;

        var (testsBySection, solutionTests, _) = await TestMassAnalyzer.AnalyzeAsync(solution, classified, metricsBySection, ct);
        report.Tests = solutionTests;
        foreach (var (section, t) in testsBySection) report.TestsBySection[section] = t;

        var testFiles = await TestMassAnalyzer.CollectFilesAsync(solution, classified, ct);
        report.Tokens = await TokenCensus.MeasureAsync(TokenCensus.Collect(classified, ct), tokens, ct, testFiles);
        foreach (var (section, t) in report.Tokens.BySection)
        {
            var test = SizePricing.ForSection(t, config).Tests;
            report.TestScoreBySection[section] = test;
            report.TestTotal += test;
        }
        return report;
    }

    private sealed record Stamp(string CommitDate, string Commit, string Solution, string Version, string ConfigHash, BuildHealth Build);

    private static SectionSnapshotRow Row(
        Stamp st, string section, SectionMetrics m, SurfaceCensus s,
        TokenFigure prod, TokenFigure contracts, TokenFigure testTokens,
        (int Surface, int Implementation, int Total)? score, SizeCharges charges, TestValue test, SectionCoverage cov,
        IReadOnlyList<TopFile> topFiles) => new(
        st.CommitDate, st.Commit, st.Solution, section, st.Version, st.ConfigHash, st.Build.LoadFailures,
        st.Build.ProjectsLoaded, st.Build.ProjectsTotal, st.Build.CompilationErrorCount, st.Build.UnresolvedReferenceCount, !st.Build.Degraded,
        m.LocProd, m.Files, m.Classes, m.Interfaces, m.Methods,
        m.Cognitive.Avg, m.Cognitive.P95, m.Cognitive.Max,
        m.Cyclomatic.Avg, m.Cyclomatic.P95, m.Cyclomatic.Max,
        m.MaxClassLoc, m.MaxClassLocName,
        s.ExportedTypes, s.InternalTypes,
        s.ExportedReadMethods, s.ExportedWriteMethods, s.InternalReadMethods, s.InternalWriteMethods,
        s.ExportedTypesUnusedExternally, s.ExportedMethodsUnusedExternally, s.ExportedWriteMethodsUnusedExternally,
        prod.Value, Source(prod), contracts.Value, Source(contracts),
        score?.Surface, score?.Implementation, score?.Total,
        charges.Section, charges.Classes,
        test.Score, test.Mass.Loc, test.Mass.Files, test.Mass.Methods, test.MethodsPerClass,
        testTokens.Value, Source(testTokens), test.TokenRatio,
        cov.HasData ? cov.Covered : null, cov.HasData ? cov.Total : null, cov.HasData ? cov.Percent : null,
        topFiles);

    /// <summary><c>exact</c>, <c>estimate</c> or <c>mixed</c>; empty for a figure with nothing in it.</summary>
    private static string Source(TokenFigure f) => f.Value == 0 ? "" : f.Provenance;

    /// <summary>The package version, without the source-revision suffix.</summary>
    internal static string ReforgeVersion()
    {
        var version = typeof(SectionSnapshotAnalyzer).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        var plus = version.IndexOf('+');
        return plus < 0 ? version : version[..plus];
    }

    /// <summary>
    /// The first 8 hex digits of a SHA-256 over the effective config (file merged with defaults), so
    /// rows priced under different weights or classifications can be told apart.
    /// </summary>
    internal static string ConfigHash(SurfaceScoreConfig config)
    {
        // Map insertion order depends on which keys the file overrode. Hash the
        // effective values using the canonical names of the rules we actually read.
        var effective = JsonSerializer.SerializeToNode(config)!.AsObject();
        foreach (var key in config.Unrecognized?.Keys.AsEnumerable() ?? [])
            effective.Remove(key);
        effective[nameof(config.Weights)] = JsonSerializer.SerializeToNode(
            SurfaceScoreConfig.KnownWeights.Order(StringComparer.Ordinal).ToDictionary(k => k, config.Weight));
        effective[nameof(config.Classifications)] = JsonSerializer.SerializeToNode(
            SurfaceScoreConfig.KnownClassifications.Order(StringComparer.Ordinal)
                .ToDictionary(k => k, k => config.Classifications.GetValueOrDefault(k)));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(effective.ToJsonString())))[..8];
    }

    /// <summary>
    /// The column set. Any change to it is a new schema: <see cref="AppendCsv"/> refuses a file
    /// whose header differs, so a history file never mixes row widths.
    /// </summary>
    public static readonly string[] CsvHeader =
    [
        "commit_date", "commit", "solution", "section",
        "reforge_version", "config_hash", "load_failures",
        "projects_loaded", "projects_total", "compile_errors", "unresolved_refs", "clean",
        "loc_prod", "files", "classes", "interfaces", "methods",
        "cognitive_avg", "cognitive_p95", "cognitive_max",
        "cyclomatic_avg", "cyclomatic_p95", "cyclomatic_max",
        "max_class_loc", "max_class_loc_name",
        "exported_types", "internal_types",
        "exported_read_methods", "exported_write_methods", "internal_read_methods", "internal_write_methods",
        "exported_types_unused_externally", "exported_methods_unused_externally", "exported_write_methods_unused_externally",
        "tokens_prod", "tokens_prod_source", "tokens_contracts", "tokens_contracts_source",
        "score_surface", "score_implementation", "score_total", "section_size_charge", "class_size_charge",
        "test_score", "test_loc", "test_files", "test_methods", "test_methods_per_class",
        "tokens_tests", "tokens_tests_source", "test_token_ratio",
        "coverage_covered", "coverage_total", "coverage_pct"
    ];

    public static string ToCsv(IReadOnlyList<SectionSnapshotRow> rows, bool header)
    {
        var sb = new StringBuilder();
        if (header) sb.AppendLine(string.Join(",", CsvHeader));
        foreach (var r in rows)
        {
            sb.AppendLine(string.Join(",", new[]
            {
                r.CommitDate, r.Commit, Csv.Escape(r.Solution), Csv.Escape(r.Section),
                Csv.Escape(r.ReforgeVersion), r.ConfigHash, Csv.Cell(r.LoadFailures),
                Csv.Cell(r.ProjectsLoaded), Csv.Cell(r.ProjectsTotal), Csv.Cell(r.CompileErrors), Csv.Cell(r.UnresolvedRefs), Csv.Cell(r.Clean),
                Csv.Cell(r.LocProd), Csv.Cell(r.Files), Csv.Cell(r.Classes), Csv.Cell(r.Interfaces), Csv.Cell(r.Methods),
                Csv.Cell(r.CognitiveAvg, "F2"), Csv.Cell(r.CognitiveP95), Csv.Cell(r.CognitiveMax),
                Csv.Cell(r.CyclomaticAvg, "F2"), Csv.Cell(r.CyclomaticP95), Csv.Cell(r.CyclomaticMax),
                Csv.Cell(r.MaxClassLoc), Csv.Escape(r.MaxClassLocName),
                Csv.Cell(r.ExportedTypes), Csv.Cell(r.InternalTypes),
                Csv.Cell(r.ExportedReadMethods), Csv.Cell(r.ExportedWriteMethods), Csv.Cell(r.InternalReadMethods), Csv.Cell(r.InternalWriteMethods),
                Csv.Cell(r.ExportedTypesUnusedExternally), Csv.Cell(r.ExportedMethodsUnusedExternally), Csv.Cell(r.ExportedWriteMethodsUnusedExternally),
                Csv.Cell(r.TokensProd), r.TokensProdSource, Csv.Cell(r.TokensContracts), r.TokensContractsSource,
                Csv.Cell(r.ScoreSurface), Csv.Cell(r.ScoreImplementation), Csv.Cell(r.ScoreTotal), Csv.Cell(r.SectionSizeCharge), Csv.Cell(r.ClassSizeCharge),
                Csv.Cell(r.TestScore), Csv.Cell(r.TestLoc), Csv.Cell(r.TestFiles), Csv.Cell(r.TestMethods), Csv.Cell(r.TestMethodsPerClass, "F3"),
                Csv.Cell(r.TokensTests), r.TokensTestsSource, Csv.Cell(r.TestTokenRatio, "F3"),
                Csv.Cell(r.CoverageCovered), Csv.Cell(r.CoverageTotal), Csv.Cell(r.CoveragePercent)
            }));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Appends rows to a history file, writing the header first when the file is new or empty.
    /// A file whose first line is not this version's header is refused rather than appended to:
    /// rows wider or narrower than the header would mislabel every later column, and the
    /// mismatch would not show until something charted it.
    /// </summary>
    public static void AppendCsv(IReadOnlyList<SectionSnapshotRow> rows, string path)
    {
        bool writeHeader = Commands.SnapshotCommand.CheckAppendHeader(path, CsvHeader);
        File.AppendAllText(path, ToCsv(rows, writeHeader));
    }
}
