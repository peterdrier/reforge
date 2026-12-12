using System.Text;
using static Reforge.Commands.SurfaceScoreView;

namespace Reforge.Commands;

/// <summary>The <c>--format markdown</c> output of <c>surface-score</c>.</summary>
internal static class SurfaceScoreMarkdownFormatter
{
    internal static void Write(ScoreReport report, string? groupFilter, int top, int topSymbols, BaselineComparison? baseline, bool explain)
    {
        var sb = new StringBuilder();
        var orderedGroups = FilterAndOrderGroups(report, groupFilter);
        AppendSummary(sb, report, orderedGroups, groupFilter);

        if (baseline is not null)
            AppendBaseline(sb, report, baseline);

        AppendDiagnostics(sb, report);

        foreach (var line in PublicWriteSurfaceLines(report, groupFilter, markdown: true))
        {
            sb.AppendLine(line);
            sb.AppendLine();
        }

        if (orderedGroups.Count == 0)
        {
            sb.AppendLine(groupFilter is null
                ? "_No scored items found._"
                : $"_No items in group `{groupFilter}`._");
            Console.WriteLine(sb.ToString());
            return;
        }

        AppendGroupTable(sb, orderedGroups);
        AppendTestCorpus(sb, report);
        AppendRuleTotals(sb, report, orderedGroups, groupFilter, explain);

        foreach (var g in orderedGroups)
            AppendGroup(sb, report, g, top);

        AppendTopSymbols(sb, report, groupFilter, topSymbols);

        if (groupFilter is null)
            AppendDuplicateOwners(sb, report);

        Console.WriteLine(sb.ToString());
    }

    private static void AppendSummary(StringBuilder sb, ScoreReport report, List<GroupScore> scopedGroups, string? groupFilter)
    {
        sb.AppendLine("# Surface Score");
        sb.AppendLine();
        sb.AppendLine($"- **Surface Score**: {report.SurfaceTotal}");
        sb.AppendLine($"- **Implementation Shape Score**: {report.ImplementationShapeTotal}");
        sb.AppendLine($"- **Test Score** (separate, not in the total): {report.TestTotal}");
        sb.AppendLine($"- **Total**: {report.Total}");
        sb.AppendLine($"- **Types analyzed**: {report.TypesAnalyzed}");
        sb.AppendLine($"- **Corpus**{(groupFilter is null ? "" : $" (`{groupFilter}`)")}: " +
                      $"{MetricsLine(ScopedMetrics(report, scopedGroups, groupFilter))}");
        sb.AppendLine($"- **Surface**: {SurfaceLine(ScopedSurface(report, scopedGroups, groupFilter))}");
        // Gated on the scoped value, not on whether a report was given: a report that matched
        // nothing in this scope leaves it unmeasured, which must not print as a measured 0%.
        var coverage = ScopedCoverage(report, scopedGroups, groupFilter);
        if (coverage.HasData)
            sb.AppendLine($"- **Coverage**: {CoverageLine(coverage)} ({report.CoverageFormat})");
        sb.AppendLine($"- **Groups**: {report.Groups.Count}");
        sb.AppendLine($"- **Config**: {(report.ConfigPath ?? "(defaults, no reforge.surface-score.json found)")}");
        sb.AppendLine();
    }

    private static void AppendBaseline(StringBuilder sb, ScoreReport report, BaselineComparison baseline)
    {
        var s = baseline.Solution;
        var lowConfidence = baseline.BuildStateMismatch ? " — **LOW CONFIDENCE** (build-state mismatch; see Diagnostics)" : "";
        sb.AppendLine($"## Baseline comparison (`{Path.GetFileName(baseline.BaselinePath)}`)");
        sb.AppendLine();
        sb.AppendLine($"- **Verdict**: `{s.Verdict}` — **improvement: {s.Improvement}** (neither axis worse, or a bounded split or coupling-fix trade){lowConfidence}");
        if (s.TradeReason is { } reason) sb.AppendLine($"- Accepted trade `{reason}`");
        sb.AppendLine($"- **Surface**: {s.BaseSurface} → {s.NowSurface} ({s.SurfaceDelta:+0;-0;0})");
        sb.AppendLine($"- **Implementation shape**: {s.BaseShape} → {s.NowShape} ({s.ShapeDelta:+0;-0;0})");
        sb.AppendLine();

        if (report.SuspiciousImprovements.Count > 0)
        {
            sb.AppendLine("### Suspicious Improvements");
            sb.AppendLine();
            foreach (var si in report.SuspiciousImprovements)
                sb.AppendLine($"- **{si.Scope}** (`{si.Kind}`): {si.Message}");
            sb.AppendLine();
        }

        AppendGroupDeltas(sb, baseline);
    }

    private static void AppendGroupDeltas(StringBuilder sb, BaselineComparison baseline)
    {
        var changed = baseline.Groups
            .Where(g => g.SurfaceDelta != 0 || g.ShapeDelta != 0)
            .OrderBy(g => g.Verdict == "traded" ? 0 : g.Verdict == "regressed" ? 1 : 2)
            .ThenByDescending(g => g.ShapeDelta)
            .ToList();
        if (changed.Count == 0) return;

        sb.AppendLine("### Per-group deltas");
        sb.AppendLine();
        sb.AppendLine("| Group | Verdict | Surface Δ | Complexity Δ |");
        sb.AppendLine("|---|---|---:|---:|");
        foreach (var g in changed)
            sb.AppendLine($"| {g.Scope} | `{g.Verdict}` | {g.SurfaceDelta:+0;-0;0} | {g.ShapeDelta:+0;-0;0} |");
        sb.AppendLine();
    }

    private static void AppendDiagnostics(StringBuilder sb, ScoreReport report)
    {
        if (report.Diagnostics.Count == 0) return;

        sb.AppendLine("## Diagnostics");
        sb.AppendLine();
        foreach (var d in report.Diagnostics)
            sb.AppendLine($"- **{d.Level}** (`{d.Code}`): {d.Message}");

        // The actual compile errors behind a degraded-build warning, fenced so the
        // alignment survives markdown rendering. Empty (and skipped) when clean.
        var buildLines = BuildDiagnosticLines(report.BuildHealth).ToList();
        if (buildLines.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("```");
            foreach (var line in buildLines)
                sb.AppendLine(line);
            sb.AppendLine("```");
        }
        sb.AppendLine();
    }

    private static void AppendGroupTable(StringBuilder sb, List<GroupScore> orderedGroups)
    {
        sb.AppendLine("## Totals by group");
        sb.AppendLine();
        sb.AppendLine("| Group | Score | LOC | Files | Classes | Interfaces | Cognitive p95 | Cognitive max | Max class LOC | Exported write | Test LOC | Tests % of LOC | Coverage |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var g in orderedGroups)
        {
            var m = g.Metrics;
            sb.AppendLine($"| {g.Name} | {g.Total} | {m.LocProd} | {m.Files} | {m.Classes} | {m.Interfaces} | " +
                          $"{m.Cognitive.P95} | {m.Cognitive.Max} | {m.MaxClassLoc} | {g.Surface.ExportedWriteMethods} | " +
                          $"{g.Tests.Loc} | {g.Tests.LocVsProdPercent}% | {(g.Coverage.HasData ? $"{g.Coverage.Percent}%" : "")} |");
        }
        sb.AppendLine();
    }

    /// <summary>
    /// The solution rollup, because the group table's test columns only cover scored groups: a test
    /// project no section claimed has its LOC here and nowhere else in the table.
    /// </summary>
    private static void AppendTestCorpus(StringBuilder sb, ScoreReport report)
    {
        if (report.Tests.Files == 0) return;

        sb.AppendLine($"Solution test corpus: {report.Tests.Loc} LOC in {report.Tests.Files} files across " +
                      $"{report.Tests.Projects} projects ({report.Tests.LocVsProdPercent}% of production LOC)." +
                      (report.UnattributedTestProjects.Count == 0
                          ? ""
                          : $" Attributed to no section: {string.Join(", ", report.UnattributedTestProjects)}."));
        sb.AppendLine();
    }

    private static void AppendRuleTotals(StringBuilder sb, ScoreReport report, List<GroupScore> orderedGroups,
        string? groupFilter, bool explain)
    {
        // When the agent has filtered to one section, the solution-wide rule totals are
        // misleading (they include rules that fired outside the section). Scope the totals
        // table to the selected group; if no filter, keep the solution-wide view.
        var effectiveByRule = groupFilter is null
            ? (IReadOnlyDictionary<string, int>)report.ByRule
            : orderedGroups[0].ByRule;
        if (effectiveByRule.Count == 0) return;

        sb.AppendLine(groupFilter is null ? "## Totals by rule" : $"## Totals by rule (scoped to `{groupFilter}`)");
        sb.AppendLine();
        sb.AppendLine(explain ? "| Rule | Score | What it checks |" : "| Rule | Score |");
        sb.AppendLine(explain ? "|---|---:|---|" : "|---|---:|");
        foreach (var kv in effectiveByRule.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal))
        {
            var desc = SurfaceScoreRuleGlossary.Descriptions.TryGetValue(kv.Key, out var d) ? d : "";
            sb.AppendLine(explain ? $"| `{kv.Key}` | {kv.Value} | {desc} |" : $"| `{kv.Key}` | {kv.Value} |");
        }
        sb.AppendLine();
    }

    private static void AppendGroup(StringBuilder sb, ScoreReport report, GroupScore g, int top)
    {
        sb.AppendLine($"## {g.Name}: surface {g.SurfaceTotal}, shape {g.ImplementationShapeTotal} (total {g.Total})");
        sb.AppendLine();
        AppendGroupFigures(sb, report, g);

        if (g.ByRule.Count > 0)
        {
            sb.AppendLine("| Rule | Score |");
            sb.AppendLine("|---|---:|");
            foreach (var kv in g.ByRule.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal))
                sb.AppendLine($"| `{kv.Key}` | {kv.Value} |");
            sb.AppendLine();
        }

        AppendOffenders(sb, g, top);
    }

    private static void AppendGroupFigures(StringBuilder sb, ScoreReport report, GroupScore g)
    {
        sb.AppendLine($"`{MetricsLine(g.Metrics)}`");
        sb.AppendLine();
        sb.AppendLine($"`{SurfaceLine(g.Surface)}`");
        if (g.Coverage.HasData)
        {
            sb.AppendLine();
            sb.AppendLine($"`{CoverageLine(g.Coverage)}`");
        }
        sb.AppendLine();
        if (TestsLine(report.TestValueOf(g.Name)) is { Length: > 0 } testsLine)
        {
            sb.AppendLine($"`{testsLine}`");
            sb.AppendLine();
        }
    }

    private static void AppendOffenders(StringBuilder sb, GroupScore g, int top)
    {
        var topEntries = g.Entries
            .OrderByDescending(e => e.Points)
            .ThenBy(e => e.Rule, StringComparer.Ordinal)
            .Take(top <= 0 ? int.MaxValue : top)
            .ToList();
        if (topEntries.Count == 0) return;

        sb.AppendLine($"### Top {topEntries.Count} offenders");
        sb.AppendLine();
        sb.AppendLine("| Points | Rule | Symbol | Location |");
        sb.AppendLine("|---:|---|---|---|");
        foreach (var e in topEntries)
        {
            var symbolDisplay = string.IsNullOrEmpty(e.Detail) ? $"`{e.Symbol}`" : $"`{e.Detail}`";
            if (e.Multiplied) symbolDisplay += " _(contracts)_";
            sb.AppendLine($"| {e.Points} | `{e.Rule}` | {symbolDisplay} | `{e.File}:{e.Line}` |");
        }
        sb.AppendLine();
    }

    /// <summary>Cross-rule symbol aggregation — surfaces refactoring targets that span multiple rules.</summary>
    private static void AppendTopSymbols(StringBuilder sb, ScoreReport report, string? groupFilter, int topSymbols)
    {
        var symbolAggs = BuildSymbolAggregates(report, groupFilter, topSymbols);
        if (symbolAggs.Count == 0) return;

        sb.AppendLine($"## Top {symbolAggs.Count} symbols by combined score");
        sb.AppendLine();
        sb.AppendLine("| Total | Symbol | Rules | Location |");
        sb.AppendLine("|---:|---|---|---|");
        foreach (var s in symbolAggs)
        {
            var rules = string.Join(", ", s.ByRule
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => $"`{kv.Key}`={kv.Value}"));
            sb.AppendLine($"| {s.Total} | `{s.Symbol}` | {rules} | `{s.File}:{s.Line}` |");
        }
        sb.AppendLine();
    }

    private static void AppendDuplicateOwners(StringBuilder sb, ScoreReport report)
    {
        if (report.DuplicateOwners.Count == 0) return;

        sb.AppendLine("## Duplicate DbSet ownership");
        sb.AppendLine();
        foreach (var line in report.DuplicateOwners.OrderBy(s => s, StringComparer.Ordinal))
            sb.AppendLine($"- {line}");
        sb.AppendLine();
    }
}
