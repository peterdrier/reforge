using static Reforge.Commands.SurfaceScoreView;

namespace Reforge.Commands;

/// <summary>The default, plain terse output of <c>surface-score</c>.</summary>
internal static class SurfaceScoreCompactFormatter
{
    /// <summary>The scope's header lines, kept so a group block can skip any line that would only repeat one.</summary>
    private sealed record HeaderLines(string Metrics, string Surface, string Tests, string Coverage);

    internal static void Write(ScoreReport report, string? groupFilter, int top, int topSymbols, BaselineComparison? baseline, bool explain)
    {
        Console.WriteLine($"surface-score: surface={report.SurfaceTotal} implementationShape={report.ImplementationShapeTotal} total={report.Total} tests={report.TestTotal} (not in total) types={report.TypesAnalyzed} groups={report.Groups.Count} config={(report.ConfigPath ?? "(defaults)")}");
        var orderedGroups = FilterAndOrderGroups(report, groupFilter);
        var header = WriteHeader(report, orderedGroups, groupFilter);

        foreach (var d in report.Diagnostics)
            Console.WriteLine($"! {d.Level}: {d.Message}");

        // Under the degraded-build warning: the actual errors. Nothing when clean.
        foreach (var line in BuildDiagnosticLines(report.BuildHealth))
            Console.WriteLine(line);

        if (baseline is not null)
            WriteBaseline(report, baseline);

        WritePublicWriteSurface(report, groupFilter);

        if (orderedGroups.Count == 0)
        {
            if (report.Diagnostics.Count == 0)
                Console.WriteLine(groupFilter is null ? "(no scored items)" : $"(no items in group '{groupFilter}')");
            return;
        }

        if (explain)
            WriteGlossary(report, orderedGroups, groupFilter);

        WriteGroupTotals(orderedGroups);
        foreach (var g in orderedGroups)
            WriteGroup(report, g, header, top);

        WriteTopSymbols(report, groupFilter, topSymbols);
    }

    private static HeaderLines WriteHeader(ScoreReport report, List<GroupScore> scopedGroups, string? groupFilter)
    {
        var coverage = ScopedCoverage(report, scopedGroups, groupFilter);
        var header = new HeaderLines(
            MetricsLine(ScopedMetrics(report, scopedGroups, groupFilter)),
            SurfaceLine(ScopedSurface(report, scopedGroups, groupFilter)),
            TestsLine(report.TestValueOf(groupFilter)),
            coverage.HasData ? CoverageLine(coverage) : "");

        Console.WriteLine($"corpus{(groupFilter is null ? "" : $" ({groupFilter})")}: {header.Metrics}");
        Console.WriteLine($"surface: {header.Surface}");
        if (header.Tests.Length > 0) Console.WriteLine(header.Tests);
        if (coverage.HasData) Console.WriteLine($"{header.Coverage} ({report.CoverageFormat})");
        return header;
    }

    private static void WriteBaseline(ScoreReport report, BaselineComparison baseline)
    {
        var s = baseline.Solution;
        var lowConfidence = baseline.BuildStateMismatch ? " lowConfidence=true" : "";
        var trade = s.TradeReason is null ? "" : $" tradeReason={s.TradeReason}";
        Console.WriteLine();
        Console.WriteLine($"vs baseline ({Path.GetFileName(baseline.BaselinePath)}): verdict={s.Verdict} improvement={s.Improvement}{trade}{lowConfidence} " +
                          $"surface {s.BaseSurface}->{s.NowSurface} ({s.SurfaceDelta:+0;-0;0}) implementationShape {s.BaseShape}->{s.NowShape} ({s.ShapeDelta:+0;-0;0})");
        if (report.SuspiciousImprovements.Count == 0) return;

        Console.WriteLine("Suspicious improvements:");
        foreach (var si in report.SuspiciousImprovements)
            Console.WriteLine($"  ! [{si.Kind}] {si.Message}");
    }

    private static void WritePublicWriteSurface(ScoreReport report, string? groupFilter)
    {
        var lines = PublicWriteSurfaceLines(report, groupFilter, markdown: false).ToList();
        if (lines.Count == 0) return;

        Console.WriteLine();
        foreach (var line in lines) Console.WriteLine(line);
    }

    /// <summary>
    /// Rule glossary scoped to whatever the agent is looking at. With --group set, only explain
    /// rules that fired in that section — otherwise the glossary lists rules the agent's report
    /// doesn't actually contain.
    /// </summary>
    private static void WriteGlossary(ScoreReport report, List<GroupScore> orderedGroups, string? groupFilter)
    {
        IReadOnlyDictionary<string, int> effectiveByRule = groupFilter is null
            ? (IReadOnlyDictionary<string, int>)report.ByRule
            : orderedGroups[0].ByRule;
        var firedRulesByScore = effectiveByRule.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).ToList();
        var glossary = SurfaceScoreRuleGlossary.ForFiredRules(firedRulesByScore);
        if (glossary.Count == 0) return;

        Console.WriteLine();
        Console.WriteLine(groupFilter is null ? "Rules:" : $"Rules (scoped to '{groupFilter}'):");
        foreach (var kv in glossary)
            Console.WriteLine($"  {kv.Key,-40} {kv.Value}");
    }

    /// <summary>
    /// Section totals as a one-liner per group, ahead of the detail blocks. With one group the list
    /// is its block heading over again.
    /// </summary>
    private static void WriteGroupTotals(List<GroupScore> orderedGroups)
    {
        if (orderedGroups.Count <= 1) return;

        Console.WriteLine();
        foreach (var g in orderedGroups)
            Console.WriteLine($"  {g.Name,-30} {g.Total,5}  {MetricsSummary(g.Metrics)}");
    }

    private static void WriteGroup(ScoreReport report, GroupScore g, HeaderLines header, int top)
    {
        Console.WriteLine();
        Console.WriteLine(g.ContractsSurfaceTotal != 0
            ? $"{g.Name} ({g.Total}; surface {g.MainSurfaceTotal} main + {g.ContractsSurfaceTotal} contracts)"
            : $"{g.Name} ({g.Total})");
        WriteGroupFigures(report, g, header);

        foreach (var kv in g.ByRule.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal))
            Console.WriteLine($"  {kv.Key,-40} {kv.Value,5}");

        WriteTopEntries(g, top);
    }

    private static void WriteGroupFigures(ScoreReport report, GroupScore g, HeaderLines header)
    {
        // A line identical to the header's says nothing new (one group, or --group).
        if (MetricsLine(g.Metrics) is var metricsLine && metricsLine != header.Metrics) Console.WriteLine($"  {metricsLine}");
        if (SurfaceLine(g.Surface) is var surfaceLine && surfaceLine != header.Surface) Console.WriteLine($"  {surfaceLine}");
        if (TestsLine(report.TestValueOf(g.Name)) is { Length: > 0 } testsLine && testsLine != header.Tests) Console.WriteLine($"  {testsLine}");
        if (g.Coverage.HasData && CoverageLine(g.Coverage) is var coverageLine && coverageLine != header.Coverage) Console.WriteLine($"  {coverageLine}");
        if (report.Tokens?.BySection.GetValueOrDefault(g.Name) is { } tokens) Console.WriteLine($"  {TokensLine(tokens)}");
    }

    private static void WriteTopEntries(GroupScore g, int top)
    {
        var topEntries = g.Entries
            .OrderByDescending(e => e.Points)
            .ThenBy(e => e.Rule, StringComparer.Ordinal)
            .Take(top <= 0 ? int.MaxValue : top)
            .ToList();
        if (topEntries.Count == 0) return;

        Console.WriteLine();
        foreach (var e in topEntries)
        {
            var detail = string.IsNullOrEmpty(e.Detail) ? e.Symbol : e.Detail;
            var mark = e.Multiplied ? " [contracts]" : "";
            Console.WriteLine($"  {e.Points,3} {e.Rule,-35} {detail}{mark}  ({e.File}:{e.Line})");
        }
    }

    /// <summary>Top-symbol combination view — surfaces refactoring targets that span multiple rules.</summary>
    private static void WriteTopSymbols(ScoreReport report, string? groupFilter, int topSymbols)
    {
        var symbolAggs = BuildSymbolAggregates(report, groupFilter, topSymbols);
        if (symbolAggs.Count == 0) return;

        Console.WriteLine();
        Console.WriteLine($"Top {symbolAggs.Count} symbols by total score (across rules):");
        Console.WriteLine();
        foreach (var s in symbolAggs)
        {
            var rules = string.Join(", ", s.ByRule
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => $"{kv.Key}={kv.Value}"));
            Console.WriteLine($"  {s.Total,4} {s.Symbol,-40} {s.File}:{s.Line}");
            Console.WriteLine($"        {rules}");
        }
    }

    /// <summary>The <c>--list-groups</c> listing; markdown prints the same text.</summary>
    internal static void WriteGroupList(ScoreReport report)
    {
        var sections = AllSections(report);
        Console.WriteLine($"Sections ({sections.Count}, one per assembly):");
        foreach (var s in sections)
            Console.WriteLine($"  {s.Name,-30} total={s.Total,5} entries={s.Entries} loc={s.Metrics.LocProd}");

        Console.WriteLine();
        Console.WriteLine($"Discovered groups ({report.Groups.Count}):");
        foreach (var kv in report.Groups
            .OrderByDescending(kv => kv.Value.Total)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal))
        {
            Console.WriteLine($"  {kv.Key,-30} total={kv.Value.Total,5} entries={kv.Value.Entries.Count} loc={kv.Value.Metrics.LocProd}");
        }
    }
}
