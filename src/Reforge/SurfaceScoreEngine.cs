using Microsoft.CodeAnalysis;

namespace Reforge;

/// <summary>
/// Computes a Surface Score for a Roslyn <see cref="Solution"/> using the supplied
/// <see cref="SurfaceScoreConfig"/>. The engine is intentionally generic: sections come from
/// the solution's assemblies, and the remaining domain knowledge (classifications, weights,
/// per-section policy) enters only through config.
/// <para>
/// This file holds the order the passes run in and the accumulator they all write through. Each
/// pass lives in its own <c>SurfaceScoreEngine.*.cs</c> partial, named for what it charges for —
/// so a rule change touches one file, and <see cref="ScoreAsync"/> stays readable as the sequence
/// it is. The report shapes are in <c>ScoreReport.cs</c>.
/// </para>
/// </summary>
public sealed partial class SurfaceScoreEngine
{
    private readonly SurfaceScoreConfig _config;
    private readonly string _solutionDirectory;


    public SurfaceScoreEngine(SurfaceScoreConfig config, string solutionDirectory)
    {
        _config = config;
        _solutionDirectory = solutionDirectory;
    }

    /// <summary>
    /// Exact token counts, from the cache and, with a counter, the API. Every text without one is
    /// estimated (see <see cref="TokenEstimator"/>), so the size rules run either way; when null,
    /// every figure is an estimate.
    /// </summary>
    public TokenMeasurer? Tokens { get; init; }

    /// <summary>
    /// Build health the caller already inspected, so the report carries it without a second
    /// inspection: binding every method body for diagnostics is cached by nothing.
    /// </summary>
    public BuildHealth? KnownBuildHealth { get; init; }

    public async Task<ScoreReport> ScoreAsync(Solution solution, CancellationToken ct, int maxBuildDiagnostics = 25)
    {
        var report = new ScoreReport
        {
            LibraryMode = _config.LibraryMode,
            ConfigHash = SectionSnapshotAnalyzer.ConfigHash(_config)
        };
        var classified = (await SolutionClassifier.ClassifyAsync(solution, _config, _solutionDirectory, ct)).ToList();
        report.TypesAnalyzed = classified.Count;
        // What "inside the solution" means for this run, computed once and passed to the passes
        // that need it rather than held on the engine: an engine is not otherwise run-scoped, and a
        // field would be wrong the moment one instance scored two solutions.
        //
        // Assembly membership, not `Location.IsInSource`. The two agree only for the common project
        // layout: where one project references another as a compiled DLL rather than a
        // ProjectReference, the type arrives as a metadata symbol with no source location while its
        // assembly is very much part of the analysed set. This is the definition
        // SolutionClassifier itself uses.
        var analyzedAssemblies = new HashSet<string>(
            classified.Select(c => c.Type.ContainingAssembly?.Name).OfType<string>(),
            StringComparer.Ordinal);
        report.ConfiguredSections.AddRange(classified
            .Select(c => c.Group).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.Ordinal));
        foreach (var c in classified)
            if (c.Type.ContainingAssembly?.Name is { } assemblyName)
                report.SectionByAssembly[assemblyName] = c.Group;

        // A classification the config file declares but that ends up on no type switches its rules
        // off in silence, and the silence is worse than it looks: the merge is TryAdd, so declaring
        // a key REPLACES the default patterns for it. A block pointing at a directory that was
        // renamed away doesn't fall back — it classifies nothing, and every rule keyed to that tag
        // reads zero. Zero is indistinguishable from "clean" in the output, which is how a block
        // aimed at a project that has since been renamed away sits in a config indefinitely.
        // Only file-declared keys are reported: defaults legitimately match nothing on solutions
        // that have no repositories or no controllers, and warning about those would be noise on
        // every run.
        var deadClassifications = DeadClassifications(classified);
        if (deadClassifications.Count > 0)
            report.Diagnostics.Add(new ScoreDiagnostic("warning", "dead-config-classification",
                $"Config classifications match no type in this solution, so every rule keyed to them scores " +
                $"zero: {string.Join(", ", deadClassifications)}. Declaring a classification REPLACES the " +
                $"built-in patterns for that key rather than adding to them — check its " +
                $"paths/namespaces/namePatterns against the solution's actual layout, or delete the block to " +
                $"restore the defaults."));

        // A key no rule reads is inert whatever it matches — the classification typo that the
        // dead-classification check above cannot see, because the patterns may match plenty.
        var unknownClassifications = _config.DeclaredClassifications
            .Where(k => !SurfaceScoreConfig.KnownClassifications.Contains(k))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();
        if (unknownClassifications.Count > 0)
            report.Diagnostics.Add(new ScoreDiagnostic("warning", "unknown-config-classification",
                $"Config declares classifications no rule reads, so they are ignored: {string.Join(", ", unknownClassifications)}. " +
                $"Readable classifications are: {string.Join(", ", SurfaceScoreConfig.KnownClassifications.OrderBy(k => k, StringComparer.Ordinal))}."));

        // The same trap on the weights table. This is what a retired rule leaves behind in a config
        // that tuned it: a number that reads like policy and is scored by nothing.
        var unknownWeights = _config.Weights.Keys
            .Where(k => !SurfaceScoreConfig.KnownWeights.Contains(k))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();
        if (unknownWeights.Count > 0)
            report.Diagnostics.Add(new ScoreDiagnostic("warning", "unknown-config-weight",
                $"Config sets weights for rules that do not exist, so they do nothing: {string.Join(", ", unknownWeights)}. " +
                $"Either the name is misspelled or the rule was retired — the rule glossary printed " +
                $"with this report lists the names that exist."));

        // A key this version dropped would otherwise change meaning in silence: `sections` decided
        // DTO anchors and suppressed penalties for whole sections.
        var removedField = _config.UnreadConfigKeysWarning();
        if (removedField is not null)
            report.Diagnostics.Add(new ScoreDiagnostic("warning", "removed-config-field", removedField));

        // Single canonical index — built once, shared by every pass that resolves a dependency.
        // Keyed by SolutionClassifier.TypeKey (declaring assembly + fully qualified name):
        // the name alone is not unique across a solution, and collapsing two assemblies' identically
        // named types would resolve a consumer into the wrong section.
        var typesByDisplay = classified.ToDictionary(
            c => SolutionClassifier.TypeKey(c.Type), c => c, StringComparer.Ordinal);

        // Section architecture: resolve each section's shape once. Feeds the conservation anchors
        // and the escape-analysis advisory; no rule scores a section for its shape.
        var architecture = await SectionShapeAnalyzer.AnalyzeAsync(solution, classified, _config, _solutionDirectory, ct);

        // Read/write per method and external use per symbol, resolved once. Pass 1 charges off
        // it and the census reports off it, so the two never disagree — see MethodBehaviourMap.
        var behaviour = await MethodBehaviourAnalyzer.AnalyzeAsync(solution, classified, ct);

        // Pass 1 — durable surface
        ScoreDurableSurface(classified, report, analyzedAssemblies, behaviour);

        // Pass 2 — dependency use
        var structure = await AssemblyStructure.GetAsync(solution, ct);
        var pricedSectionPairs = await ScoreDependencyUseAsync(classified, typesByDisplay, report, structure, solution, ct);
        await ScoreProjectReferencesAsync(solution, report, pricedSectionPairs, structure, ct);

        // Pass 3 — signature shape (surface axis)
        await ScoreSignatureShape(classified, report, solution, behaviour, ct);

        // Pass 4 — write-capable interface used read-only. Needs the semantic model and
        // is the most expensive pass, so it runs last.
        await ScoreWriteCapableUsedReadOnlyAsync(classified, solution, report, ct);

        // Cross-cutting: duplicate DbSet owners (resource ownership), one-implementation interfaces.
        ScoreDuplicateDbSetOwners(classified, solution, report, ct);
        ScoreOneImplementationInterfaces(classified, report, behaviour);

        // Pass 5 — implementation shape (separate scalar), the counterweight to surface: the
        // contents census, class size, and structural action-dispatcher detection. The call-path
        // fold is solution-wide and only names, in a census entry's detail, what a method reaches
        // through helpers that only it calls.
        var fold = await CallPathComplexity.BuildAsync(solution, analyzedAssemblies, ct);
        await ScoreContentsAsync(solution, classified, report, analyzedAssemblies, fold, ct);
        await ScoreImplementationComplexityAsync(classified, report, solution, ct, analyzedAssemblies, behaviour);

        // Pass 6 — boundary-input surface. Charges for parameter/command objects that hide a
        // long argument list (so a parameter-object refactor can't game methodParameterOverflow).
        ScoreBoundaryInputs(classified, typesByDisplay, report, ct);
        await ScoreInlineParameterObjectConstructionAsync(typesByDisplay, solution, report, ct);

        // Pass 7: size in tokens, exact where counted and estimated elsewhere.
        var testFiles = await TestMassAnalyzer.CollectFilesAsync(solution, classified, ct);
        report.Tokens = await TokenCensus.MeasureAsync(TokenCensus.Collect(classified, ct), Tokens, ct, testFiles);
        ScoreSize(report.Tokens, report);

        // Section-architecture advisories + conservation anchors.
        EmitSectionAdvisories(architecture, report);
        report.ConservationAnchors = BuildConservationAnchors(architecture, report);
        report.HelperCandidates = BuildHelperCandidates(classified);

        // Size/complexity metrics per section. Informational, and computed over the same
        // classified corpus the rules ran on, so a score delta can be read against the size that
        // produced it: a section's points can fall because its API shrank or because its code did,
        // and the score alone cannot tell those apart.
        var (metricsBySection, solutionMetrics) = SectionMetricsAnalyzer.Analyze(classified, ct);
        report.Metrics = solutionMetrics;
        foreach (var (section, metrics) in metricsBySection)
        {
            report.MetricsBySection[section] = metrics;
            if (report.Groups.TryGetValue(section, out var group)) group.Metrics = metrics;
        }

        // Exported/internal x read/write census per section, and which exported symbols any other
        // assembly names. Informational, over the same corpus — see SurfaceCensusAnalyzer.
        var census = SurfaceCensusAnalyzer.Analyze(classified, behaviour);
        report.Surface = census.Solution;
        report.Edges.AddRange(census.Edges);
        foreach (var (section, surface) in census.BySection)
        {
            report.SurfaceBySection[section] = surface;
            if (report.Groups.TryGetValue(section, out var group)) group.Surface = surface;
        }

        // Test mass per section. A separate corpus from everything above (the classifier admits
        // no test project), reported as size and scored nowhere — see TestMassAnalyzer.
        var (testsBySection, solutionTests, unattributedTests) =
            await TestMassAnalyzer.AnalyzeAsync(solution, classified, metricsBySection, ct);
        report.Tests = solutionTests;
        report.UnattributedTestProjects.AddRange(unattributedTests);
        foreach (var (section, tests) in testsBySection)
        {
            report.TestsBySection[section] = tests;
            if (report.Groups.TryGetValue(section, out var group)) group.Tests = tests;
        }
        if (unattributedTests.Count > 0)
            report.Diagnostics.Add(new ScoreDiagnostic("info", "unattributedTestProject",
                $"Test projects whose references named no single section, counted in the solution rollup only: {string.Join(", ", unattributedTests)}."));

        // Build health: detect a degraded (unbuilt/erroring) compilation so a partial
        // score is never mistaken for a complete one. Reuses the per-project compilations
        // the passes above already realized (Roslyn caches them), so this is near-free.
        report.BuildHealth = KnownBuildHealth ?? await BuildInspector.InspectAsync(solution, maxBuildDiagnostics, ct);

        return report;
    }

    /// <summary>
    /// File-declared classifications that landed on no type. Read off the tags the classifier
    /// actually assigned, not off pattern matching, so a block whose globs match only the wrong
    /// kind — a <c>readServiceInterface</c> whose names hit classes, say — reports here too: the
    /// classifier strips kind-inappropriate tags, and a stripped tag scores exactly like a tag that
    /// never matched. Keys no rule reads are left out; they get their own diagnostic, and reporting
    /// a typo twice helps nobody.
    /// </summary>
    private List<string> DeadClassifications(List<ClassifiedType> classified)
    {
        if (_config.DeclaredClassifications.Count == 0) return new List<string>();

        var applied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in classified)
            foreach (var tag in c.Tags)
                applied.Add(tag);

        return _config.DeclaredClassifications
            .Where(k => SurfaceScoreConfig.KnownClassifications.Contains(k) && !applied.Contains(k))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();
    }

    // ---------------- Shared accumulator ----------------

    private (string File, int Line) LocateMember(Location? loc, ClassifiedType fallback)
    {
        if (loc is null)
            return (fallback.File, fallback.Line);
        var ls = loc.GetLineSpan();
        var file = LocationHelper.NormalizePath(ls.Path, _solutionDirectory);
        return (file, ls.StartLinePosition.Line + 1);
    }

    private void AddEntry(ScoreReport report, string groupName, string rule, int points,
        ISymbol symbol, string file, int line, string? detail)
    {
        var (scaled, multiplied) = ApplyContractsMultiplier(rule, points, symbol);
        AddEntryByName(report, groupName, rule, scaled, symbol.Name, file, line, QualifyMethod(symbol, detail),
            multiplied ? ScoreOrigin.Contracts : OriginOf(symbol), multiplied);
    }

    /// <summary>
    /// A method's detail led by <c>Type.Method</c> rather than the bare name, which repeats across
    /// types (several <c>AnalyzeAsync</c>). Only a detail that starts with the method's name is
    /// rewritten; with no detail, the qualified name becomes the detail.
    /// </summary>
    internal static string? QualifyMethod(ISymbol symbol, string? detail)
    {
        if (symbol is not IMethodSymbol { MethodKind: MethodKind.Ordinary, ContainingType: { } type }) return detail;
        var name = symbol.Name;
        var qualified = $"{type.Name}.{name}";
        if (detail is null) return qualified;
        bool leadsWithName = detail.StartsWith(name, StringComparison.Ordinal)
            && (detail.Length == name.Length || !(char.IsLetterOrDigit(detail[name.Length]) || detail[name.Length] == '_'));
        return leadsWithName ? qualified + detail[name.Length..] : detail;
    }

    private static string OriginOf(ISymbol symbol) =>
        symbol.ContainingAssembly?.Name is { } asm && AssemblySections.IsContractsAssembly(asm)
            ? ScoreOrigin.Contracts
            : ScoreOrigin.Main;

    /// <summary>
    /// Scales a surface charge on a declaration in a satellite <c>&lt;Section&gt;.Contracts</c>
    /// assembly. The same type in a <c>Contracts/</c> folder inside the section's own assembly is
    /// not scaled: reaching it means referencing the whole assembly, while a satellite assembly can
    /// be referenced on its own — wider reach, and correspondingly harder to ever take back.
    /// </summary>
    /// <remarks>
    /// Two deliberate exclusions. <b>Credits are never scaled</b> — doubling a negative would turn
    /// the multiplier into a reward for publishing, which is the opposite of the intent. <b>The
    /// implementation-shape axis is never scaled</b> — it is the counterweight to surface and has to
    /// keep meaning "implementation this section carries", the same unit everywhere it is measured.
    /// </remarks>
    private (int Points, bool Multiplied) ApplyContractsMultiplier(string rule, int points, ISymbol symbol)
    {
        if (points <= 0) return (points, false);
        if (SurfaceScoreRuleGroups.IsImplementationShape(rule)) return (points, false);
        if (OriginOf(symbol) != ScoreOrigin.Contracts) return (points, false);

        // <= 1 is a no-op rather than an error, and 0 in particular must not silently delete the
        // charge: a config typo should weaken the rule, never erase the surface it measures.
        var multiplier = _config.ContractsAssemblyMultiplier;
        if (multiplier <= 1) return (points, false);
        return (points * multiplier, true);
    }

    /// <summary>
    /// Section-level entries (missing surfaces, cross-section uses) aren't tied to a single
    /// declared symbol, so they carry an explicit name instead of an <see cref="ISymbol"/>.
    /// </summary>
    private static void AddEntryByName(ScoreReport report, string groupName, string rule, int points,
        string symbolName, string file, int line, string? detail,
        string origin = ScoreOrigin.Main, bool multiplied = false)
    {
        if (points == 0) return;
        if (!report.Groups.TryGetValue(groupName, out var g))
        {
            g = new GroupScore { Name = groupName };
            report.Groups[groupName] = g;
        }
        var entry = new ScoreEntry(rule, points, symbolName, groupName, file, line, detail)
        {
            Origin = origin,
            Multiplied = multiplied
        };
        g.Entries.Add(entry);
        g.Total += points;
        g.ByRule[rule] = g.ByRule.GetValueOrDefault(rule) + points;
        report.Total += points;
        report.ByRule[rule] = report.ByRule.GetValueOrDefault(rule) + points;

        // Split into the two axes. Surface and implementation shape are tracked separately so
        // a baseline comparison can apply a Pareto gate instead of netting one against the other.
        if (SurfaceScoreRuleGroups.IsImplementationShape(rule))
        {
            g.ImplementationShapeTotal += points;
            report.ImplementationShapeTotal += points;
        }
        else
        {
            g.SurfaceTotal += points;
            report.SurfaceTotal += points;
            if (origin == ScoreOrigin.Contracts) g.ContractsSurfaceTotal += points;
            else g.MainSurfaceTotal += points;
        }
    }
}
