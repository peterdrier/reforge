using System.Globalization;
using System.Net;
using System.Text;

namespace Reforge;

/// <summary>
/// The <c>history --html</c> report: one self-contained HTML file (inline CSS, inline SVG, a few
/// lines of inline script for table sorting, nothing fetched) charting a history CSV.
/// </summary>
internal static class HistoryReportHtml
{
    /// <summary>The columns the report reads off one history row.</summary>
    internal sealed record Row(DateTimeOffset Date, string Commit, string Section, bool Clean,
        int? Total, int? Surface, int? Implementation, int LocProd, double CognitiveAvg, int ExportedWrites, double? TestRatio,
        string Policy = "");

    internal sealed record Skip(string Date, string Commit, string Step, string ExitCode, string Reason);

    private const int SectionSeries = 8;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Reads <paramref name="csvPath"/> and its skipped log and writes the report.</summary>
    public static void Write(string csvPath, string htmlPath)
    {
        var (header, rows) = HistoryCsv.Read(csvPath);
        var (skipHeader, skipRows) = HistoryCsv.Read(HistoryPaths.For(csvPath).Skipped);
        var dir = Path.GetDirectoryName(Path.GetFullPath(htmlPath));
        if (dir is not null) Directory.CreateDirectory(dir);
        File.WriteAllText(htmlPath, Render(ParseRows(header, rows), ParseSkips(skipHeader, skipRows), Path.GetFileName(csvPath)));
    }

    internal static List<Row> ParseRows(string[] header, IEnumerable<string[]> rows)
    {
        int Col(string name) => Array.IndexOf(header, name);
        int version = Col("reforge_version"), config = Col("config_hash");
        int date = Col("commit_date"), commit = Col("commit"), section = Col("section"), clean = Col("clean"),
            total = Col("score_total"), surface = Col("score_surface"), impl = Col("score_implementation"),
            loc = Col("loc_prod"), cog = Col("cognitive_avg"), writes = Col("exported_write_methods"), ratio = Col("test_token_ratio");
        if (date < 0 || commit < 0 || section < 0) return [];

        string Cell(string[] r, int i) => i >= 0 && i < r.Length ? r[i] : "";
        int? Int(string[] r, int i) => int.TryParse(Cell(r, i), NumberStyles.Integer, Inv, out var v) ? v : null;
        double? Dbl(string[] r, int i) => double.TryParse(Cell(r, i), NumberStyles.Float, Inv, out var v) ? v : null;

        var list = new List<Row>();
        foreach (var r in rows)
        {
            if (!DateTimeOffset.TryParse(Cell(r, date), Inv, DateTimeStyles.None, out var when)) continue;
            list.Add(new Row(when, Cell(r, commit), Cell(r, section), Cell(r, clean) == "true",
                Int(r, total), Int(r, surface), Int(r, impl), Int(r, loc) ?? 0, Dbl(r, cog) ?? 0, Int(r, writes) ?? 0, Dbl(r, ratio),
                Cell(r, version) + "/" + Cell(r, config)));
        }
        return list;
    }

    internal static List<Skip> ParseSkips(string[] header, IEnumerable<string[]> rows)
    {
        int Col(string name) => Array.IndexOf(header, name);
        int date = Col("date"), commit = Col("commit"), step = Col("step"), exit = Col("exit_code"), reason = Col("reason");
        if (commit < 0) return [];
        string Cell(string[] r, int i) => i >= 0 && i < r.Length ? r[i] : "";
        return rows.Select(r => new Skip(Cell(r, date), Cell(r, commit), Cell(r, step), Cell(r, exit), Cell(r, reason))).ToList();
    }

    public static string Render(IReadOnlyList<Row> rows, IReadOnlyList<Skip> skips, string title)
    {
        var commits = rows.GroupBy(r => r.Commit, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Commit: g.Key, Date: g.Max(r => r.Date), Rows: g.ToList()))
            .OrderBy(c => c.Date).ToList();
        var solution = commits.Select(c => c.Rows.FirstOrDefault(r => r.Section == SectionSnapshotAnalyzer.SolutionRow)).OfType<Row>().ToList();
        var recorded = commits.Select(c => c.Commit).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A commit retried and recorded later is not skipped; one skipped twice is listed once.
        var skipped = skips.Where(s => !recorded.Contains(s.Commit))
            .GroupBy(s => s.Commit, StringComparer.OrdinalIgnoreCase).Select(g => g.Last())
            .OrderBy(s => s.Date, StringComparer.Ordinal).ToList();
        var scored = solution.Where(r => r.Total is not null).ToList();
        // A joined line across a pricing change would attribute it to source edits.
        // Keep the entire CSV, but compare only the latest uninterrupted policy.
        var latestPolicy = scored.LastOrDefault()?.Policy;
        int changed = scored.FindLastIndex(r => r.Policy != latestPolicy) + 1;
        if (changed > 0) scored.RemoveRange(0, changed);
        var comparable = scored.Select(r => r.Commit).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var sb = new StringBuilder();
        sb.Append("<!doctype html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n")
          .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n")
          .Append("<title>Reforge history</title>\n<style>").Append(Css).Append("</style>\n</head>\n<body>\n<main>\n")
          .Append("<header><h1>Reforge history</h1><p class=\"sub\">").Append(H(title));
        if (commits.Count > 0)
            sb.Append(" &middot; ").Append(commits.Count).Append(commits.Count == 1 ? " commit" : " commits")
              .Append(", ").Append(Day(commits[0].Date)).Append(" to ").Append(Day(commits[^1].Date));
        sb.Append("</p></header>\n");
        if (changed > 0)
            sb.Append("<p>Scoring policy changed. Score trends start at <code>")
              .Append(H(Short(scored[0].Commit))).Append("</code> under the latest Reforge version and configuration.</p>\n");

        // ---- KPI cards ----
        var first = scored.Count >= 2 ? scored[0] : null;
        var last = scored.LastOrDefault();
        sb.Append("<section class=\"kpis\">\n");
        Kpi(sb, "Total score", last?.Total, Delta(first?.Total, last?.Total));
        Kpi(sb, "Surface", last?.Surface, Delta(first?.Surface, last?.Surface));
        Kpi(sb, "Implementation shape", last?.Implementation, Delta(first?.Implementation, last?.Implementation));
        Kpi(sb, "Clean commits", commits.Count(c => c.Rows.All(r => r.Clean)), null);
        Kpi(sb, "Skipped commits", skipped.Count, null);
        sb.Append("</section>\n");

        if (commits.Count == 0)
        {
            sb.Append("<p class=\"empty\">No rows recorded yet.</p>\n");
        }
        else
        {
            // ---- Solution chart ----
            sb.Append("<section><h2>Solution score over time</h2>\n");
            if (scored.Count == 0)
                sb.Append("<p class=\"empty\">No scores in this history (recorded with --no-score).</p>\n");
            else
            {
                var series = new List<Series>
                {
                    new("Total", 1, scored.Select(r => Pt(r, r.Total!.Value, "total")).ToList()),
                    new("Surface", 2, scored.Where(r => r.Surface is not null).Select(r => Pt(r, r.Surface!.Value, "surface")).ToList()),
                    new("Implementation shape", 3, scored.Where(r => r.Implementation is not null).Select(r => Pt(r, r.Implementation!.Value, "implementation shape")).ToList())
                };
                Legend(sb, series);
                sb.Append(LineChart(series, "Solution total, surface and implementation-shape score by commit date"));
            }
            sb.Append("</section>\n");

            // ---- Section chart + table ----
            var latest = commits[^1].Rows.Where(r => r.Section != SectionSnapshotAnalyzer.SolutionRow).ToList();
            bool byScore = latest.Any(r => r.Total is not null);
            int Metric(Row r) => byScore ? r.Total ?? 0 : r.LocProd;
            var top = latest.OrderByDescending(Metric).ThenBy(r => r.Section, StringComparer.Ordinal).Take(SectionSeries).ToList();
            sb.Append("<section><h2>").Append(top.Count == 1 ? "Top section" : $"Top {top.Count} sections")
              .Append(" by latest ").Append(byScore ? "score" : "prod LOC").Append("</h2>\n");
            if (top.Count > 0)
            {
                var sectionSeries = top.Select((t, i) => new Series(t.Section, i + 1,
                    commits.SelectMany(c => c.Rows.Where(r => r.Section == t.Section))
                        .Where(r => !byScore || (r.Total is not null && comparable.Contains(r.Commit)))
                        .Select(r => Pt(r, Metric(r), byScore ? "score" : "prod LOC")).ToList())).ToList();
                Legend(sb, sectionSeries);
                sb.Append(LineChart(sectionSeries, "Per-section " + (byScore ? "score" : "prod LOC") + " by commit date"));
            }
            SectionTable(sb, latest, commits.Where(c => comparable.Contains(c.Commit)).SelectMany(c => c.Rows).ToList());
            sb.Append("</section>\n");
        }

        // ---- Skipped ----
        if (skipped.Count > 0)
        {
            sb.Append("<section><h2>Skipped commits</h2>\n<div class=\"scroll\"><table class=\"sortable\"><thead><tr>")
              .Append("<th>Date</th><th>Commit</th><th>Step</th><th class=\"num\">Exit</th><th>Reason</th></tr></thead><tbody>\n");
            foreach (var s in skipped)
                sb.Append("<tr><td>").Append(H(s.Date)).Append("</td><td><code>").Append(H(Short(s.Commit))).Append("</code></td><td>")
                  .Append(H(s.Step)).Append("</td><td class=\"num\">").Append(H(s.ExitCode)).Append("</td><td>").Append(H(s.Reason)).Append("</td></tr>\n");
            sb.Append("</tbody></table></div></section>\n");
        }

        sb.Append("<footer>Generated by reforge history. Hover a point for its commit and value; click a column header to sort.</footer>\n")
          .Append("</main>\n<script>").Append(SortScript).Append("</script>\n</body>\n</html>\n");
        return sb.ToString();
    }

    private static void SectionTable(StringBuilder sb, List<Row> latest, List<Row> all)
    {
        sb.Append("<div class=\"scroll\"><table class=\"sortable\"><thead><tr><th>Section</th><th class=\"num\">Score</th>")
          .Append("<th class=\"num\">&Delta; vs start</th><th class=\"num\">Prod LOC</th><th class=\"num\">Avg cognitive</th>")
          .Append("<th class=\"num\">Exported writes</th><th class=\"num\">Test ratio</th></tr></thead><tbody>\n");
        foreach (var r in latest.OrderByDescending(r => r.Total ?? int.MinValue).ThenBy(r => r.Section, StringComparer.Ordinal))
        {
            var start = all.Where(x => x.Section == r.Section && x.Total is not null).OrderBy(x => x.Date).FirstOrDefault();
            var delta = start?.Commit == r.Commit ? null : Delta(start?.Total, r.Total);
            sb.Append("<tr><td>").Append(H(r.Section)).Append("</td>")
              .Append(NumCell(r.Total, r.Total?.ToString("N0", Inv)))
              .Append(NumCell(delta, delta is null ? null : Signed(delta.Value)))
              .Append(NumCell(r.LocProd, r.LocProd.ToString("N0", Inv)))
              .Append(NumCell(r.CognitiveAvg, r.CognitiveAvg.ToString("F2", Inv)))
              .Append(NumCell(r.ExportedWrites, r.ExportedWrites.ToString("N0", Inv)))
              .Append(NumCell(r.TestRatio, r.TestRatio?.ToString("F2", Inv)))
              .Append("</tr>\n");
        }
        sb.Append("</tbody></table></div>\n");
    }

    private static string NumCell(double? sortValue, string? text) =>
        $"<td class=\"num\" data-v=\"{(sortValue?.ToString("R", Inv) ?? "")}\">{H(text ?? "—")}</td>";

    private static void Kpi(StringBuilder sb, string label, int? value, int? delta)
    {
        sb.Append("<div class=\"kpi\"><div class=\"label\">").Append(H(label)).Append("</div><div class=\"value\">")
          .Append(value?.ToString("N0", Inv) ?? "—").Append("</div>");
        if (delta is { } d)
            sb.Append("<div class=\"delta ").Append(d > 0 ? "up" : d < 0 ? "down" : "flat").Append("\">")
              .Append(H(Signed(d))).Append(" since first sample</div>");
        sb.Append("</div>\n");
    }

    private static void Legend(StringBuilder sb, IReadOnlyList<Series> series)
    {
        if (series.Count < 2) return;
        sb.Append("<ul class=\"legend\">");
        foreach (var s in series)
            sb.Append("<li><span class=\"swatch\" style=\"background:var(--s").Append(s.Slot).Append(")\"></span>").Append(H(s.Name)).Append("</li>");
        sb.Append("</ul>\n");
    }

    // ---------------- SVG line chart ----------------

    private sealed record Point(DateTimeOffset Date, double Value, string Tip);
    private sealed record Series(string Name, int Slot, IReadOnlyList<Point> Points);

    private static Point Pt(Row r, int value, string what) =>
        new(r.Date, value, $"{Day(r.Date)} {Short(r.Commit)}\n{r.Section}: {what} {value.ToString("N0", Inv)}");

    private const double W = 960, Ht = 300, L = 64, R = 24, T = 12, B = 36;

    private static string LineChart(IReadOnlyList<Series> series, string label)
    {
        var points = series.SelectMany(s => s.Points).ToList();
        if (points.Count == 0) return "";
        var minX = points.Min(p => p.Date);
        var maxX = points.Max(p => p.Date);
        var span = (maxX - minX).TotalDays;
        var (yMax, step) = NiceScale(points.Max(p => p.Value));

        double X(DateTimeOffset d) => span <= 0 ? L + (W - L - R) / 2 : L + (d - minX).TotalDays / span * (W - L - R);
        double Y(double v) => T + (1 - v / yMax) * (Ht - T - B);
        string F(double v) => v.ToString("0.#", Inv);

        var sb = new StringBuilder();
        sb.Append("<svg class=\"chart\" viewBox=\"0 0 ").Append(F(W)).Append(' ').Append(F(Ht))
          .Append("\" role=\"img\" aria-label=\"").Append(H(label)).Append("\">\n");

        // Grid and y axis.
        for (double v = 0; v <= yMax + step / 2; v += step)
            sb.Append("<line class=\"grid\" x1=\"").Append(F(L)).Append("\" x2=\"").Append(F(W - R)).Append("\" y1=\"").Append(F(Y(v)))
              .Append("\" y2=\"").Append(F(Y(v))).Append("\"/><text class=\"axis\" x=\"").Append(F(L - 8)).Append("\" y=\"").Append(F(Y(v) + 4))
              .Append("\" text-anchor=\"end\">").Append(v.ToString("N0", Inv)).Append("</text>\n");

        // X axis: up to six evenly spaced dates.
        var ticks = span <= 0 ? new[] { minX } : Enumerable.Range(0, 6).Select(i => minX.AddDays(span * i / 5)).ToArray();
        var fmt = span > 120 ? "MMM yyyy" : "MMM d";
        foreach (var t in ticks)
            sb.Append("<text class=\"axis\" x=\"").Append(F(X(t))).Append("\" y=\"").Append(F(Ht - 12)).Append("\" text-anchor=\"middle\">")
              .Append(H(t.ToString(fmt, Inv))).Append("</text>\n");

        foreach (var s in series)
        {
            var color = $"var(--s{s.Slot})";
            var ordered = s.Points.OrderBy(p => p.Date).ToList();
            if (ordered.Count > 1)
                sb.Append("<polyline fill=\"none\" stroke=\"").Append(color).Append("\" stroke-width=\"2\" stroke-linejoin=\"round\" stroke-linecap=\"round\" points=\"")
                  .Append(string.Join(" ", ordered.Select(p => $"{F(X(p.Date))},{F(Y(p.Value))}"))).Append("\"/>\n");
            foreach (var p in ordered)
                sb.Append("<g class=\"pt\"><circle cx=\"").Append(F(X(p.Date))).Append("\" cy=\"").Append(F(Y(p.Value)))
                  .Append("\" r=\"10\" fill=\"transparent\"/><circle cx=\"").Append(F(X(p.Date))).Append("\" cy=\"").Append(F(Y(p.Value)))
                  .Append("\" r=\"4\" fill=\"").Append(color).Append("\" stroke=\"var(--surface)\" stroke-width=\"2\"/><title>")
                  .Append(H(p.Tip)).Append("</title></g>\n");
        }
        sb.Append("</svg>\n");
        return sb.ToString();
    }

    /// <summary>An axis top and gridline step from 1, 2 or 5 times a power of ten, about four steps.</summary>
    private static (double Max, double Step) NiceScale(double max)
    {
        if (max <= 0) return (1, 1);
        var raw = max / 4;
        var mag = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var step = new[] { 1, 2, 5, 10 }.Select(m => m * mag).First(s => s >= raw);
        step = Math.Max(1, step);
        return (Math.Ceiling(max / step) * step, step);
    }

    // ---------------- Formatting ----------------

    private static int? Delta(int? from, int? to) => from is null || to is null ? null : to - from;
    private static string Signed(int d) => d > 0 ? "+" + d.ToString("N0", Inv) : d < 0 ? "−" + (-d).ToString("N0", Inv) : "0";
    private static string Day(DateTimeOffset d) => d.ToString("yyyy-MM-dd", Inv);
    private static string Short(string sha) => sha.Length > 10 ? sha[..10] : sha;
    private static string H(string s) => WebUtility.HtmlEncode(s);

    private const string SortScript = """
        document.querySelectorAll('table.sortable th').forEach(function (th, i) {
          th.addEventListener('click', function () {
            var table = th.closest('table'), body = table.tBodies[0], asc = th.dataset.dir !== 'asc';
            table.querySelectorAll('th').forEach(function (h) { delete h.dataset.dir; });
            th.dataset.dir = asc ? 'asc' : 'desc';
            Array.from(body.rows).sort(function (x, y) {
              var a = x.cells[i].dataset.v, b = y.cells[i].dataset.v, r;
              if (a !== undefined && b !== undefined && a !== '' && b !== '') r = parseFloat(a) - parseFloat(b);
              else r = x.cells[i].textContent.localeCompare(y.cells[i].textContent);
              return asc ? r : -r;
            }).forEach(function (row) { body.appendChild(row); });
          });
        });
        """;

    private const string Css = """

        :root {
          color-scheme: light;
          --surface: #ffffff; --panel: #f6f6f4; --border: #e3e3df;
          --text: #191919; --muted: #666666; --grid: #ececea;
          --up: #b42318; --down: #027a48;
          --s1: #257de0; --s2: #f47230; --s3: #00b894; --s4: #f2a600;
          --s5: #ee7fac; --s6: #008a17; --s7: #6a4ce2; --s8: #ec4647;
        }
        @media (prefers-color-scheme: dark) {
          :root:not([data-theme="light"]) {
            color-scheme: dark;
            --surface: #191919; --panel: #222221; --border: #383838;
            --text: #efefef; --muted: #9c9c9c; --grid: #2c2c2b;
            --up: #f97066; --down: #47cd89;
            --s1: #338ced; --s2: #e76624; --s3: #00a888; --s4: #d28e05;
            --s5: #e24d8b; --s6: #0aac23; --s7: #9887ef; --s8: #eb6263;
          }
        }
        :root[data-theme="dark"] {
          color-scheme: dark;
          --surface: #191919; --panel: #222221; --border: #383838;
          --text: #efefef; --muted: #9c9c9c; --grid: #2c2c2b;
          --up: #f97066; --down: #47cd89;
          --s1: #338ced; --s2: #e76624; --s3: #00a888; --s4: #d28e05;
          --s5: #e24d8b; --s6: #0aac23; --s7: #9887ef; --s8: #eb6263;
        }
        * { box-sizing: border-box; }
        body { margin: 0; background: var(--surface); color: var(--text);
               font: 14px/1.5 system-ui, -apple-system, "Segoe UI", Roboto, sans-serif; }
        main { max-width: 1040px; margin: 0 auto; padding: 24px 16px 48px; }
        h1 { font-size: 22px; margin: 0; }
        h2 { font-size: 16px; margin: 32px 0 8px; }
        .sub { color: var(--muted); margin: 4px 0 0; }
        .kpis { display: grid; grid-template-columns: repeat(auto-fit, minmax(160px, 1fr)); gap: 12px; margin-top: 20px; }
        .kpi { background: var(--panel); border: 1px solid var(--border); border-radius: 8px; padding: 12px 14px; }
        .kpi .label { color: var(--muted); font-size: 12px; }
        .kpi .value { font-size: 24px; font-weight: 600; font-variant-numeric: tabular-nums; }
        .kpi .delta { font-size: 12px; }
        .delta.up { color: var(--up); } .delta.down { color: var(--down); } .delta.flat { color: var(--muted); }
        .legend { list-style: none; display: flex; flex-wrap: wrap; gap: 6px 16px; padding: 0; margin: 0 0 4px; color: var(--muted); font-size: 12px; }
        .swatch { display: inline-block; width: 10px; height: 10px; border-radius: 2px; margin-right: 6px; vertical-align: -1px; }
        .chart { width: 100%; height: auto; display: block; }
        .chart .grid { stroke: var(--grid); stroke-width: 1; }
        .chart .axis { fill: var(--muted); font-size: 11px; }
        .chart .pt:hover circle:last-of-type { r: 6; }
        .scroll { overflow-x: auto; }
        table { border-collapse: collapse; width: 100%; margin-top: 12px; font-variant-numeric: tabular-nums; }
        th, td { padding: 6px 10px; border-bottom: 1px solid var(--border); text-align: left; white-space: nowrap; }
        td:last-child { white-space: normal; }
        th { color: var(--muted); font-weight: 600; font-size: 12px; cursor: pointer; user-select: none; }
        th[data-dir="asc"]::after { content: " \25B2"; } th[data-dir="desc"]::after { content: " \25BC"; }
        .num { text-align: right; }
        code { font-size: 12px; }
        .empty { color: var(--muted); }
        footer { color: var(--muted); font-size: 12px; margin-top: 32px; }

        """;
}
