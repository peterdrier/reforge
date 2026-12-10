using System.CommandLine;
using System.Diagnostics;

namespace Reforge.Commands;

/// <summary>
/// <c>surface-score</c> — scores the durable surface, dependency use, and internal
/// shape of every type in a C# solution. The command is generic: behaviour is driven
/// entirely by <c>reforge.surface-score.json</c> (sections, classifications, weights,
/// DbSet ownership). With no config it falls back to namespace-based grouping and
/// conventional name-pattern classifications.
/// </summary>
public static class SurfaceScoreCommand
{
    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption)
    {
        var configOption = new Option<string?>("--config")
        {
            Description = "Path to reforge.surface-score.json (default: search upward from solution dir). The file defines `sections` (project-specific section/ownership map), classifications, weights, and DbSet ownership."
        };
        var groupOption = new Option<string?>("--group")
        {
            Description = "Restrict output to a single section/group. First checks configured sections (from --config or the discovered reforge.surface-score.json); then falls back to namespace-derived group names. Emits a diagnostic if the requested name matches nothing."
        };
        var topOption = new Option<int>("--top")
        {
            Description = "Number of top offenders to show per group (default 10). Pass 0 for no cap.",
            DefaultValueFactory = _ => 10
        };
        var allOption = new Option<bool>("--all")
        {
            Description = "Show every scored entry — alias for --top 0. Useful when an agent wants the full picture for combinatorial refactoring."
        };
        var topSymbolsOption = new Option<int>("--top-symbols")
        {
            Description = "Number of symbols to include in the cross-rule symbol aggregation (default 25). The view sums each symbol's points across every rule so combinations are visible.",
            DefaultValueFactory = _ => 25
        };
        var listGroupsOption = new Option<bool>("--list-groups")
        {
            Description = "List configured sections (from config) and groups discovered in the analysis, then exit."
        };
        var baselineOption = new Option<string?>("--baseline")
        {
            Description = "Path to a prior `surface-score --format json` output. Compares current surface and implementation-shape scores against it and applies a two-axis gate: progress is neither axis worse and one better, a split whose new seam costs at most a quarter of the shape it removes, or a coupling fix that adds at most a quarter of the dependency points it removes in new code. Any other surface drop bought with a shape rise is reported as a 'traded' verdict (not an improvement) plus a Suspicious Improvements section. Run per-commit (parent commit's JSON as baseline) to catch score-driven consolidation at the moment it happens."
        };
        var maxBuildDiagnosticsOption = new Option<int>("--max-build-diagnostics")
        {
            Description = "Cap on the number of individual compile errors listed when the workspace compile is degraded (default 25). 0 = unlimited. Only the listed detail is capped — the error/unresolved counts are always exact.",
            DefaultValueFactory = _ => 25
        };
        var allowDegradedOption = new Option<bool>("--allow-degraded")
        {
            Description = "Score even when the solution did not compile cleanly. Without this, a degraded build prints no score and exits 2, because a partial score reads as authoritative and has been quoted from broken trees before. With it, the score is printed, the result is marked degraded, and the exit code is 0."
        };

        var coverageOption = new Option<string?>("--coverage")
        {
            Description = "Coverage report to attribute to sections by assembly: Cobertura XML (Coverlet, ReportGenerator) or dotCover DetailedXML. Reported beside each section's size; never scored."
        };

        var countTokensOption = new Option<bool>("--count-tokens")
        {
            Description = "Count exact tokens for files the cache lacks with Anthropic's count_tokens API, using ANTHROPIC_API_KEY. Counts are net of a one-character baseline request and cached by model and content hash. sectionSize, classSize and testSize price every file's exact count when one is cached or counted, and a lexical estimate otherwise; estimates within 5% of a threshold are flagged near-threshold."
        };
        var tokenCacheOption = new Option<string?>("--token-cache")
        {
            Description = "Token cache file, read on every run and shared safely by concurrent runs (default: $REFORGE_TOKEN_CACHE, else <LocalApplicationData>/reforge/token-cache.txt)."
        };

        var libraryOption = new Option<bool>("--library")
        {
            Description = "Score the solution as a library: exportedUnusedExternally is not charged, because a package's consumers are outside the solution and every public method would otherwise pay for having none inside it. Same as `\"libraryMode\": true` in the config. Off by default; a baseline scored in the other mode is refused."
        };

        var explainOption = new Option<bool>("--explain")
        {
            Description = "Add a one-line description of every rule that fired (text: a Rules block; JSON: `ruleGlossary`)."
        };
        var helpersOption = new Option<bool>("--helpers")
        {
            Description = "Add `helperCandidates` (stateless helper types) to the JSON. Emitted without the flag when the solution has conservation anchors, because a later --baseline run needs them."
        };

        var command = new Command("surface-score",
            "Score a solution's durable surface, dependency use, and implementation shape (config-driven). Supports Compact, Markdown, and JSON output.")
        {
            configOption,
            groupOption,
            topOption,
            allOption,
            topSymbolsOption,
            listGroupsOption,
            baselineOption,
            maxBuildDiagnosticsOption,
            allowDegradedOption,
            coverageOption,
            countTokensOption,
            tokenCacheOption,
            libraryOption,
            explainOption,
            helpersOption
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var sw = Stopwatch.StartNew();
            var solutionPath = parseResult.GetValue(solutionOption);
            var configPath = parseResult.GetValue(configOption);
            var groupFilter = parseResult.GetValue(groupOption);
            var top = parseResult.GetValue(topOption);
            var all = parseResult.GetValue(allOption);
            var topSymbols = parseResult.GetValue(topSymbolsOption);
            var listGroups = parseResult.GetValue(listGroupsOption);
            var baselinePath = parseResult.GetValue(baselineOption);
            var maxBuildDiagnostics = parseResult.GetValue(maxBuildDiagnosticsOption);
            var allowDegraded = parseResult.GetValue(allowDegradedOption);
            var coveragePath = parseResult.GetValue(coverageOption);
            var format = parseResult.GetValue(formatOption);
            var countTokens = parseResult.GetValue(countTokensOption);
            var tokenCache = parseResult.GetValue(tokenCacheOption);
            var library = parseResult.GetValue(libraryOption);
            var explain = parseResult.GetValue(explainOption);
            var helpers = parseResult.GetValue(helpersOption);

            // --all is an alias for --top 0 (no cap). int.MaxValue is the sentinel for "show
            // everything" through the Take(top) calls downstream.
            if (all || top == 0) top = int.MaxValue;

            var (solution, handle) = await WorkspaceHelper.OpenSolutionAsync(solutionPath);
            using (handle)
            {
                var solutionDir = LocationHelper.GetSolutionDirectory(solution);
                var config = SurfaceScoreConfig.LoadOrDefault(configPath, solutionDir, out var loadedFrom);
                config.LibraryMode |= library;

                using var tokens = TokenSession.Open(countTokens, tokenCache, Console.Error);
                var measurer = tokens.Measurer;
                var engine = new SurfaceScoreEngine(config, solutionDir) { Tokens = measurer };
                var report = await engine.ScoreAsync(solution, ct, maxBuildDiagnostics);
                tokens.Save(Console.Error);
                Console.Error.WriteLine($"tokens: total {report.Tokens?.Total} ({report.Tokens?.Total.Source}) requests={measurer.Requests} cacheHits={measurer.CacheHits} failures={measurer.Failures} model={measurer.Model} cache={tokens.CachePath}");
                report.ConfigPath = loadedFrom;
                if (report.LibraryMode)
                    report.Diagnostics.Add(new ScoreDiagnostic("info", "library-mode",
                        "Library mode: exportedUnusedExternally is not charged; the public API is taken to have consumers outside the solution."));

                if (coveragePath is not null)
                {
                    if (File.Exists(coveragePath))
                        report.AttachCoverage(CoverageReportReader.Read(coveragePath, report.SectionByAssembly));
                    else
                        report.Diagnostics.Add(new ScoreDiagnostic("warning", "coverage-not-found", $"Coverage report not found: {coveragePath}"));
                }

                // Build-health: when the analyzed solution did not compile cleanly the score is
                // partial, so by default nothing is printed and the command exits 2. The
                // diagnostics entry is still added first, so the --allow-degraded output carries
                // the same marker in every format that it always did.
                if (report.BuildHealth.Degraded)
                {
                    var buildMsg = BuildInspector.DescribeDegraded(report.BuildHealth);
                    report.Diagnostics.Add(new ScoreDiagnostic("warning", "degraded-build", buildMsg));

                    if (!allowDegraded)
                    {
                        // Return before any stdout write, including --list-groups: a section list
                        // read off a broken compilation is as misleading as a score, and one
                        // contract is easier to rely on than a per-flag exception.
                        sw.Stop();
                        Telemetry.Log("surface-score",
                            $"refused=degraded-build errors={report.BuildHealth.CompilationErrorCount} unresolved={report.BuildHealth.UnresolvedReferenceCount}",
                            0, sw.ElapsedMilliseconds);
                        return DegradedBuildGate.Refuse(report.BuildHealth, "surface-score", Console.Error);
                    }

                    DegradedBuildGate.Warn(report.BuildHealth, "surface-score", Console.Error);
                }

                BaselineComparison? baseline = null;
                if (baselinePath is not null)
                {
                    if (File.Exists(baselinePath) && SurfaceScoreBaseline.VersionMismatch(baselinePath) is { } versionMessage)
                    {
                        Console.Error.WriteLine($"surface-score: {versionMessage}");
                        report.Diagnostics.Add(new ScoreDiagnostic("warning", "baseline-scoring-version", versionMessage));
                    }
                    else if (File.Exists(baselinePath) && SurfaceScoreBaseline.ModeMismatch(baselinePath, report.LibraryMode) is { } modeMessage)
                    {
                        Console.Error.WriteLine($"surface-score: {modeMessage}");
                        report.Diagnostics.Add(new ScoreDiagnostic("warning", "baseline-library-mode", modeMessage));
                    }
                    else if (File.Exists(baselinePath))
                    {
                        baseline = SurfaceScoreBaseline.Compare(report, baselinePath);
                        report.SuspiciousImprovements.AddRange(baseline.Suspicious);
                        if (baseline.BaselineAnchorsMissing)
                            report.Diagnostics.Add(new ScoreDiagnostic("info", "baseline-anchors-missing",
                                "Baseline JSON predates conservationAnchors (v0.19+); conservation coverage degraded to ambiguous."));
                        if (baseline.BuildStateMismatch)
                            report.Diagnostics.Add(new ScoreDiagnostic("warning", "baseline-build-state-mismatch",
                                baseline.BuildStateMismatchMessage!));
                    }
                    else
                    {
                        report.Diagnostics.Add(new ScoreDiagnostic("warning", "baseline-not-found",
                            $"--baseline '{baselinePath}' does not exist; skipping Pareto comparison."));
                    }
                }

                // Build a missing-group diagnostic *before* writing output so every format
                // surfaces the same signal. Two distinct cases:
                //   - the name is not a section of this solution (no assembly of that name)
                //   - the section exists but scored nothing
                if (groupFilter is not null)
                {
                    var present = report.Groups.ContainsKey(groupFilter);
                    var known = report.ConfiguredSections.Contains(groupFilter, StringComparer.OrdinalIgnoreCase);
                    if (!present && !known)
                    {
                        report.Diagnostics.Add(new ScoreDiagnostic("warning", "group-not-found",
                            $"--group '{groupFilter}' is not a section of this solution. " +
                            $"Sections (one per assembly): {string.Join(", ", report.ConfiguredSections)}."));
                    }
                    else if (!present)
                    {
                        report.Diagnostics.Add(new ScoreDiagnostic("warning", "group-empty",
                            $"--group '{groupFilter}' is a section of this solution but scored no entries — " +
                            "every type in that assembly is unscored (e.g. pure DTOs that fail the data-carrier check)."));
                    }
                }

                if (listGroups)
                {
                    WriteGroupList(report, format);
                }
                else if (format == OutputFormat.Json)
                {
                    WriteJson(report, groupFilter, top, topSymbols, baseline, explain, helpers);
                }
                else if (format == OutputFormat.Markdown)
                {
                    WriteMarkdown(report, groupFilter, top, topSymbols, baseline, explain);
                }
                else
                {
                    WriteCompact(report, groupFilter, top, topSymbols, baseline, explain);
                }

                sw.Stop();
                Telemetry.Log("surface-score",
                    $"groups={report.Groups.Count} types={report.TypesAnalyzed} filter={(groupFilter ?? "(all)")} cfg={(loadedFrom is null ? "default" : Path.GetFileName(loadedFrom))}",
                    report.Total, sw.ElapsedMilliseconds);

                return 0;
            }
        });

        return command;
    }

    // ----------------------- Writers -----------------------

    internal static void WriteCompact(ScoreReport report, string? groupFilter, int top, int topSymbols, BaselineComparison? baseline, bool explain = false)
        => SurfaceScoreCompactFormatter.Write(report, groupFilter, top, topSymbols, baseline, explain);

    internal static void WriteMarkdown(ScoreReport report, string? groupFilter, int top, int topSymbols, BaselineComparison? baseline, bool explain = false)
        => SurfaceScoreMarkdownFormatter.Write(report, groupFilter, top, topSymbols, baseline, explain);

    internal static void WriteJson(ScoreReport report, string? groupFilter, int top, int topSymbols, BaselineComparison? baseline,
        bool explain = false, bool helpers = false)
        => SurfaceScoreJsonFormatter.Write(report, groupFilter, top, topSymbols, baseline, explain, helpers);

    internal static void WriteGroupListForTest(ScoreReport report, OutputFormat format)
        => WriteGroupList(report, format);

    private static void WriteGroupList(ScoreReport report, OutputFormat format)
    {
        if (format == OutputFormat.Json)
            SurfaceScoreJsonFormatter.WriteGroupList(report);
        else
            SurfaceScoreCompactFormatter.WriteGroupList(report);
    }
}
