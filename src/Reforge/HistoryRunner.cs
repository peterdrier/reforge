using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Reforge.Commands;

namespace Reforge;

/// <summary>What one <c>history</c> or <c>--blame</c> run works on.</summary>
internal sealed record HistoryOptions
{
    /// <summary>Repository root. Only read: every checkout happens in a separate worktree.</summary>
    public required string Repo { get; init; }
    /// <summary>Solution (.sln, .slnx or .slnf), relative to <see cref="Repo"/>.</summary>
    public required string Solution { get; init; }
    public int Weeks { get; init; } = 52;
    public DateTime? Since { get; init; }
    public string Ref { get; init; } = "HEAD";
    public int Jobs { get; init; } = 1;
    public string Configuration { get; init; } = "Debug";
    public bool NoScore { get; init; }
    public bool RetrySkipped { get; init; }
}

/// <summary>A first-parent commit: full SHA, committer day, subject.</summary>
internal sealed record GitCommit(string Sha, DateTime Day, string Subject = "")
{
    public string Short => Sha.Length > 7 ? Sha[..7] : Sha;
}

/// <summary>A sampled date and the commit it resolved to.</summary>
internal sealed record HistorySample(DateTime Day, string Sha);

/// <summary>Why a commit has no row: the step that failed, its exit code, the first error line.</summary>
internal sealed record StepFailure(string Step, int ExitCode, string Reason);

internal sealed record HistoryResult(int Sampled, int Known, int Added, int Skipped, string Output, string SkippedLog);

/// <summary>The history file and its two companions: the skipped log and the per-commit logs.</summary>
internal sealed record HistoryPaths(string Output, string Skipped, string Logs)
{
    public static HistoryPaths For(string output)
    {
        var full = Path.GetFullPath(output);
        var dir = Path.GetDirectoryName(full)!;
        var name = Path.GetFileNameWithoutExtension(full);
        return new(full, Path.Combine(dir, name + "-skipped.csv"), Path.Combine(dir, name + "-logs"));
    }
}

/// <summary>
/// <c>reforge history</c>: one <c>snapshot --by-assembly</c> per sampled commit, appended to a CSV,
/// and <c>--blame</c>, which scores a commit range and names the commits that raised the score.
/// </summary>
/// <remarks>
/// Every commit is checked out in a temporary git worktree (the user's tree is never touched),
/// cleaned with <c>git clean -ffdx</c> so no <c>bin/</c> or <c>obj/</c> leaks across eras, restored and
/// built, then measured by this same binary in a child process. A failed step or a degraded build
/// skips the commit with a line in the skipped log; no row from an unclean build is ever kept, and
/// <c>--allow-degraded</c> is never passed.
/// </remarks>
internal static class HistoryRunner
{
    public const int MaxJobs = 8;
    internal static readonly string[] SkippedHeader = ["date", "commit", "step", "exit_code", "reason"];

    // ---------------- Sampling ----------------

    /// <summary>
    /// Weekly dates back from <paramref name="anchor"/> for <paramref name="weeks"/> weeks, then
    /// monthly back to <paramref name="since"/>; newest first, none older than <paramref name="since"/>.
    /// </summary>
    internal static List<DateTime> SampleDates(DateTime anchor, int weeks, DateTime since)
    {
        anchor = anchor.Date;
        since = since.Date;
        var dates = new List<DateTime>();
        for (int i = 0; i < weeks; i++) dates.Add(anchor.AddDays(-7 * i));
        for (var month = anchor.AddDays(-7 * weeks); month >= since; month = month.AddMonths(-1)) dates.Add(month);
        return dates.Where(d => d >= since).ToList();
    }

    /// <summary>
    /// For each date (newest first) the first commit of the first-parent log (newest first) made on
    /// or before that day, which is the last first-parent commit of the day. A commit two dates
    /// resolve to is taken once; the walk stops at the first date with no commit. Chronological.
    /// </summary>
    internal static List<HistorySample> PickCommits(IReadOnlyList<GitCommit> firstParentNewestFirst, IReadOnlyList<DateTime> datesNewestFirst)
    {
        var picked = new List<HistorySample>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var date in datesNewestFirst)
        {
            var commit = firstParentNewestFirst.FirstOrDefault(c => c.Day <= date.Date);
            if (commit is null) break;
            if (seen.Add(commit.Sha)) picked.Add(new HistorySample(date.Date, commit.Sha));
        }
        picked.Reverse();
        return picked;
    }

    /// <summary>The samples still to run: those in neither the history nor the skipped log.</summary>
    internal static List<HistorySample> Pending(IReadOnlyList<HistorySample> samples, ISet<string> recorded, ISet<string> skipped) =>
        samples.Where(s => !recorded.Contains(s.Sha) && !skipped.Contains(s.Sha)).ToList();

    /// <summary>The values of a CSV's <c>commit</c> column; empty when the file does not exist.</summary>
    internal static HashSet<string> CommitsIn(string path)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var (header, rows) = HistoryCsv.Read(path);
        var i = Array.IndexOf(header, "commit");
        if (i < 0) return set;
        foreach (var row in rows)
            if (i < row.Length && row[i].Length > 0) set.Add(row[i]);
        return set;
    }

    // ---------------- History ----------------

    public static async Task<HistoryResult> RunAsync(HistoryOptions o, string output, TextWriter progress, CancellationToken ct)
    {
        var paths = HistoryPaths.For(output);
        // Before git or a build: a file of another schema fails in a second, not after the run.
        var needsHeader = SnapshotCommand.CheckAppendHeader(paths.Output, SectionSnapshotAnalyzer.CsvHeader);

        var tip = await Git.RevParseAsync(o.Repo, o.Ref, ct);
        var log = await Git.FirstParentLogAsync(o.Repo, tip, null, ct);
        var since = o.Since ?? log[^1].Day;
        var dates = SampleDates(log[0].Day, o.Weeks, since);
        var samples = PickCommits(log, dates);
        var recorded = CommitsIn(paths.Output);
        var skipped = o.RetrySkipped ? new HashSet<string>() : CommitsIn(paths.Skipped);
        var todo = Pending(samples, recorded, skipped);
        var known = samples.Count - todo.Count;

        progress.WriteLine(dates.Count == 0
            ? $"history: no dates to sample on {tip[..10]}"
            : $"history: {samples.Count} commits sampled from {Day(dates[0])} back to {Day(dates[^1])} on {tip[..10]}; " +
              $"{known} already recorded, {todo.Count} to run on {Math.Clamp(o.Jobs, 1, Math.Max(1, todo.Count))} worktree(s)");
        if (todo.Count == 0) return new HistoryResult(samples.Count, known, 0, 0, paths.Output, paths.Skipped);

        Directory.CreateDirectory(Path.GetDirectoryName(paths.Output)!);
        Directory.CreateDirectory(paths.Logs);
        if (needsHeader) File.WriteAllText(paths.Output, string.Join(",", SectionSnapshotAnalyzer.CsvHeader) + Environment.NewLine);

        int added = 0, failed = 0;
        var merger = new OrderedMerger<(HistorySample Sample, IReadOnlyList<string>? Lines, StepFailure? Failure)>(todo.Count, r =>
        {
            if (r.Lines is not null)
            {
                File.AppendAllLines(paths.Output, r.Lines);
                added++;
            }
            else
            {
                AppendSkipped(paths.Skipped, Day(r.Sample.Day), r.Sample.Sha, r.Failure!);
                failed++;
            }
        });

        await using (var pool = await WorktreePool.CreateAsync(o.Repo, tip, Math.Min(o.Jobs, todo.Count), ct))
        {
            await pool.RunAsync(todo, async (tree, sample, index) =>
            {
                var logPath = Path.Combine(paths.Logs, $"{Day(sample.Day)}-{sample.Sha[..7]}.log");
                var (lines, failure) = await SnapshotCommitAsync(o, tree, sample.Sha, logPath, ct);
                lock (progress)
                    progress.WriteLine(failure is null
                        ? $"{Day(sample.Day)}  {sample.Sha[..10]}  ok ({lines!.Count} rows)"
                        : $"{Day(sample.Day)}  {sample.Sha[..10]}  SKIPPED ({failure.Step}, exit {failure.ExitCode}): {failure.Reason}");
                merger.Complete(index, (sample, lines, failure));
            }, ct);
        }

        return new HistoryResult(samples.Count, known, added, failed, paths.Output, paths.Skipped);
    }

    /// <summary>
    /// Prepares the commit, then runs <c>snapshot --by-assembly</c> into a scratch CSV and returns its
    /// data lines once every one is clean and stamped with <paramref name="sha"/>.
    /// </summary>
    private static async Task<(IReadOnlyList<string>? Lines, StepFailure? Failure)> SnapshotCommitAsync(
        HistoryOptions o, string tree, string sha, string logPath, CancellationToken ct)
    {
        var log = new StepLog(logPath);
        if (await PrepareAsync(o, tree, sha, log, ct) is { } failure) return (null, failure);

        var scratch = Path.Combine(Path.GetTempPath(), $"reforge-history-{sha[..10]}-{Guid.NewGuid():N}.csv");
        try
        {
            var args = new List<string> { "snapshot", "--by-assembly", "--solution", Path.Combine(tree, o.Solution), "--append", scratch };
            if (o.NoScore) args.Add("--no-score");
            var run = await log.RunAsync(ReforgeExe(), ReforgeArgs(args), tree, ct, ReforgeEnv(o));
            // Exit 2 is snapshot refusing a degraded build; it writes no row then.
            if (run.Exit != 0) return (null, new StepFailure(run.Exit == 2 ? "degraded" : "reforge", run.Exit, Reason(run)));

            var (header, rows) = HistoryCsv.Read(scratch);
            if (!header.SequenceEqual(SectionSnapshotAnalyzer.CsvHeader))
                return (null, new StepFailure("verify", 0, "snapshot wrote a different CSV schema"));
            int commit = Array.IndexOf(header, "commit"), clean = Array.IndexOf(header, "clean");
            if (rows.Count == 0) return (null, new StepFailure("verify", 0, "snapshot exited 0 but wrote no row"));
            var unclean = rows.Count(r => r[clean] != "true" || !string.Equals(r[commit], sha, StringComparison.OrdinalIgnoreCase));
            if (unclean > 0) return (null, new StepFailure("verify", 0, $"{unclean} row(s) not clean or not stamped {sha[..10]}"));
            return (File.ReadAllLines(scratch).Skip(1).Where(l => l.Length > 0).ToList(), null);
        }
        finally
        {
            try { File.Delete(scratch); } catch (IOException) { }
        }
    }

    internal static void AppendSkipped(string path, string day, string sha, StepFailure f)
    {
        var sb = new StringBuilder();
        if (!File.Exists(path) || new FileInfo(path).Length == 0) sb.AppendLine(string.Join(",", SkippedHeader));
        sb.AppendLine(string.Join(",", day, sha, f.Step, Csv.Cell(f.ExitCode), Csv.Escape(f.Reason)));
        File.AppendAllText(path, sb.ToString());
    }

    // ---------------- Checkout, restore, build ----------------

    /// <summary>
    /// Checks <paramref name="sha"/> out in <paramref name="tree"/>, deletes every untracked file,
    /// then restores and builds the solution. Null when it built; otherwise the failed step.
    /// </summary>
    private static async Task<StepFailure?> PrepareAsync(HistoryOptions o, string tree, string sha, StepLog log, CancellationToken ct)
    {
        var run = await log.RunAsync("git", ["checkout", "-q", "--force", "--detach", sha], tree, ct);
        if (run.Exit != 0) return new StepFailure("checkout", run.Exit, Reason(run));
        run = await log.RunAsync("git", ["clean", "-q", "-ffdx"], tree, ct);
        if (run.Exit != 0) return new StepFailure("checkout", run.Exit, Reason(run));

        var sln = Path.Combine(tree, o.Solution);
        if (!File.Exists(sln)) return new StepFailure("solution", 0, $"{o.Solution} does not exist at this commit");

        // A global.json pinning an SDK that is not installed makes every dotnet call fail.
        var globalJson = Path.Combine(tree, "global.json");
        if (File.Exists(globalJson) && (await log.RunAsync(Dotnet, ["--version"], tree, ct)).Exit != 0)
        {
            File.Delete(globalJson);
            log.Note("removed global.json (pinned SDK not installed)");
        }

        var (packagesConfig, legacy) = InspectSolutionLegacy(sln, tree);
        string? msbuild = null;
        if (legacy)
        {
            if (!OperatingSystem.IsWindows())
                return new StepFailure("restore", 0, "legacy (non-SDK or packages.config) projects need MSBuild on Windows");
            msbuild = FindMSBuild();
            if (msbuild is null) return new StepFailure("restore", 0, "legacy projects need MSBuild (Visual Studio or Build Tools); none found");
        }

        // packages.config first: SDK-style restore does not read it.
        if (packagesConfig)
        {
            run = FindOnPath("nuget") is { } nuget
                ? await log.RunAsync(nuget, ["restore", RestoreSolution(sln), "-NonInteractive"], tree, ct)
                : await log.RunAsync(msbuild!, [sln, "-t:restore", "-p:RestorePackagesConfig=true", $"-p:Configuration={o.Configuration}", "-nologo", "-v:m", "-nodeReuse:false"], tree, ct);
            if (run.Exit != 0) return new StepFailure("restore", run.Exit, Reason(run));
        }
        run = legacy
            ? await log.RunAsync(msbuild!, [sln, "-t:restore", $"-p:Configuration={o.Configuration}", "-nologo", "-v:m", "-nodeReuse:false"], tree, ct)
            : await log.RunAsync(Dotnet, ["restore", sln, $"-p:Configuration={o.Configuration}", "-v", "q", "-nodeReuse:false"], tree, ct);
        if (run.Exit != 0) return new StepFailure("restore", run.Exit, Reason(run));

        // Generated code (XAML, resources, source generators) only exists after a build.
        run = legacy
            ? await log.RunAsync(msbuild!, [sln, "-m", "-nologo", "-v:m", "-nodeReuse:false", $"-p:Configuration={o.Configuration}"], tree, ct)
            : await log.RunAsync(Dotnet, ["build", sln, "--no-restore", "-nologo", "-v", "q", "-c", o.Configuration, "-nodeReuse:false"], tree, ct);
        return run.Exit != 0 ? new StepFailure("build", run.Exit, Reason(run)) : null;
    }

    private static readonly Regex ProjectSdk = new(@"<Project[^>]*\sSdk\s*=|<Sdk\s|Sdk\.props", RegexOptions.Compiled);

    private static IEnumerable<string> Files(string root, string pattern) =>
        Directory.EnumerateFiles(root, pattern, new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true });

    /// <summary>
    /// Detects whether any project listed by <paramref name="solutionPath"/> uses <c>packages.config</c>
    /// or lacks an MSBuild SDK (and thus needs Visual Studio MSBuild). Scoped to the selected solution
    /// so unrelated legacy samples elsewhere in the repo do not force legacy mode.
    /// </summary>
    internal static (bool PackagesConfig, bool Legacy) InspectSolutionLegacy(string solutionPath, string fallbackRoot)
    {
        IReadOnlyList<string>? listed = null;
        try { listed = BuildInspector.ListedProjects(solutionPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or System.Xml.XmlException) { }

        if (listed is { Count: > 0 })
        {
            var packagesConfig = listed.Any(p =>
                Path.GetDirectoryName(p) is { } dir && File.Exists(Path.Combine(dir, "packages.config")));
            var legacy = packagesConfig || listed.Any(p => File.Exists(p) && !ProjectSdk.IsMatch(File.ReadAllText(p)));
            return (packagesConfig, legacy);
        }

        var fallbackPackages = Files(fallbackRoot, "packages.config").Any();
        var fallbackLegacy = fallbackPackages || Files(fallbackRoot, "*.csproj").Any(p => !ProjectSdk.IsMatch(File.ReadAllText(p)));
        return (fallbackPackages, fallbackLegacy);
    }

    private static IReadOnlyDictionary<string, string> ReforgeEnv(HistoryOptions o) =>
        new Dictionary<string, string>(StringComparer.Ordinal) { ["REFORGE_CONFIGURATION"] = o.Configuration };

    /// <summary>nuget.exe cannot restore a .slnf; the solution it filters lists every project it needs.</summary>
    private static string RestoreSolution(string path)
    {
        if (!path.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase)) return path;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var inner = doc.RootElement.GetProperty("solution").GetProperty("path").GetString()!;
        return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, inner.Replace('\\', Path.DirectorySeparatorChar)));
    }

    private static string? FindMSBuild()
    {
        if (FindOnPath("msbuild") is { } onPath) return onPath;
        var pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
        if (pf86 is null) return null;
        var vswhere = Path.Combine(pf86, "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!File.Exists(vswhere)) return null;
        var psi = new ProcessStartInfo(vswhere) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-latest", "-prerelease", "-products", "*", "-requires", "Microsoft.Component.MSBuild", "-find", @"MSBuild\**\Bin\MSBuild.exe" })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var found = p.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        p.WaitForExit();
        return string.IsNullOrEmpty(found) ? null : found;
    }

    private static string? FindOnPath(string name)
    {
        var exts = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat" } : new[] { "" };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir.Trim('"'), name + ext);
                if (File.Exists(candidate)) return candidate;
            }
        return null;
    }

    // ---------------- Blame ----------------

    /// <summary>
    /// Scores <paramref name="baseRef"/> and every first-parent commit after it up to
    /// <paramref name="headRef"/>, and attributes each rise in surface or implementation shape to the
    /// commit that made it. With <paramref name="bisect"/> and more than 10 commits, only spans whose
    /// endpoints show a rise are split, so a range of n commits costs about k·log n scorings.
    /// </summary>
    public static async Task<BlameReport> BlameAsync(HistoryOptions o, string baseRef, string headRef, bool bisect, TextWriter progress, CancellationToken ct)
    {
        var baseSha = await Git.RevParseAsync(o.Repo, baseRef, ct);
        var headSha = await Git.RevParseAsync(o.Repo, headRef, ct);
        var range = await Git.FirstParentLogAsync(o.Repo, headSha, baseSha, ct);
        if (range.Count == 0) throw new InvalidOperationException($"{baseRef}..{headRef} has no first-parent commits.");
        var oldestFirstParent = await Git.TryRevParseAsync(o.Repo, range[^1].Sha + "^1", ct);
        if (!string.Equals(oldestFirstParent, baseSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"'{baseRef}' ({baseSha[..10]}) is not on the first-parent chain of '{headRef}' ({headSha[..10]}).");
        var chain = new List<GitCommit> { (await Git.FirstParentLogAsync(o.Repo, baseSha, null, ct, limit: 1))[0] };
        chain.AddRange(Enumerable.Reverse(range));

        var logs = Path.Combine(Path.GetTempPath(), $"reforge-blame-{Guid.NewGuid().ToString("N")[..8]}-logs");
        Directory.CreateDirectory(logs);
        var failures = new ConcurrentDictionary<string, StepFailure>(StringComparer.OrdinalIgnoreCase);
        var useBisect = bisect && range.Count > 10;
        progress.WriteLine($"blame: {range.Count} commits after {chain[0].Short}, {(useBisect ? "bisecting" : "scoring each")}; logs {logs} (kept only if a commit fails)");

        async Task<CommitScore?> Score(string tree, GitCommit c)
        {
            var (score, failure) = await ScoreCommitAsync(o, tree, c.Sha, Path.Combine(logs, $"{Day(c.Day)}-{c.Short}.log"), ct);
            lock (progress)
                progress.WriteLine(failure is null
                    ? $"  {c.Short}  surface {score!.Surface}  implementation {score.Implementation}  total {score.Total}"
                    : $"  {c.Short}  SKIPPED ({failure.Step}, exit {failure.ExitCode}): {failure.Reason}");
            if (failure is not null) failures[c.Sha] = failure;
            return score;
        }

        Dictionary<string, CommitScore> scores;
        if (useBisect)
        {
            await using var pool = await WorktreePool.CreateAsync(o.Repo, headSha, 1, ct);
            scores = await BlameAttribution.BisectAsync(chain, c => Score(pool.Trees[0], c));
        }
        else
        {
            var found = new ConcurrentDictionary<string, CommitScore>(StringComparer.OrdinalIgnoreCase);
            await using var pool = await WorktreePool.CreateAsync(o.Repo, headSha, Math.Min(o.Jobs, chain.Count), ct);
            await pool.RunAsync(chain, async (tree, c, _) =>
            {
                if (await Score(tree, c) is { } s) found[c.Sha] = s;
            }, ct);
            scores = new Dictionary<string, CommitScore>(found, StringComparer.OrdinalIgnoreCase);
        }

        var skipped = chain.Where(c => failures.ContainsKey(c.Sha))
            .Select(c => new BlameSkip(c.Sha, Day(c.Day), failures[c.Sha].Step, failures[c.Sha].Reason)).ToList();
        // The logs only matter for a commit that could not be scored.
        if (skipped.Count == 0)
            try { DeleteTree(logs); } catch (IOException) { }
        return BlameAttribution.Attribute(chain, scores, useBisect ? "bisect" : "linear", skipped);
    }

    /// <summary>Prepares the commit and reads <c>surface-score --format json</c>'s totals and rule points.</summary>
    private static async Task<(CommitScore? Score, StepFailure? Failure)> ScoreCommitAsync(
        HistoryOptions o, string tree, string sha, string logPath, CancellationToken ct)
    {
        var log = new StepLog(logPath);
        if (await PrepareAsync(o, tree, sha, log, ct) is { } failure) return (null, failure);
        var run = await log.RunAsync(ReforgeExe(), ReforgeArgs(["surface-score", "--format", "json", "--solution", Path.Combine(tree, o.Solution)]), tree, ct, ReforgeEnv(o));
        if (run.Exit != 0) return (null, new StepFailure(run.Exit == 2 ? "degraded" : "reforge", run.Exit, Reason(run)));
        try
        {
            return (BlameAttribution.ParseScore(run.Stdout), null);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return (null, new StepFailure("verify", 0, $"surface-score JSON unreadable: {e.Message}"));
        }
    }

    // ---------------- Processes ----------------

    internal static string Day(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Dotnet => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host) ? host : "dotnet";

    /// <summary>This build of reforge, run as a child: <c>dotnet Reforge.dll</c>, or the apphost when single-file.</summary>
    private static string ReforgeExe() => string.IsNullOrEmpty(typeof(HistoryRunner).Assembly.Location) ? Environment.ProcessPath! : Dotnet;

    private static IEnumerable<string> ReforgeArgs(IEnumerable<string> args)
    {
        var dll = typeof(HistoryRunner).Assembly.Location;
        return string.IsNullOrEmpty(dll) ? args : args.Prepend(dll);
    }

    private static readonly Regex Cause = new(@"^ERROR:|\berror\b|\bCS\d{4}\b|NU\d{4}|MSB\d{4}|not found|failed", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The first output line that looks like a cause, else the last line; whitespace collapsed.</summary>
    internal static string Reason(ProcessResult run)
    {
        var lines = (run.Stdout + "\n" + run.Stderr).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var hit = lines.FirstOrDefault(l => Cause.IsMatch(l)) ?? lines.LastOrDefault() ?? "";
        return Regex.Replace(hit, @"\s+", " ");
    }

    internal static async Task<ProcessResult> RunProcessAsync(
        string exe, IEnumerable<string> args, string workDir, CancellationToken ct,
        IReadOnlyDictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // MSBuildLocator and the dotnet host set these for the hosting process; inherited, they point
        // a child build at this process's MSBuild instead of the one the commit's SDK resolves.
        foreach (var key in psi.Environment.Keys.Where(k => k.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase)).ToList())
            psi.Environment.Remove(key);
        if (env is not null)
            foreach (var (k, v) in env) psi.Environment[k] = v;

        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"could not start {exe}");
        var stdout = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = p.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await p.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        return new ProcessResult(p.ExitCode, await stdout, await stderr);
    }

    /// <summary>
    /// Deletes a directory tree, clearing read-only attributes first: git writes its object files
    /// read-only, which a plain recursive delete refuses on Windows.
    /// </summary>
    internal static void DeleteTree(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var f in Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
            File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(dir, recursive: true);
    }
}

internal sealed record ProcessResult(int Exit, string Stdout, string Stderr);

/// <summary>One commit's log file: every command, then its stdout and stderr.</summary>
internal sealed class StepLog(string path)
{
    public async Task<ProcessResult> RunAsync(
        string exe, IEnumerable<string> args, string workDir, CancellationToken ct,
        IReadOnlyDictionary<string, string>? env = null)
    {
        var list = args.ToList();
        Note($"> {exe} {string.Join(" ", list)}");
        var run = await HistoryRunner.RunProcessAsync(exe, list, workDir, ct, env);
        File.AppendAllText(path, $"{run.Stdout}{run.Stderr}(exit {run.Exit.ToString(CultureInfo.InvariantCulture)}){Environment.NewLine}");
        return run;
    }

    public void Note(string line) => File.AppendAllText(path, line + Environment.NewLine);
}

/// <summary>The git calls history and blame need; each runs in the directory it names.</summary>
internal static class Git
{
    public static async Task<string> RunAsync(string dir, CancellationToken ct, params string[] args)
    {
        var run = await HistoryRunner.RunProcessAsync("git", args, dir, ct);
        if (run.Exit != 0)
            throw new InvalidOperationException($"git {string.Join(" ", args)} failed (exit {run.Exit}): {run.Stderr.Trim()}");
        return run.Stdout;
    }

    public static async Task<string> RevParseAsync(string repo, string rev, CancellationToken ct)
    {
        var sha = await TryRevParseAsync(repo, rev, ct);
        return sha ?? throw new InvalidOperationException($"'{rev}' is not a commit in {repo}.");
    }

    public static async Task<string?> TryRevParseAsync(string repo, string rev, CancellationToken ct)
    {
        var run = await HistoryRunner.RunProcessAsync("git", ["rev-parse", "--verify", "--quiet", rev + "^{commit}"], repo, ct);
        return run.Exit == 0 ? run.Stdout.Trim() : null;
    }

    public static async Task<string> TopLevelAsync(string dir, CancellationToken ct) =>
        Path.GetFullPath((await RunAsync(dir, ct, "rev-parse", "--show-toplevel")).Trim());

    /// <summary>
    /// First-parent commits from <paramref name="tip"/> back (newest first), stopping at
    /// <paramref name="exclude"/> when given. Day is the committer date in its own time zone.
    /// </summary>
    public static async Task<List<GitCommit>> FirstParentLogAsync(string repo, string tip, string? exclude, CancellationToken ct, int limit = 0)
    {
        var args = new List<string> { "log", "--first-parent", "--format=%H%x09%cs%x09%s" };
        if (limit > 0) args.Add($"-{limit}");
        args.Add(exclude is null ? tip : $"{exclude}..{tip}");
        var output = await RunAsync(repo, ct, args.ToArray());
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.TrimEnd('\r').Split('\t', 3))
            .Select(p => new GitCommit(p[0], DateTime.ParseExact(p[1], "yyyy-MM-dd", CultureInfo.InvariantCulture), p.Length > 2 ? p[2] : ""))
            .ToList();
    }
}

/// <summary>
/// Temporary detached worktrees of one repository, each worked by one task at a time. Created up
/// front (git serializes worktree bookkeeping) and removed with <c>git worktree remove --force</c>
/// on dispose, whatever happened in between.
/// </summary>
internal sealed class WorktreePool : IAsyncDisposable
{
    private readonly string _repo;
    private readonly List<string> _trees = [];
    public IReadOnlyList<string> Trees => _trees;

    private WorktreePool(string repo) => _repo = repo;

    public static async Task<WorktreePool> CreateAsync(string repo, string tip, int count, CancellationToken ct)
    {
        var pool = new WorktreePool(repo);
        var stem = Path.Combine(Path.GetTempPath(), "reforge-history-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            for (int i = 0; i < Math.Clamp(count, 1, HistoryRunner.MaxJobs); i++)
            {
                var tree = $"{stem}-{i}";
                await Git.RunAsync(repo, ct, "worktree", "add", "--detach", "--force", tree, tip);
                pool._trees.Add(tree);
            }
        }
        catch
        {
            await pool.DisposeAsync();
            throw;
        }
        return pool;
    }

    /// <summary>Works every item on the first free worktree; <c>index</c> is the item's position.</summary>
    public async Task RunAsync<T>(IReadOnlyList<T> items, Func<string, T, int, Task> work, CancellationToken ct)
    {
        var queue = new ConcurrentQueue<int>(Enumerable.Range(0, items.Count));
        await Task.WhenAll(_trees.Select(tree => Task.Run(async () =>
        {
            while (queue.TryDequeue(out var i))
            {
                ct.ThrowIfCancellationRequested();
                await work(tree, items[i], i);
            }
        }, ct)));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var tree in _trees)
        {
            try { await Git.RunAsync(_repo, CancellationToken.None, "worktree", "remove", "--force", tree); }
            catch (InvalidOperationException) { }
            try { HistoryRunner.DeleteTree(tree); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"history: could not delete {tree}: {e.Message}"); }
        }
        if (_trees.Count > 0)
            try { await Git.RunAsync(_repo, CancellationToken.None, "worktree", "prune"); } catch (InvalidOperationException) { }
        _trees.Clear();
    }
}

/// <summary>
/// Collects results that finish in any order and hands them on in index order: result i is
/// flushed once every result before it has been.
/// </summary>
internal sealed class OrderedMerger<T>(int count, Action<T> flush)
{
    private readonly T?[] _done = new T?[count];
    private readonly bool[] _has = new bool[count];
    private int _next;

    public void Complete(int index, T result)
    {
        lock (_done)
        {
            _done[index] = result;
            _has[index] = true;
            while (_next < count && _has[_next])
            {
                flush(_done[_next]!);
                _done[_next] = default;
                _next++;
            }
        }
    }
}

/// <summary>Reads the CSVs reforge writes: a header line, then one record per line.</summary>
internal static class HistoryCsv
{
    public static (string[] Header, List<string[]> Rows) Read(string path)
    {
        if (!File.Exists(path)) return ([], []);
        string[] lines;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = new StreamReader(stream))
            lines = reader.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToArray();
        if (lines.Length == 0) return ([], []);
        return (Split(lines[0]), lines.Skip(1).Select(Split).ToList());
    }

    /// <summary>One RFC 4180 record: commas inside quotes stay, doubled quotes are one quote.</summary>
    public static string[] Split(string line)
    {
        var cells = new List<string>();
        var cell = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else cell.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { cells.Add(cell.ToString()); cell.Clear(); }
            else cell.Append(c);
        }
        cells.Add(cell.ToString());
        return cells.ToArray();
    }
}

// ---------------- Blame attribution ----------------

/// <summary>A commit's totals and points per rule, as <c>surface-score --format json</c> reports them.</summary>
internal sealed record CommitScore(int Total, int Surface, int Implementation, IReadOnlyDictionary<string, int> ByRule,
    string? ConfigHash = null);

internal sealed record PolicyChange(string From, string Commit, string? Before, string? After);

internal sealed record RuleDelta(string Rule, int Delta);

internal sealed record BlameSkip(string Commit, string Date, string Step, string Reason);

/// <summary>
/// A commit whose score rose over <see cref="From"/>, the last scored commit before it.
/// <see cref="Span"/> is the commits that step covers: more than 1 when the commits between could
/// not be scored (or a bisection did not need to split them), so the rise is the range's.
/// </summary>
internal sealed record BlameCulprit(string Commit, string Date, string Subject, string From, int Span,
    int SurfaceDelta, int ImplementationDelta, int TotalDelta, IReadOnlyList<RuleDelta> Rules);

internal sealed record BlameReport(string Base, string Head, string Mode, int CommitsInRange, int Scored,
    int? SurfaceDelta, int? ImplementationDelta, int? TotalDelta, IReadOnlyList<BlameCulprit> Culprits, IReadOnlyList<BlameSkip> Skipped)
{
    public string? ComparedBase { get; init; }
    public string? ComparedHead { get; init; }
    public IReadOnlyList<PolicyChange> PolicyChanges { get; init; } = [];
    public string Status => Scored < 2 ? "inconclusive" : PolicyChanges.Count > 0 ? "policyChanged"
        : Skipped.Count > 0 ? "partial" : "ok";
    public int ExitCode => TotalDelta.HasValue ? 0 : 2;
}

internal static class BlameAttribution
{
    public const int RulesPerCulprit = 5;

    public static CommitScore ParseScore(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var byRule = root.GetProperty("byRule").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32(), StringComparer.Ordinal);
        return new CommitScore(root.GetProperty("total").GetInt32(), root.GetProperty("surfaceTotal").GetInt32(),
            root.GetProperty("implementationShapeTotal").GetInt32(), byRule,
            root.TryGetProperty("configHash", out var hash) ? hash.GetString() : null);
    }

    /// <summary>
    /// Walks <paramref name="chain"/> (base first) over the commits that have a score and reports
    /// every step that raised surface or implementation shape, largest rise first, with the rules
    /// that rose most.
    /// </summary>
    public static BlameReport Attribute(IReadOnlyList<GitCommit> chain, IReadOnlyDictionary<string, CommitScore> scores, string mode, IReadOnlyList<BlameSkip> skipped)
    {
        var scored = chain.Select((c, i) => (Commit: c, Index: i)).Where(x => scores.ContainsKey(x.Commit.Sha)).ToList();
        var culprits = new List<BlameCulprit>();
        var changes = new List<PolicyChange>();
        for (int k = 1; k < scored.Count; k++)
        {
            var (prev, cur) = (scored[k - 1], scored[k]);
            var (a, b) = (scores[prev.Commit.Sha], scores[cur.Commit.Sha]);
            if (a.ConfigHash != b.ConfigHash)
            {
                changes.Add(new PolicyChange(prev.Commit.Sha, cur.Commit.Sha, a.ConfigHash, b.ConfigHash));
                continue;
            }
            int surface = b.Surface - a.Surface, implementation = b.Implementation - a.Implementation;
            if (surface <= 0 && implementation <= 0) continue;
            culprits.Add(new BlameCulprit(cur.Commit.Sha, HistoryRunner.Day(cur.Commit.Day), cur.Commit.Subject, prev.Commit.Sha,
                cur.Index - prev.Index, surface, implementation, b.Total - a.Total, TopRises(a, b)));
        }

        var comparable = scored.Count >= 2 && changes.Count == 0;
        var start = comparable ? scored[0].Commit.Sha : null;
        var end = comparable ? scored[^1].Commit.Sha : null;
        var first = start is null ? null : scores[start];
        var last = end is null ? null : scores[end];
        return new BlameReport(chain[0].Sha, chain[^1].Sha, mode, chain.Count - 1, scored.Count,
            last?.Surface - first?.Surface,
            last?.Implementation - first?.Implementation,
            last?.Total - first?.Total,
            // Stable: equal rises keep chain order.
            culprits.OrderByDescending(c => Math.Max(0, c.SurfaceDelta) + Math.Max(0, c.ImplementationDelta)).ToList(),
            skipped) { ComparedBase = start, ComparedHead = end, PolicyChanges = changes };
    }

    /// <summary>The rules whose points rose from <paramref name="a"/> to <paramref name="b"/>, largest first.</summary>
    public static List<RuleDelta> TopRises(CommitScore a, CommitScore b) =>
        a.ByRule.Keys.Union(b.ByRule.Keys, StringComparer.Ordinal)
            .Select(r => new RuleDelta(r, b.ByRule.GetValueOrDefault(r) - a.ByRule.GetValueOrDefault(r)))
            .Where(d => d.Delta > 0)
            .OrderByDescending(d => d.Delta).ThenBy(d => d.Rule, StringComparer.Ordinal)
            .Take(RulesPerCulprit)
            .ToList();

    /// <summary>
    /// Scores the two ends of <paramref name="chain"/>, then splits any span whose end scores higher
    /// on surface or implementation shape than its start, until each rising span is one commit. A
    /// span that does not rise end to end is not split, so a rise undone inside it is not reported.
    /// A commit that cannot be scored is stepped over to the nearest one that can.
    /// </summary>
    public static async Task<Dictionary<string, CommitScore>> BisectAsync(IReadOnlyList<GitCommit> chain, Func<GitCommit, Task<CommitScore?>> score)
    {
        var tried = new Dictionary<int, CommitScore?>();
        async Task<CommitScore?> At(int i)
        {
            if (!tried.TryGetValue(i, out var s)) tried[i] = s = await score(chain[i]);
            return s;
        }

        int lo = 0, hi = chain.Count - 1;
        while (lo <= hi && await At(lo) is null) lo++;
        while (hi > lo && await At(hi) is null) hi--;
        if (lo < hi) await Split(lo, hi);

        async Task Split(int from, int to)
        {
            if (to - from <= 1) return;
            var (a, b) = (tried[from]!, tried[to]!);
            if (a.ConfigHash == b.ConfigHash && b.Surface <= a.Surface && b.Implementation <= a.Implementation) return;
            int mid = (from + to) / 2;
            int? pick = null;
            for (int d = 0; pick is null && (mid - d > from || mid + d < to); d++)
            {
                if (mid + d < to && await At(mid + d) is not null) pick = mid + d;
                else if (mid - d > from && await At(mid - d) is not null) pick = mid - d;
            }
            if (pick is not { } m) return;
            await Split(from, m);
            await Split(m, to);
        }

        return tried.Where(t => t.Value is not null).ToDictionary(t => chain[t.Key].Sha, t => t.Value!, StringComparer.OrdinalIgnoreCase);
    }
}
