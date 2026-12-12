using System.Text.Json;
using static Reforge.Commands.SurfaceScoreView;

namespace Reforge.Commands;

/// <summary>The <c>--format json</c> output of <c>surface-score</c>.</summary>
internal static class SurfaceScoreJsonFormatter
{
    /// <remarks>
    /// Contract: an external consumer reads <c>total</c>, <c>surfaceTotal</c>,
    /// <c>implementationShapeTotal</c>, <c>testTotal</c>, <c>byRule</c> and <c>edges</c> (always
    /// present, an empty list included) at the top level, and <c>name</c>, <c>surfaceTotal</c>,
    /// <c>implementationShapeTotal</c>, <c>total</c>, <c>surface</c> and <c>tests</c> on each group.
    /// SurfaceScoreJsonContractTests pins them. <c>conservationAnchors</c> is also always present,
    /// because --baseline reads its absence as an old baseline. Everything else here may change; the lists that are
    /// usually empty are left out when they are.
    /// </remarks>
    internal static void Write(ScoreReport report, string? groupFilter, int top, int topSymbols, BaselineComparison? baseline,
        bool explain = false, bool helpers = false)
    {
        var filteredGroups = FilterAndOrderGroups(report, groupFilter);
        var effectiveTop = top <= 0 ? int.MaxValue : top;

        var groups = filteredGroups
            .Select(g => new
            {
                name = g.Name,
                surfaceTotal = g.SurfaceTotal,
                mainSurfaceTotal = g.MainSurfaceTotal,
                contractsSurfaceTotal = g.ContractsSurfaceTotal,
                implementationShapeTotal = g.ImplementationShapeTotal,
                total = g.Total,
                metrics = MetricsJson(g.Metrics),
                surface = SurfaceJson(g.Surface),
                contents = ContentsJson(report.ContentsBySection.GetValueOrDefault(g.Name) ?? ContentsCensus.Empty),
                coverage = CoverageJson(g.Coverage),
                tests = TestsJson(report.TestValueOf(g.Name)),
                tokens = TokensJson(report.Tokens?.BySection.GetValueOrDefault(g.Name), effectiveTop),
                byRule = g.ByRule
                    .OrderByDescending(kv => kv.Value)
                    .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                    .ToDictionary(kv => kv.Key, kv => kv.Value),
                topEntries = g.Entries
                    .OrderByDescending(e => e.Points)
                    .ThenBy(e => e.Rule, StringComparer.Ordinal)
                    .Take(effectiveTop)
                    .Select(e => new
                    {
                        rule = e.Rule,
                        points = e.Points,
                        symbol = e.Symbol,
                        file = e.File,
                        line = e.Line,
                        detail = e.Detail,
                        origin = e.Origin,
                        multiplied = e.Multiplied
                    })
                    .ToArray()
            })
            .ToArray();

        // When --group is set, byRule and the rule glossary scope to that group so the
        // agent's view is self-contained. Solution-wide rule totals would otherwise mix in
        // counts from rules that fired outside the section.
        IReadOnlyDictionary<string, int> effectiveByRule = groupFilter is null
            ? report.ByRule
            : (filteredGroups.Count > 0 ? filteredGroups[0].ByRule : new Dictionary<string, int>());

        var firedRules = effectiveByRule
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key)
            .ToList();
        var ruleGlossary = explain
            ? SurfaceScoreRuleGlossary.ForFiredRules(firedRules).ToDictionary(kv => kv.Key, kv => kv.Value)
            : null;

        var symbolAggs = BuildSymbolAggregates(report, groupFilter, topSymbols)
            .Select(s => new
            {
                symbol = s.Symbol,
                file = s.File,
                line = s.Line,
                total = s.Total,
                byRule = s.ByRule
                    .OrderByDescending(kv => kv.Value)
                    .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                    .ToDictionary(kv => kv.Key, kv => kv.Value)
            })
            .ToArray();

        object? baselinePayload = baseline is null ? null : new
        {
            path = baseline.BaselinePath,
            verdict = baseline.Solution.Verdict,
            improvement = baseline.Solution.Improvement,
            tradeReason = baseline.Solution.TradeReason,
            // Additive: only present (true) when the baseline and current build states differ —
            // null (and so omitted by WhenWritingNull) on a matched comparison, so a clean-vs-clean
            // run stays byte-identical to pre-guard output. Detail lives in `diagnostics`.
            lowConfidence = baseline.BuildStateMismatch ? true : (bool?)null,
            surface = new { @base = baseline.Solution.BaseSurface, now = baseline.Solution.NowSurface, delta = baseline.Solution.SurfaceDelta },
            implementationShape = new { @base = baseline.Solution.BaseShape, now = baseline.Solution.NowShape, delta = baseline.Solution.ShapeDelta },
            groups = baseline.Groups
                .Where(g => g.SurfaceDelta != 0 || g.ShapeDelta != 0)
                .Select(g => new { scope = g.Scope, verdict = g.Verdict, improvement = g.Improvement, tradeReason = g.TradeReason, surfaceDelta = g.SurfaceDelta, shapeDelta = g.ShapeDelta })
                .ToArray()
        };

        var payload = new
        {
            command = "surface-score",
            scoringVersion = SurfaceScoreBaseline.ScoringVersion,
            // Present only in library mode, so an application-mode report is unchanged.
            libraryMode = report.LibraryMode ? true : (bool?)null,
            total = report.Total,
            surfaceTotal = report.SurfaceTotal,
            implementationShapeTotal = report.ImplementationShapeTotal,
            testTotal = report.TestTotal,
            typesAnalyzed = report.TypesAnalyzed,
            // Scoped like byRule below: with --group set, the solution-wide corpus would read as
            // the section's. `scope` says which one this is.
            metrics = MetricsJson(ScopedMetrics(report, filteredGroups, groupFilter)),
            surface = SurfaceJson(ScopedSurface(report, filteredGroups, groupFilter)),
            contents = ContentsJson(groupFilter is null
                ? report.Contents
                : report.ContentsBySection.GetValueOrDefault(groupFilter) ?? ContentsCensus.Empty),
            edges = report.Edges
                .Where(e => groupFilter is null
                    || string.Equals(e.From, groupFilter, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e.To, groupFilter, StringComparison.OrdinalIgnoreCase))
                .Select(e => new { from = e.From, to = e.To, count = e.Count }),
            tests = TestsJson(report.TestValueOf(groupFilter)),
            tokens = report.Tokens is null ? null : groupFilter is null
                ? new { total = report.Tokens.Total.Value, totalSource = report.Tokens.Total.Source, files = report.Tokens.Files }
                : report.Tokens.BySection.GetValueOrDefault(groupFilter) is { } scoped
                    ? new { total = scoped.Total.Value, totalSource = scoped.Total.Source, files = scoped.Files }
                    : null,
            coverage = CoverageJson(ScopedCoverage(report, filteredGroups, groupFilter)),
            coverageFormat = report.CoverageFormat,
            unattributedTestProjects = report.UnattributedTestProjects,
            publicWriteSurface = PublicWriteSurfaceJson(report, groupFilter),
            build = new
            {
                degraded = report.BuildHealth.Degraded,
                compilationErrorCount = report.BuildHealth.CompilationErrorCount,
                unresolvedReferenceCount = report.BuildHealth.UnresolvedReferenceCount,
                appearsUnbuilt = report.BuildHealth.AppearsUnbuilt,
                loadFailures = report.BuildHealth.LoadFailures,
                projectsLoaded = report.BuildHealth.ProjectsLoaded,
                projectsTotal = report.BuildHealth.ProjectsTotal,
                // Additive: the captured errors and the cap-truncation count. Null (and so
                // omitted by WhenWritingNull) on a clean build — no new output when clean.
                diagnostics = report.BuildHealth.Degraded
                    ? report.BuildHealth.Diagnostics.Select(d => new
                    {
                        id = d.Id,
                        severity = d.Severity,
                        project = d.Project,
                        file = d.File,
                        line = d.Line,
                        message = d.Message
                    }).ToArray()
                    : null,
                diagnosticsTruncated = report.BuildHealth.Degraded
                    ? report.BuildHealth.DiagnosticsTruncated
                    : (int?)null
            },
            configPath = report.ConfigPath,
            configHash = report.ConfigHash,
            configuredSections = report.ConfiguredSections,
            scope = groupFilter is null ? "solution" : $"group:{groupFilter}",
            byRule = effectiveByRule
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(kv => kv.Key, kv => kv.Value),
            ruleGlossary,
            groups,
            projectReach = NullIfEmpty(report.ProjectReach
                .Where(r => groupFilter is null || string.Equals(r.Section, groupFilter, StringComparison.OrdinalIgnoreCase))
                .Select(r => new
                {
                    project = r.Project,
                    section = r.Section,
                    named = r.Named,
                    undeclared = NullIfEmpty(r.Undeclared.ToArray()),
                    closureOnly = NullIfEmpty(r.ClosureOnly.ToArray()),
                    closureOnlyCount = r.ClosureOnly.Count,
                    declaredUnnamed = NullIfEmpty(r.DeclaredUnnamed.ToArray())
                }).ToArray()),
            satellites = NullIfEmpty(report.Satellites
                .Where(x => groupFilter is null || string.Equals(x.Section, groupFilter, StringComparison.OrdinalIgnoreCase))
                .Select(x => new { satellite = x.Satellite, home = x.Home, section = x.Section, foldable = x.Foldable, cycleVia = x.CycleVia })
                .ToArray()),
            topSymbols = symbolAggs,
            duplicateOwners = NullIfEmpty(report.DuplicateOwners),
            baseline = baselinePayload,
            suspiciousImprovements = NullIfEmpty(report.SuspiciousImprovements
                .Select(si => new { scope = si.Scope, kind = si.Kind, message = si.Message, surfaceDelta = si.SurfaceDelta, shapeDelta = si.ShapeDelta, improvement = si.Improvement })
                .ToArray()),
            diagnostics = NullIfEmpty(report.Diagnostics.Select(d => new { level = d.Level, code = d.Code, message = d.Message }).ToArray()),
            // Always present, an empty list included: a --baseline run reads a missing key as a
            // baseline older than the conservation gate.
            conservationAnchors = report.ConservationAnchors.Select(a => new
            {
                key = a.Key,
                section = a.Section,
                role = a.Role,
                paths = a.Paths,
                methods = a.Methods.Select(m => new { name = m.Name, returns = m.Returns }).ToArray(),
                byRule = a.ByRule
            }).ToArray(),
            // A --baseline run reads these back to tell a helper the change added from one that was
            // already there, but only for sections with anchors; so anchors bring them along.
            helperCandidates = helpers || report.ConservationAnchors.Count > 0
                ? report.HelperCandidates.Select(h => new { display = h.Display, methods = h.Methods }).ToArray()
                : null,
            conservationEvidence = baseline is null ? null : NullIfEmpty(baseline.ConservationVerdicts.Select(v => new
            {
                section = v.Section,
                kind = v.Kind,
                improvement = v.Improvement,
                message = v.Message,
                methods = v.Methods.Select(m => new
                {
                    removedMethod = m.RemovedMethod,
                    coverageKind = m.CoverageKind,
                    targetDto = m.TargetDto,
                    coveredBy = m.CoveredBy,
                    missingInfoFacts = m.MissingInfoFacts.Select(f => new { fact = f.Fact, targetDto = f.TargetDto }).ToArray()
                }).ToArray()
            }).ToArray<object>())
        };

        Console.WriteLine(JsonSerializer.Serialize(payload, OutputFormatter.JsonOptionsIgnoreNull));
    }

    /// <summary>Null, and so left out of the JSON, when there is nothing in the list.</summary>
    private static T? NullIfEmpty<T>(T items) where T : class, System.Collections.ICollection =>
        items.Count == 0 ? null : items;

    private static object PublicWriteSurfaceJson(ScoreReport report, string? groupFilter)
    {
        var (sections, publishing, interfaces) = PublicWriteSurface(report, groupFilter);
        return new
        {
            sections,
            publishingSections = publishing.Length,
            interfaces,
            bySection = publishing.ToDictionary(s => s, s => Published(report, s), StringComparer.Ordinal)
        };
    }

    /// <summary>
    /// Size/complexity of a scope, for the JSON report. Emitted for every group and once for the
    /// solution. Informational — no key here participates in a score, so a consumer diffing totals
    /// can ignore the whole object.
    /// </summary>
    private static object MetricsJson(SectionMetrics m) => new
    {
        locProd = m.LocProd,
        files = m.Files,
        classes = m.Classes,
        interfaces = m.Interfaces,
        methods = m.Methods,
        cognitive = DistributionJson(m.Cognitive),
        cyclomatic = DistributionJson(m.Cyclomatic),
        maxClassLoc = m.MaxClassLoc,
        maxClassLocName = m.MaxClassLocName
    };

    private static object DistributionJson(MetricDistribution d) => new
    {
        avg = d.Avg,
        p95 = d.P95,
        max = d.Max,
        maxMethod = d.MaxMethod
    };

    /// <summary>
    /// Exported/internal x read/write census of a scope, for the JSON report. Informational like
    /// <see cref="MetricsJson"/>. <c>exported.write</c> is the number the reader should look at first.
    /// </summary>
    private static object SurfaceJson(SurfaceCensus s) => new
    {
        exported = new
        {
            types = s.ExportedTypes,
            read = s.ExportedReadMethods,
            write = s.ExportedWriteMethods,
            typesUnusedExternally = s.ExportedTypesUnusedExternally,
            methodsUnusedExternally = s.ExportedMethodsUnusedExternally,
            writeUnusedExternally = s.ExportedWriteMethodsUnusedExternally
        },
        @internal = new
        {
            types = s.InternalTypes,
            read = s.InternalReadMethods,
            write = s.InternalWriteMethods
        }
    };

    /// <summary>
    /// The contents census of a scope, for the JSON report: what <c>methodCount</c> and
    /// <c>methodComplexity</c> priced, by accessibility, own-complexity band, direct callers, transitive
    /// reach and depth from an entry point. Informational,
    /// and JSON only — it is calibration data for those weights, not something to act on.
    /// </summary>
    private static object ContentsJson(ContentsCensus c) => new
    {
        declarations = c.Declarations,
        byAccessibility = new
        {
            @public = c.Public,
            @internal = c.Internal,
            @protected = c.Protected,
            @private = c.Private,
            localFunctions = c.LocalFunctions
        },
        cognitive = c.Cognitive,
        complexityBands = Bands(ContentsCensus.BandUpperBounds, c.Bands),
        callerBands = Bands(ContentsCensus.CallerUpperBounds, c.CallerBands),
        reachBands = Bands(ContentsCensus.CallerUpperBounds, c.ReachBands),
        depthBands = Bands(ContentsCensus.DepthUpperBounds, c.DepthBands)
    };

    private static Dictionary<string, int> Bands(int[] upperBounds, int[] counts)
        => ContentsCensus.Labels(upperBounds).Select((label, i) => (label, i)).ToDictionary(x => x.label, x => counts[x.i]);

    /// <summary>
    /// Statement coverage of a scope, for the JSON report; null (and so absent from the output) when no
    /// <c>--coverage</c> report covered it, so a consumer can tell "unmeasured" from "0%".
    /// </summary>
    private static object? CoverageJson(SectionCoverage c) => c.HasData
        ? new { covered = c.Covered, total = c.Total, percent = c.Percent }
        : null;

    /// <summary>
    /// A section's token figures, each with its source (exact or estimate) and, when an estimate sits
    /// within 5% of a threshold, <c>nearThreshold</c>. Classes largest first, capped by <c>--top</c>.
    /// </summary>
    private static object? TokensJson(SectionTokens? t, int top) => t is null ? null : new
    {
        total = t.Total.Value,
        totalSource = t.Total.Source,
        totalNearThreshold = Near(t.Total),
        files = t.Files,
        tests = t.Tests.Value,
        testsSource = t.Tests.Source,
        testsNearThreshold = Near(t.Tests),
        testFiles = t.TestFiles,
        classes = t.Classes.Take(top).Select(c => new
        {
            name = c.Name, file = c.File, line = c.Line, tokens = c.Tokens.Value, source = c.Tokens.Source, nearThreshold = Near(c.Tokens)
        }).ToArray()
    };

    private static bool? Near(TokenFigure f) => f.NearThreshold ? true : null;

    /// <summary>
    /// A scope's test value for the JSON report: its test score (apart from <c>total</c>), mass, and
    /// the ratios to production. <c>coveragePercent</c> is absent when no report covered the scope.
    /// </summary>
    private static object TestsJson(TestValue v) => new
    {
        score = v.Score,
        loc = v.Mass.Loc,
        files = v.Mass.Files,
        projects = v.Mass.Projects,
        locVsProdPercent = v.Mass.LocVsProdPercent,
        methods = v.Mass.Methods,
        methodsPerClass = v.MethodsPerClass,
        tokenRatio = v.TokenRatio,
        coveragePercent = v.CoveragePercent
    };

    /// <summary>The <c>--list-groups</c> payload.</summary>
    internal static void WriteGroupList(ScoreReport report)
    {
        var payload = new
        {
            command = "surface-score",
            listGroups = true,
            configuredSections = report.ConfiguredSections,
            // Every section, scored or not, with its size — the list to rank by. `discoveredGroups`
            // below stays what it has always been (sections that scored) so consumers reading it
            // are unaffected.
            sections = AllSections(report)
                .Select(s => new { name = s.Name, total = s.Total, entries = s.Entries, locProd = s.Metrics.LocProd })
                .ToArray(),
            discoveredGroups = report.Groups
                .OrderByDescending(kv => kv.Value.Total)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new
                {
                    name = kv.Key,
                    total = kv.Value.Total,
                    entries = kv.Value.Entries.Count,
                    locProd = kv.Value.Metrics.LocProd
                })
                .ToArray()
        };
        Console.WriteLine(JsonSerializer.Serialize(payload, OutputFormatter.JsonOptionsIgnoreNull));
    }
}
