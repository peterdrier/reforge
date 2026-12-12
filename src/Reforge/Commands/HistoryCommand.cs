using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Reforge.Commands;

/// <summary>
/// <c>history</c> — a snapshot per sampled commit into a resumable CSV, an optional HTML trend
/// report, and <c>--blame</c>, which names the commits in a range that raised the score.
/// </summary>
public static class HistoryCommand
{
    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption, Option<int?> limitOption)
    {
        var repoOption = new Option<string?>("--repo")
        {
            Description = "Repository to sample (default: the git root of --solution, else of the current directory). Only read: every checkout is a temporary worktree."
        };
        var outputOption = new Option<string?>("--output")
        {
            Description = "History CSV (snapshot --by-assembly schema). Created with a header if missing, resumed if not; a file of another schema is refused. " +
                          "Failures go to <output>-skipped.csv and each commit's log to <output>-logs/. Required unless --blame is given."
        };
        var weeksOption = new Option<int>("--weeks")
        {
            Description = "Weekly samples back from the --ref commit's date, before switching to monthly (default 52).",
            DefaultValueFactory = _ => 52
        };
        weeksOption.Validators.Add(r =>
        {
            if (r.GetValueOrDefault<int>() < 0) r.AddError("--weeks must be 0 or more.");
        });
        var sinceOption = new Option<string?>("--since") { Description = "Oldest date to sample, yyyy-MM-dd (default: the first commit)." };
        var refOption = new Option<string>("--ref")
        {
            Description = "Branch or commit to walk back from (default HEAD).",
            DefaultValueFactory = _ => "HEAD"
        };
        var jobsOption = new Option<int>("--jobs")
        {
            Description = $"Commits built at once, each in its own worktree (default 1, max {HistoryRunner.MaxJobs}). Rows are still appended in date order.",
            DefaultValueFactory = _ => 1
        };
        jobsOption.Validators.Add(r =>
        {
            var v = r.GetValueOrDefault<int>();
            if (v < 1 || v > HistoryRunner.MaxJobs) r.AddError($"--jobs must be 1 to {HistoryRunner.MaxJobs}, not {v}.");
        });
        var configurationOption = new Option<string>("--configuration")
        {
            Description = "Build configuration (default Debug).",
            DefaultValueFactory = _ => "Debug"
        };
        var noScoreOption = new Option<bool>("--no-score") { Description = "Passed to snapshot: leave the score columns empty, about half the run time." };
        var retrySkippedOption = new Option<bool>("--retry-skipped") { Description = "Retry commits the skipped log already lists." };
        var htmlOption = new Option<string?>("--html")
        {
            Description = "Write a self-contained HTML trend report (inline SVG, nothing fetched) from the history CSV after the run."
        };
        var blameOption = new Option<string?>("--blame")
        {
            Description = "<base>..<head>: score base and each first-parent commit after it and list the commits that raised " +
                          "surface or implementation shape, with the rules that rose most. Writes no CSV."
        };
        var bisectOption = new Option<bool>("--bisect")
        {
            Description = "With --blame over more than 10 commits: split only spans whose ends show a rise, about k*log(n) scorings. " +
                          "A rise undone later inside an unsplit span is not reported."
        };

        var command = new Command("history",
            "Snapshot sampled commits into a resumable CSV (weekly, then monthly), chart it with --html, or attribute score rises with --blame")
        {
            repoOption, outputOption, weeksOption, sinceOption, refOption, jobsOption, configurationOption,
            noScoreOption, retrySkippedOption, htmlOption, blameOption, bisectOption
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var sw = Stopwatch.StartNew();
            var output = parseResult.GetValue(outputOption);
            var blame = parseResult.GetValue(blameOption);
            var html = parseResult.GetValue(htmlOption);
            var format = parseResult.GetValue(formatOption);
            try
            {
                DateTime? since = null;
                if (parseResult.GetValue(sinceOption) is { } s)
                {
                    if (!DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                        return Fail($"--since must be yyyy-MM-dd, not '{s}'.");
                    since = d;
                }
                if (blame is null && output is null) return Fail("--output is required unless --blame is given.");
                if (blame is not null && parseResult.GetValue(noScoreOption)) return Fail("--blame needs scores; drop --no-score.");

                var (repo, solution) = await ResolveAsync(parseResult.GetValue(repoOption), parseResult.GetValue(solutionOption), ct);
                var options = new HistoryOptions
                {
                    Repo = repo,
                    Solution = solution,
                    Weeks = parseResult.GetValue(weeksOption),
                    Since = since,
                    Ref = parseResult.GetValue(refOption)!,
                    Jobs = parseResult.GetValue(jobsOption),
                    Configuration = parseResult.GetValue(configurationOption)!,
                    NoScore = parseResult.GetValue(noScoreOption),
                    RetrySkipped = parseResult.GetValue(retrySkippedOption)
                };

                if (blame is not null)
                {
                    if (ParseRange(blame) is not { } range) return Fail($"--blame takes <base>..<head>, not '{blame}'.");
                    var report = await HistoryRunner.BlameAsync(options, range.Base, range.Head, parseResult.GetValue(bisectOption), Console.Error, ct);
                    var limit = parseResult.GetValue(limitOption);
                    Console.Write(format == OutputFormat.Json ? BlameJson(report, limit) : BlameCompact(report, limit));
                    Telemetry.Log("history", $"blame commits={report.CommitsInRange} scored={report.Scored}", report.Culprits.Count, sw.ElapsedMilliseconds);
                    return report.ExitCode;
                }

                var result = await HistoryRunner.RunAsync(options, output!, Console.Error, ct);
                if (html is not null) HistoryReportHtml.Write(result.Output, html);
                if (format == OutputFormat.Json)
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        command = "history",
                        sampled = result.Sampled,
                        known = result.Known,
                        added = result.Added,
                        skipped = result.Skipped,
                        output = result.Output,
                        skippedLog = result.SkippedLog,
                        html = html is null ? null : Path.GetFullPath(html)
                    }, OutputFormatter.JsonOptions));
                else
                    Console.WriteLine($"history: {result.Added} added, {result.Skipped} skipped, {result.Known} already recorded of {result.Sampled} sampled. " +
                                      $"{result.Output}{(html is null ? "" : $"  report: {Path.GetFullPath(html)}")}");
                Telemetry.Log("history", $"sampled={result.Sampled} skipped={result.Skipped}", result.Added, sw.ElapsedMilliseconds);
                return 0;
            }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException)
            {
                return Fail(e.Message);
            }
        });

        return command;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine($"ERROR: {message}");
        return 1;
    }

    /// <summary><c>base..head</c> split at the two dots; null for anything else, <c>a...b</c> included.</summary>
    internal static (string Base, string Head)? ParseRange(string range)
    {
        var i = range.IndexOf("..", StringComparison.Ordinal);
        if (i <= 0 || i + 2 >= range.Length || range[i + 2] == '.') return null;
        return (range[..i], range[(i + 2)..]);
    }

    /// <summary>
    /// The repository root and the solution relative to it. The root is <paramref name="repo"/>'s git
    /// root, else the solution's, else the current directory's. A solution given relative is read
    /// against the root first and the current directory second; none given means the root's only
    /// .slnx (or .sln).
    /// </summary>
    internal static async Task<(string Repo, string Solution)> ResolveAsync(string? repo, string? solution, CancellationToken ct)
    {
        var cwdHit = solution is not null && !Path.IsPathRooted(solution) && File.Exists(solution);
        var root = repo is not null ? await Git.TopLevelAsync(Path.GetFullPath(repo), ct)
            : solution is not null && (Path.IsPathRooted(solution) || cwdHit)
                ? await Git.TopLevelAsync(Path.GetDirectoryName(Path.GetFullPath(solution))!, ct)
                : await Git.TopLevelAsync(Directory.GetCurrentDirectory(), ct);

        if (solution is null)
        {
            var found = Directory.GetFiles(root, "*.slnx") is { Length: > 0 } slnx ? slnx : Directory.GetFiles(root, "*.sln");
            if (found.Length != 1)
                throw new InvalidOperationException(found.Length == 0
                    ? $"No .slnx or .sln at {root}. Specify one with --solution."
                    : $"Several solutions at {root}. Specify one with --solution:{Environment.NewLine}{string.Join(Environment.NewLine, found)}");
            solution = found[0];
        }

        string relative = Path.IsPathRooted(solution) ? Path.GetRelativePath(root, Path.GetFullPath(solution))
            : File.Exists(Path.Combine(root, solution)) ? solution
            : cwdHit ? Path.GetRelativePath(root, Path.GetFullPath(solution))
            : solution;
        relative = relative.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new InvalidOperationException($"{solution} is not inside the repository at {root}.");
        return (root, relative);
    }

    internal static string BlameCompact(BlameReport r, int? limit)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"blame {r.Base[..7]}..{r.Head[..7]} ({r.Mode}): {r.CommitsInRange} commits, {r.Scored} scored; ");
        if (r.Scored < 2)
            sb.AppendLine("inconclusive (at least two scores required)");
        else if (r.PolicyChanges.Count > 0)
        {
            sb.AppendLine("scoring policy changed, no overall delta");
            foreach (var change in r.PolicyChanges)
                sb.AppendLine($"  {change.From[..7]}..{change.Commit[..7]} config {change.Before} -> {change.After}");
        }
        else
        {
            if (r.ComparedBase is { } start && r.ComparedHead is { } end && (start != r.Base || end != r.Head))
                sb.Append($"compared {start[..7]}..{end[..7]}: ");
            sb.AppendLine($"surface {Signed(r.SurfaceDelta!.Value)}, implementation {Signed(r.ImplementationDelta!.Value)}, total {Signed(r.TotalDelta!.Value)}");
            if (r.Culprits.Count == 0) sb.AppendLine("no increase found between scored commits");
        }
        if (r.Culprits.Count > 0)
        {
            var shown = r.Culprits.Take(limit ?? int.MaxValue).ToList();
            sb.AppendLine($"{r.Culprits.Count} commit(s) raised the score{(shown.Count < r.Culprits.Count ? $", top {shown.Count}" : "")}:");
            foreach (var c in shown)
            {
                var span = c.Span > 1 ? $" (covers {c.Span} commits since {c.From[..7]})" : "";
                sb.AppendLine($"  {c.Commit[..7]} {c.Date}  surface {Signed(c.SurfaceDelta)}  implementation {Signed(c.ImplementationDelta)}  " +
                              $"total {Signed(c.TotalDelta)}{span}  {c.Subject}");
                if (c.Rules.Count > 0) sb.AppendLine("    " + string.Join(", ", c.Rules.Select(d => $"{d.Rule} {Signed(d.Delta)}")));
            }
        }
        if (r.Skipped.Count > 0)
        {
            sb.AppendLine($"{r.Skipped.Count} commit(s) not scored:");
            foreach (var s in r.Skipped) sb.AppendLine($"  {s.Commit[..7]} {s.Date}  {s.Step}: {s.Reason}");
        }
        return sb.ToString();
    }

    internal static string BlameJson(BlameReport r, int? limit) =>
        JsonSerializer.Serialize(new
        {
            command = "history-blame",
            status = r.Status,
            @base = r.Base,
            head = r.Head,
            comparedBase = r.ComparedBase,
            comparedHead = r.ComparedHead,
            policyChanges = r.PolicyChanges,
            mode = r.Mode,
            commitsInRange = r.CommitsInRange,
            scored = r.Scored,
            surfaceDelta = r.SurfaceDelta,
            implementationDelta = r.ImplementationDelta,
            totalDelta = r.TotalDelta,
            culprits = r.Culprits.Take(limit ?? int.MaxValue).Select(c => new
            {
                commit = c.Commit,
                date = c.Date,
                subject = c.Subject,
                from = c.From,
                span = c.Span,
                surfaceDelta = c.SurfaceDelta,
                implementationDelta = c.ImplementationDelta,
                totalDelta = c.TotalDelta,
                rules = c.Rules.Select(d => new { rule = d.Rule, delta = d.Delta })
            }),
            total = r.Culprits.Count,
            skipped = r.Skipped.Select(s => new { commit = s.Commit, date = s.Date, step = s.Step, reason = s.Reason })
        }, OutputFormatter.JsonOptions) + Environment.NewLine;

    private static string Signed(int d) => d > 0 ? $"+{d}" : d.ToString(CultureInfo.InvariantCulture);
}
