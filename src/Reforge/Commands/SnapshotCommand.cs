using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Reforge.Commands;

public static class SnapshotCommand
{
    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption, Option<int?> limitOption)
    {
        var appendOption = new Option<string?>("--append")
        {
            Description = "Append one CSV row to this file (writes header if file doesn't exist). Forces --format csv."
        };

        var byAssemblyOption = new Option<bool>("--by-assembly")
        {
            Description = "One row per section (assembly) plus a solution rollup, with size, complexity, " +
                          "exported/internal x read/write surface counts, tokens, size charges and the test value. CSV unless --format json."
        };

        var coverageOption = new Option<string?>("--coverage")
        {
            Description = "With --by-assembly: a Cobertura or dotCover DetailedXML report whose statement coverage is attributed to each section by assembly."
        };

        var noScoreOption = new Option<bool>("--no-score")
        {
            Description = "With --by-assembly: skip the full surface-score engine and leave score_surface, score_implementation " +
                          "and score_total empty, about half the run time. Every other column is filled either way."
        };

        var countTokensOption = new Option<bool>("--count-tokens")
        {
            Description = "With --by-assembly: count exact tokens for files the cache lacks, as surface-score --count-tokens does. " +
                          "Cached exact counts are used without it; anything uncounted is estimated."
        };

        var tokenCacheOption = new Option<string?>("--token-cache")
        {
            Description = "Token cache file, shared with surface-score (default: $REFORGE_TOKEN_CACHE, else <LocalApplicationData>/reforge/token-cache.txt)."
        };

        var topFilesOption = new Option<int>("--top-files")
        {
            Description = "With --by-assembly --format json: list this many files per row, ranked by reach then fan-out (default 5; 0 skips the file graph).",
            DefaultValueFactory = _ => 5
        };
        topFilesOption.Validators.Add(result =>
        {
            if (result.GetValueOrDefault<int>() < 0)
                result.AddError($"--top-files must be 0 or more, not {result.GetValueOrDefault<int>()}.");
        });

        var allowDegradedOption = new Option<bool>("--allow-degraded")
        {
            Description = "Snapshot even when a project failed to load or the solution did not compile cleanly. Without this, " +
                          "a degraded build prints and appends nothing and exits 2. With it, the rows are written with clean=false and the exit code is 0."
        };

        var command = new Command("snapshot", "One-row macro-scale code health record for time-series charting")
        {
            allowDegradedOption,
            appendOption,
            byAssemblyOption,
            coverageOption,
            noScoreOption,
            countTokensOption,
            tokenCacheOption,
            topFilesOption
        };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var solutionPath = parseResult.GetValue(solutionOption);
            var format = parseResult.GetValue(formatOption);
            var appendPath = parseResult.GetValue(appendOption);
            var byAssembly = parseResult.GetValue(byAssemblyOption);
            var coveragePath = parseResult.GetValue(coverageOption);
            var allowDegraded = parseResult.GetValue(allowDegradedOption);
            var sw = Stopwatch.StartNew();

            // Checked before the workspace opens, so a history file from another schema fails in
            // a second rather than after the whole analysis.
            if (appendPath is not null)
            {
                try { CheckAppendHeader(appendPath, byAssembly ? SectionSnapshotAnalyzer.CsvHeader : CsvHeader); }
                catch (InvalidDataException e)
                {
                    Console.Error.WriteLine($"ERROR: {e.Message}");
                    return 1;
                }
            }

            var (solution, handle) = await WorkspaceHelper.OpenSolutionAsync(solutionPath);
            using (handle)
            {
                // A history row from a tree that did not restore is the worst kind of wrong: every
                // unresolved type drops out of the counts, so a broken era scores better than it is.
                // Inspected before the analysis, so a refused tree skips it.
                var buildHealth = await BuildInspector.InspectAsync(solution, 25, cancellationToken);
                if (buildHealth.Degraded)
                {
                    if (!allowDegraded)
                    {
                        sw.Stop();
                        Telemetry.Log("snapshot",
                            $"refused=degraded-build loadFailures={buildHealth.LoadFailures} errors={buildHealth.CompilationErrorCount} unresolved={buildHealth.UnresolvedReferenceCount}",
                            0, sw.ElapsedMilliseconds);
                        return DegradedBuildGate.Refuse(buildHealth, "snapshot", Console.Error);
                    }
                    DegradedBuildGate.Warn(buildHealth, "snapshot", Console.Error);
                }

                if (byAssembly)
                {
                    var topFiles = parseResult.GetValue(topFilesOption);
                    // Only JSON carries topFiles; CSV rows would build the graph for nothing.
                    if (format != OutputFormat.Json || appendPath is not null) topFiles = 0;
                    using var tokens = TokenSession.Open(parseResult.GetValue(countTokensOption), parseResult.GetValue(tokenCacheOption), Console.Error);
                    var rows = await SectionSnapshotAnalyzer.AnalyzeAsync(solution, coveragePath, cancellationToken,
                        score: !parseResult.GetValue(noScoreOption), tokens: tokens.Measurer, topFiles: topFiles, buildHealth: buildHealth);
                    tokens.Save(Console.Error);
                    if (appendPath is not null)
                    {
                        SectionSnapshotAnalyzer.AppendCsv(rows, appendPath);
                        Console.WriteLine($"appended {rows.Count} rows to {appendPath}");
                    }
                    else if (format == OutputFormat.Json)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(rows, new JsonSerializerOptions
                        {
                            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                            WriteIndented = true
                        }));
                    }
                    else
                    {
                        Console.Write(SectionSnapshotAnalyzer.ToCsv(rows, header: true));
                    }
                    sw.Stop();
                    Telemetry.Log("snapshot", Path.GetFileName(solution.FilePath ?? ""), rows.Count, sw.ElapsedMilliseconds);
                    return 0;
                }

                var (record, _, _) = await SnapshotAnalyzer.AnalyzeAsync(solution, cancellationToken, buildHealth);

                if (appendPath is not null)
                {
                    AppendCsv(record, appendPath);
                    Console.WriteLine($"appended to {appendPath}");
                }
                else if (format == OutputFormat.Json)
                {
                    WriteJson(record);
                }
                else
                {
                    WriteCompact(record);
                }

                sw.Stop();
                Telemetry.Log("snapshot", record.Solution, 1, sw.ElapsedMilliseconds);
                return 0;
            }
        });

        return command;
    }

    private static void WriteCompact(SnapshotRecord r)
    {
        var label = string.IsNullOrEmpty(r.Commit) ? r.Solution : $"{r.Solution} @ {r.Commit}";
        var dateLabel = string.IsNullOrEmpty(r.CommitDate) ? "unknown" : r.CommitDate[..10];
        Console.WriteLine($"reforge snapshot — {label} ({dateLabel})");
        Console.WriteLine($"  build              {(r.Clean ? "clean" : "DEGRADED")}      projects {r.ProjectsLoaded}/{r.ProjectsTotal}   load failures {r.LoadFailures}   compile errors {r.CompileErrors}   unresolved {r.UnresolvedRefs}");
        Console.WriteLine("  size");
        Console.WriteLine($"    loc (prod)       {r.LocProd,10:N0}      files       {r.FilesProd,6:N0}");
        Console.WriteLine($"    loc (tests)      {r.LocTest,10:N0}      files       {r.FilesTest,6:N0}");
        Console.WriteLine($"    classes          {r.Classes,10:N0}      interfaces  {r.Interfaces,6:N0}");
        Console.WriteLine("  structure");
        Console.WriteLine($"    avg reach        {r.AvgReach,10:F1}      p95 {r.P95Reach}   max {r.MaxReach} ({r.MaxReachFile})");
        Console.WriteLine($"    core size        {r.CoreSizePct,10:P1}      {r.CoreFileCount} files in largest SCC");
        Console.WriteLine($"    cycle count      {r.CycleCount,10:N0}      non-trivial SCCs (size >= 2)");
        Console.WriteLine($"    avg fan-out      {r.AvgFanOut,10:F1}      max {r.MaxFanOut} ({r.MaxFanOutFile})");
        Console.WriteLine("  complexity");
        Console.WriteLine($"    avg cyclomatic   {r.AvgCyclomatic,10:F1}      p95 {r.P95Cyclomatic}   max {r.MaxCyclomatic} ({r.MaxCyclomaticMethod})");
        Console.WriteLine($"    avg class loc    {r.AvgClassLoc,10:F0}      p95 {r.P95ClassLoc}  max {r.MaxClassLoc} ({r.MaxClassLocName})");
    }

    private static void WriteJson(SnapshotRecord r)
    {
        var json = JsonSerializer.Serialize(r, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        });
        Console.WriteLine(json);
    }

    internal static readonly string[] CsvHeader =
    [
        "commit_date", "commit", "solution",
        "load_failures", "projects_loaded", "projects_total", "compile_errors", "unresolved_refs", "clean",
        "loc_prod", "loc_test", "files_prod", "files_test",
        "classes", "interfaces",
        "avg_reach", "p95_reach", "max_reach", "max_reach_file",
        "core_size_pct", "core_file_count", "cycle_count",
        "avg_fanout", "max_fanout", "max_fanout_file",
        "avg_cyclomatic", "p95_cyclomatic", "max_cyclomatic", "max_cyclomatic_method",
        "avg_class_loc", "p95_class_loc", "max_class_loc", "max_class_loc_name"
    ];

    /// <summary>
    /// True when <paramref name="path"/> is new or empty, so the header has to be written. A file
    /// whose first line is not <paramref name="header"/> is refused rather than appended to: rows
    /// wider or narrower than the header would mislabel every later column, and the mismatch would
    /// not show until something charted it.
    /// </summary>
    internal static bool CheckAppendHeader(string path, string[] header)
    {
        if (!File.Exists(path) || new FileInfo(path).Length == 0) return true;
        var expected = string.Join(",", header);
        using var reader = new StreamReader(path);
        var first = (reader.ReadLine() ?? "").TrimEnd('\r');
        if (!string.Equals(first, expected, StringComparison.Ordinal))
            throw new InvalidDataException(
                $"{path}: header does not match this version's {header.Length} columns " +
                $"(file has {first.Split(',').Length}); start a new file for this schema rather than mixing row widths.");
        return false;
    }

    internal static void AppendCsv(SnapshotRecord r, string path)
    {
        bool writeHeader = CheckAppendHeader(path, CsvHeader);
        var sb = new StringBuilder();
        if (writeHeader) sb.AppendLine(string.Join(",", CsvHeader));

        var row = new[]
        {
            r.CommitDate,
            r.Commit,
            CsvEscape(r.Solution),
            r.LoadFailures.ToString(CultureInfo.InvariantCulture),
            r.ProjectsLoaded.ToString(CultureInfo.InvariantCulture),
            r.ProjectsTotal.ToString(CultureInfo.InvariantCulture),
            r.CompileErrors.ToString(CultureInfo.InvariantCulture),
            r.UnresolvedRefs.ToString(CultureInfo.InvariantCulture),
            r.Clean ? "true" : "false",
            r.LocProd.ToString(CultureInfo.InvariantCulture),
            r.LocTest.ToString(CultureInfo.InvariantCulture),
            r.FilesProd.ToString(CultureInfo.InvariantCulture),
            r.FilesTest.ToString(CultureInfo.InvariantCulture),
            r.Classes.ToString(CultureInfo.InvariantCulture),
            r.Interfaces.ToString(CultureInfo.InvariantCulture),
            r.AvgReach.ToString("F3", CultureInfo.InvariantCulture),
            r.P95Reach.ToString(CultureInfo.InvariantCulture),
            r.MaxReach.ToString(CultureInfo.InvariantCulture),
            CsvEscape(r.MaxReachFile),
            r.CoreSizePct.ToString("F6", CultureInfo.InvariantCulture),
            r.CoreFileCount.ToString(CultureInfo.InvariantCulture),
            r.CycleCount.ToString(CultureInfo.InvariantCulture),
            r.AvgFanOut.ToString("F3", CultureInfo.InvariantCulture),
            r.MaxFanOut.ToString(CultureInfo.InvariantCulture),
            CsvEscape(r.MaxFanOutFile),
            r.AvgCyclomatic.ToString("F3", CultureInfo.InvariantCulture),
            r.P95Cyclomatic.ToString(CultureInfo.InvariantCulture),
            r.MaxCyclomatic.ToString(CultureInfo.InvariantCulture),
            CsvEscape(r.MaxCyclomaticMethod),
            r.AvgClassLoc.ToString("F1", CultureInfo.InvariantCulture),
            r.P95ClassLoc.ToString(CultureInfo.InvariantCulture),
            r.MaxClassLoc.ToString(CultureInfo.InvariantCulture),
            CsvEscape(r.MaxClassLocName)
        };
        sb.AppendLine(string.Join(",", row));
        File.AppendAllText(path, sb.ToString());
    }

    internal static string CsvEscape(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }
}
