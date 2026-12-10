namespace Reforge.Commands;

/// <summary>
/// What the <c>surface-score</c> output formats share: which groups and figures are in scope,
/// their order, and the one-line renderings the compact and markdown reports both print.
/// </summary>
internal static class SurfaceScoreView
{
    // ----------------------- Symbol aggregation -----------------------

    internal sealed record SymbolAggregate(string Symbol, string File, int Line, int Total, Dictionary<string, int> ByRule);

    /// <summary>
    /// Aggregates every score entry by symbol so an agent can see which refactoring targets
    /// carry combined value across multiple rules. A class hit by `writeCapableInterfaceUsedReadOnly`,
    /// `crossSectionRepository`, and `booleanParameter` is one fix worth ~40 points,
    /// but those entries sit in three different per-rule buckets in the grouped view. This sums them.
    /// File/line snap to the first entry's location for the symbol (close enough to navigate;
    /// individual rule entries still carry their own precise locations).
    /// </summary>
    internal static List<SymbolAggregate> BuildSymbolAggregates(ScoreReport report, string? groupFilter, int max)
    {
        var byKey = new Dictionary<string, (string Symbol, string File, int Line, int Total, Dictionary<string, int> ByRule)>(StringComparer.Ordinal);

        foreach (var g in report.Groups.Values)
        {
            if (groupFilter is not null && !g.Name.Equals(groupFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (var e in g.Entries)
            {
                // Key on symbol + file so two distinct classes with the same simple name don't merge.
                var key = $"{e.Symbol}|{e.File}";
                if (!byKey.TryGetValue(key, out var existing))
                {
                    existing = (e.Symbol, e.File, e.Line, 0, new Dictionary<string, int>(StringComparer.Ordinal));
                    byKey[key] = existing;
                }
                existing.Total += e.Points;
                existing.ByRule[e.Rule] = existing.ByRule.GetValueOrDefault(e.Rule) + e.Points;
                byKey[key] = existing;
            }
        }

        return byKey.Values
            // Sort by absolute total descending so positives and credits both surface. A symbol
            // sitting at -15 (heavy canonical-DTO adoption) is just as informative as +33.
            .OrderByDescending(v => Math.Abs(v.Total))
            .ThenBy(v => v.Symbol, StringComparer.Ordinal)
            .Take(max <= 0 ? int.MaxValue : max)
            .Select(v => new SymbolAggregate(v.Symbol, v.File, v.Line, v.Total, v.ByRule))
            .ToList();
    }

    /// <summary>
    /// The captured workspace compile errors, one per line, in the spec format
    /// <c>  CSxxxx  &lt;path&gt;:&lt;line&gt;  &lt;message&gt;  (&lt;project&gt;)</c>, with a
    /// <c>(+N more)</c> footer when the cap truncated. Empty when the build is clean —
    /// so clean builds get no new output. Shared by the compact and markdown writers.
    /// </summary>
    internal static IEnumerable<string> BuildDiagnosticLines(BuildHealth bh)
    {
        if (!bh.Degraded || bh.Diagnostics.Count == 0) yield break;
        foreach (var d in bh.Diagnostics)
            yield return $"  {d.Id}  {d.File}:{d.Line}  {d.Message}  ({d.Project})";
        if (bh.DiagnosticsTruncated > 0)
            yield return $"  (+{bh.DiagnosticsTruncated} more)";
    }

    // ----------------------- Public write surface (reported, never scored) -----------------------

    /// <summary>
    /// Publishing sections out of all sections. Keyed off <see cref="AllSections"/>, not the scored
    /// groups: a section whose published interface charges nothing has no group at all, and that is
    /// the case most worth seeing.
    /// </summary>
    internal static (int Sections, string[] Publishing, int Interfaces) PublicWriteSurface(
        ScoreReport report, string? groupFilter)
    {
        var sections = groupFilter is null
            ? AllSections(report).Select(s => s.Name).ToList()
            : new List<string> { groupFilter };

        var publishing = sections
            .Where(s => report.PublicWriteSurface.TryGetValue(s, out var p) && p.Count > 0)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        return (sections.Count, publishing, publishing.Sum(s => report.PublicWriteSurface[s].Count));
    }

    internal static string[] Published(ScoreReport report, string section) =>
        report.PublicWriteSurface.TryGetValue(section, out var published)
            ? published.OrderBy(n => n, StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();

    /// <summary>
    /// The block for the two text formats. The summary line is emitted even at zero — a reader who
    /// sees nothing cannot tell a measured zero from a report that predates the metric.
    /// </summary>
    internal static IEnumerable<string> PublicWriteSurfaceLines(ScoreReport report, string? groupFilter, bool markdown)
    {
        var (sections, publishing, interfaces) = PublicWriteSurface(report, groupFilter);

        yield return markdown
            ? $"## publicWriteSurface — {publishing.Length} of {sections} sections publish write capability ({interfaces} interfaces, reported and unscored)"
            : $"publicWriteSurface (reported, unscored): {publishing.Length}/{sections} sections, {interfaces} interfaces";
        foreach (var section in publishing)
            yield return markdown
                ? $"- `{section}`: {string.Join(", ", Published(report, section).Select(n => $"`{n}`"))}"
                : $"  {section}: {string.Join(", ", Published(report, section))}";
    }

    // ----------------------- Metrics -----------------------

    /// <summary>
    /// The corpus the reader is actually looking at: the solution's, or — when <c>--group</c> is
    /// set — that one section's. Mirrors how <c>byRule</c> and the rule glossary scope, for the
    /// same reason: a report filtered to one section that quotes solution-wide numbers beside it
    /// invites reading them as the section's.
    /// </summary>
    internal static SectionMetrics ScopedMetrics(ScoreReport report, List<GroupScore> filteredGroups, string? groupFilter)
    {
        if (groupFilter is null) return report.Metrics;
        // A section can exist with no scored entries and so no group; its metrics are still known.
        if (report.MetricsBySection.TryGetValue(groupFilter, out var m)) return m;
        return filteredGroups.Count > 0 ? filteredGroups[0].Metrics : SectionMetrics.Empty;
    }

    /// <summary>
    /// One-line size/complexity summary for the compact and markdown reports. Cognitive is the
    /// figure carried inline because it is the metric the implementation-shape axis actually
    /// scores; cyclomatic is in the JSON for continuity with the <c>snapshot</c> history series.
    /// </summary>
    internal static string MetricsLine(SectionMetrics m) =>
        $"loc={m.LocProd} files={m.Files} classes={m.Classes} interfaces={m.Interfaces} " +
        $"methods={m.Methods} cognitive avg={m.Cognitive.Avg} p95={m.Cognitive.P95} max={m.Cognitive.Max}" +
        (string.IsNullOrEmpty(m.Cognitive.MaxMethod) ? "" : $" ({m.Cognitive.MaxMethod})") +
        $" maxClassLoc={m.MaxClassLoc}" +
        (string.IsNullOrEmpty(m.MaxClassLocName) ? "" : $" ({m.MaxClassLocName})");

    internal static SurfaceCensus ScopedSurface(ScoreReport report, List<GroupScore> filteredGroups, string? groupFilter)
    {
        if (groupFilter is null) return report.Surface;
        if (report.SurfaceBySection.TryGetValue(groupFilter, out var s)) return s;
        return filteredGroups.Count > 0 ? filteredGroups[0].Surface : SurfaceCensus.Empty;
    }

    /// <summary>One-line census for the compact and markdown reports.</summary>
    internal static string SurfaceLine(SurfaceCensus s) =>
        $"exported: types={s.ExportedTypes} read={s.ExportedReadMethods} write={s.ExportedWriteMethods}" +
        UnusedExternally(s) +
        $" | internal: types={s.InternalTypes} read={s.InternalReadMethods} write={s.InternalWriteMethods}";

    /// <summary>
    /// The exported types and methods no other assembly names. When every one of them is unused
    /// externally (always so in a one-assembly solution) the three counts only repeat the exported
    /// ones, so they collapse to <c>all</c>; nothing exported prints nothing.
    /// </summary>
    private static string UnusedExternally(SurfaceCensus s)
    {
        if (s.ExportedTypes == 0 && s.ExportedMethods == 0) return "";
        if (s.ExportedTypesUnusedExternally == s.ExportedTypes
            && s.ExportedMethodsUnusedExternally == s.ExportedMethods
            && s.ExportedWriteMethodsUnusedExternally == s.ExportedWriteMethods)
            return " unused-externally=all";
        return $" unused-externally types={s.ExportedTypesUnusedExternally} methods={s.ExportedMethodsUnusedExternally}" +
               $" write={s.ExportedWriteMethodsUnusedExternally}";
    }

    internal static SectionCoverage ScopedCoverage(ScoreReport report, List<GroupScore> filteredGroups, string? groupFilter)
    {
        if (groupFilter is null) return report.Coverage;
        if (report.CoverageBySection.TryGetValue(groupFilter, out var c)) return c;
        return filteredGroups.Count > 0 ? filteredGroups[0].Coverage : SectionCoverage.Empty;
    }

    internal static string CoverageLine(SectionCoverage c) =>
        $"coverage: {c.Percent}% ({c.Covered}/{c.Total} statements)";

    /// <summary>"~" marks an estimate, "near-threshold" an estimate within 5% of a threshold.</summary>
    internal static string TokensLine(SectionTokens t) =>
        $"tokens: {t.Total} in {t.Files} files, tests {t.Tests} in {t.TestFiles}; largest " +
        string.Join(", ", t.Classes.Take(3).Select(c => $"{c.Name} {c.Tokens}"));

    /// <summary>One-line test value, or empty when the scope has neither tests nor a test score.</summary>
    internal static string TestsLine(TestValue v) =>
        v.Mass.Files == 0 && v.Score == 0 ? "" :
            $"tests: score={v.Score} loc={v.Mass.Loc} files={v.Mass.Files} projects={v.Mass.Projects} methods={v.Mass.Methods}" +
            $" ({v.Mass.LocVsProdPercent}% of prod loc" +
            (v.MethodsPerClass is { } perClass ? $", {perClass:0.##} per prod class" : "") +
            (v.TokenRatio is { } ratio ? $", {ratio:0.##}x prod tokens" : "") + ")";

    /// <summary>Terser form for the per-section summary list, where one line per section is the budget.</summary>
    internal static string MetricsSummary(SectionMetrics m) =>
        $"loc={m.LocProd} cogP95={m.Cognitive.P95} cogMax={m.Cognitive.Max}";

    // ----------------------- --list-groups -----------------------

    /// <summary>
    /// Every section of the solution with its score and size, including sections that scored
    /// nothing. A section whose types are all unscored (pure DTOs that fail the data-carrier
    /// check, say) has metrics but no <see cref="GroupScore"/> — listing only the scored groups
    /// would drop it, and it is exactly the section a size-ranked listing needs to show.
    /// </summary>
    internal static List<(string Name, int Total, int Entries, SectionMetrics Metrics)> AllSections(ScoreReport report)
    {
        var names = new HashSet<string>(report.ConfiguredSections, StringComparer.OrdinalIgnoreCase);
        foreach (var name in report.Groups.Keys) names.Add(name);

        return names
            .Select(name =>
            {
                var total = report.Groups.TryGetValue(name, out var g) ? g.Total : 0;
                var entries = g?.Entries.Count ?? 0;
                var metrics = report.MetricsBySection.TryGetValue(name, out var m) ? m : SectionMetrics.Empty;
                return (Name: name, Total: total, Entries: entries, Metrics: metrics);
            })
            .OrderByDescending(s => s.Total)
            .ThenBy(s => s.Name, StringComparer.Ordinal)
            .ToList();
    }

    internal static List<GroupScore> FilterAndOrderGroups(ScoreReport report, string? groupFilter) =>
        report.Groups.Values
            .Where(g => groupFilter is null || g.Name.Equals(groupFilter, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(g => g.Total)
            .ThenBy(g => g.Name, StringComparer.Ordinal)
            .ToList();
}
