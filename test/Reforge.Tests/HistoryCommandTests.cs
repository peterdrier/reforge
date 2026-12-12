using System.Diagnostics;
using Reforge.Commands;

namespace Reforge.Tests;

/// <summary>
/// <c>history</c>'s pure parts: date sampling, commit picking, resumability, the HTML report and
/// blame attribution. The real git/build/snapshot round trip is <see cref="HistoryEndToEndTests"/>.
/// </summary>
public class HistoryCommandTests
{
    private static DateTime D(string s) => DateTime.ParseExact(s, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    private static GitCommit C(string sha, string day, string subject = "") => new(sha, D(day), subject);

    // ---------------- Sampling ----------------

    [Fact]
    public void SampleDates_AreWeeklyThenMonthly_NewestFirst()
    {
        var dates = HistoryRunner.SampleDates(D("2026-12-10"), 3, D("2026-08-01"));

        Assert.Equal(new[] { "2026-12-10", "2026-12-03", "2026-11-26", "2026-11-19", "2026-10-19", "2026-09-19", "2026-08-19" },
            dates.Select(HistoryRunner.Day));
    }

    [Fact]
    public void SampleDates_StopAtSince()
    {
        var dates = HistoryRunner.SampleDates(D("2026-12-10"), 52, D("2026-11-30"));
        Assert.Equal(new[] { "2026-12-10", "2026-12-03" }, dates.Select(HistoryRunner.Day));
    }

    [Fact]
    public void SampleDates_ZeroWeeks_IsMonthlyFromTheAnchor()
    {
        var dates = HistoryRunner.SampleDates(D("2026-12-10"), 0, D("2026-10-01"));
        Assert.Equal(new[] { "2026-12-10", "2026-11-10", "2026-10-10" }, dates.Select(HistoryRunner.Day));
    }

    /// <summary>The log is newest first, so the first commit on or before a day is its last.</summary>
    [Fact]
    public void PickCommits_SeveralCommitsOnADay_TakesTheLastFirstParentCommit()
    {
        var log = new[] { C("c3", "2026-01-12"), C("c2", "2026-01-12"), C("c1", "2026-01-05") };

        var picked = HistoryRunner.PickCommits(log, [D("2026-01-12"), D("2026-01-05")]);

        Assert.Equal(new[] { "c1", "c3" }, picked.Select(p => p.Sha));
    }

    /// <summary>History shorter than the weekly window: dates before the first commit end the walk.</summary>
    [Fact]
    public void PickCommits_ShortHistory_StopsAtTheFirstCommit_AndTakesEachCommitOnce()
    {
        var log = new[] { C("c3", "2026-01-19"), C("c1", "2026-01-05") };
        var dates = HistoryRunner.SampleDates(D("2026-01-19"), 52, D("2025-01-01"));

        var picked = HistoryRunner.PickCommits(log, dates);

        // 01-19 -> c3; 01-12 and 01-05 -> c1 (taken once, at its newest date); 12-29 has no commit.
        Assert.Equal(new[] { ("2026-01-12", "c1"), ("2026-01-19", "c3") },
            picked.Select(p => (HistoryRunner.Day(p.Day), p.Sha)));
    }

    [Fact]
    public void PickCommits_EmptyLog_PicksNothing_SingleCommit_PicksOne()
    {
        Assert.Empty(HistoryRunner.PickCommits([], [D("2026-01-05")]));
        var one = HistoryRunner.PickCommits([C("c1", "2026-01-05")], HistoryRunner.SampleDates(D("2026-01-05"), 52, D("2026-01-05")));
        Assert.Equal("c1", Assert.Single(one).Sha);
    }

    // ---------------- Resumability ----------------

    [Fact]
    public void Pending_SkipsRecordedAndSkippedCommits()
    {
        var samples = new[] { new HistorySample(D("2026-01-05"), "a"), new HistorySample(D("2026-01-12"), "b"), new HistorySample(D("2026-01-19"), "c") };

        var pending = HistoryRunner.Pending(samples, new HashSet<string> { "a" }, new HashSet<string> { "b" });
        Assert.Equal("c", Assert.Single(pending).Sha);

        // --retry-skipped passes no skipped set.
        Assert.Equal(new[] { "b", "c" }, HistoryRunner.Pending(samples, new HashSet<string> { "a" }, new HashSet<string>()).Select(s => s.Sha));
    }

    [Fact]
    public void CommitsIn_ReadsTheCommitColumn_OfHistoryAndSkippedLog()
    {
        var dir = Directory.CreateTempSubdirectory("reforge-history-unit-").FullName;
        try
        {
            var history = Path.Combine(dir, "h.csv");
            File.WriteAllText(history, string.Join(",", SectionSnapshotAnalyzer.CsvHeader) + "\n" +
                                       HistoryCsvRow(new() { ["commit"] = "abc", ["section"] = "\"A, B\"" }) + "\n");
            Assert.Equal(new[] { "abc" }, HistoryRunner.CommitsIn(history));

            var skipped = HistoryPaths.For(history).Skipped;
            HistoryRunner.AppendSkipped(skipped, "2026-01-05", "def", new StepFailure("build", 1, "error CS1002: ; expected, \"quoted\""));
            HistoryRunner.AppendSkipped(skipped, "2026-01-12", "ghi", new StepFailure("restore", 1, "NU1101"));
            Assert.Equal(new[] { "def", "ghi" }, HistoryRunner.CommitsIn(skipped).Order());

            var (header, rows) = HistoryCsv.Read(skipped);
            Assert.Equal(HistoryRunner.SkippedHeader, header);
            Assert.Equal("error CS1002: ; expected, \"quoted\"", rows[0][4]);
            Assert.Empty(HistoryRunner.CommitsIn(Path.Combine(dir, "missing.csv")));
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>The schema check runs before git: a missing repository is never reached.</summary>
    [Fact]
    public async Task RunAsync_RefusesAHistoryOfAnotherSchema_BeforeTouchingGit()
    {
        var dir = Directory.CreateTempSubdirectory("reforge-history-unit-").FullName;
        try
        {
            var output = Path.Combine(dir, "old.csv");
            File.WriteAllText(output, "commit_date,commit,solution\n2026-01-01,abc,App.sln\n");
            var options = new HistoryOptions { Repo = Path.Combine(dir, "no-such-repo"), Solution = "App.slnx" };

            var e = await Assert.ThrowsAsync<InvalidDataException>(() => HistoryRunner.RunAsync(options, output, TextWriter.Null, CancellationToken.None));
            Assert.Contains("header does not match", e.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("main..feature", "main", "feature")]
    [InlineData("v1.0..HEAD~3", "v1.0", "HEAD~3")]
    public void ParseRange_SplitsAtTheTwoDots(string range, string expectedBase, string expectedHead) =>
        Assert.Equal((expectedBase, expectedHead), HistoryCommand.ParseRange(range));

    [Theory]
    [InlineData("main...feature")]
    [InlineData("..feature")]
    [InlineData("main..")]
    [InlineData("main")]
    public void ParseRange_RefusesOtherShapes(string range) => Assert.Null(HistoryCommand.ParseRange(range));

    // ---------------- HTML report ----------------

    private static string HistoryCsvRow(Dictionary<string, string> values) =>
        string.Join(",", SectionSnapshotAnalyzer.CsvHeader.Select(h => values.GetValueOrDefault(h, h switch
        {
            "clean" => "true",
            "commit_date" => "2026-01-05T12:00:00+00:00",
            _ => ""
        })));

    private static HistoryReportHtml.Row Row(string day, string commit, string section, int? total, int loc = 100) =>
        new(DateTimeOffset.Parse(day + "T12:00:00+00:00", System.Globalization.CultureInfo.InvariantCulture), commit, section, true,
            total, total is null ? null : total - 10, total is null ? null : 10, loc, 1.5, 3, 0.5);

    [Fact]
    public void Html_NoRows_IsAValidPage_WithoutCharts()
    {
        var html = HistoryReportHtml.Render([], [], "h.csv");

        Assert.StartsWith("<!doctype html>", html);
        Assert.EndsWith("</html>\n", html);
        Assert.Contains("No rows recorded yet", html);
        Assert.DoesNotContain("<polyline", html);
    }

    [Fact]
    public void Html_OneCommit_DrawsPoints_WithoutALine()
    {
        var html = HistoryReportHtml.Render([Row("2026-01-05", "c1", "(solution)", 120), Row("2026-01-05", "c1", "Core", 120)], [], "h.csv");

        Assert.Contains("<svg", html);
        Assert.Contains("<circle", html);
        Assert.DoesNotContain("<polyline", html);
        Assert.Contains(">120<", html);
    }

    [Fact]
    public void Html_ManyCommits_ChartsSolutionAndTopSections_WithTooltipsAndTable()
    {
        var rows = new List<HistoryReportHtml.Row>();
        for (int week = 0; week < 6; week++)
        {
            var day = HistoryRunner.Day(D("2026-01-05").AddDays(7 * week));
            rows.Add(Row(day, $"c{week}", "(solution)", 100 + week * 10));
            for (int s = 0; s < 10; s++) rows.Add(Row(day, $"c{week}", $"Section{s}", 10 + s + week));
        }

        var html = HistoryReportHtml.Render(rows, [], "h.csv");

        // 3 solution series + 8 section series, each a polyline.
        Assert.Equal(11, CountOf(html, "<polyline"));
        Assert.Contains("<title>2026-02-09 c5", html);
        Assert.Contains("Top 8 sections by latest score", html);
        Assert.Contains(">Section9<", html);
        // The table lists every section, not just the charted eight.
        Assert.Contains("<td>Section0</td>", html);
        Assert.Contains("+50 since first sample", html);
    }

    [Fact]
    public void Html_NoScoreHistory_ChartsSectionsByLoc()
    {
        var html = HistoryReportHtml.Render(
            [Row("2026-01-05", "c1", "(solution)", null, 500), Row("2026-01-05", "c1", "Core", null, 500),
             Row("2026-01-12", "c2", "(solution)", null, 700), Row("2026-01-12", "c2", "Core", null, 700)], [], "h.csv");

        Assert.Contains("recorded with --no-score", html);
        Assert.Contains("by latest prod LOC", html);
        Assert.Contains("<polyline", html);
    }

    [Fact]
    public void Html_EscapesSectionNamesAndSkipReasons_AndListsOnlyCommitsStillSkipped()
    {
        var rows = new[] { Row("2026-01-05", "c1", "(solution)", 10), Row("2026-01-05", "c1", "<script>alert(1)</script>", 10) };
        var skips = new[]
        {
            new HistoryReportHtml.Skip("2026-01-12", "c2", "build", "1", "<b>\"x\" & y</b>"),
            new HistoryReportHtml.Skip("2026-01-05", "c1", "build", "1", "retried and recorded later")
        };

        var html = HistoryReportHtml.Render(rows, skips, "a&b.csv");

        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
        Assert.DoesNotContain("<b>\"x\"", html);
        Assert.Contains("&lt;b&gt;&quot;x&quot; &amp; y&lt;/b&gt;", html);
        Assert.Contains("a&amp;b.csv", html);
        Assert.DoesNotContain("retried and recorded later", html);
        Assert.Equal(1, CountOf(html, "<script>"));   // only the inline sort script
    }

    [Fact]
    public void Html_Write_ReadsTheHistoryAndItsSkippedLog()
    {
        var dir = Directory.CreateTempSubdirectory("reforge-history-unit-").FullName;
        try
        {
            var csv = Path.Combine(dir, "h.csv");
            File.WriteAllText(csv, string.Join(",", SectionSnapshotAnalyzer.CsvHeader) + "\n" +
                HistoryCsvRow(new() { ["commit"] = "c1", ["section"] = "(solution)", ["score_total"] = "40", ["score_surface"] = "30", ["score_implementation"] = "10" }) + "\n" +
                HistoryCsvRow(new() { ["commit_date"] = "2026-01-12T12:00:00+00:00", ["commit"] = "c2", ["section"] = "(solution)", ["score_total"] = "55", ["score_surface"] = "40", ["score_implementation"] = "15" }) + "\n");
            HistoryRunner.AppendSkipped(HistoryPaths.For(csv).Skipped, "2026-01-19", "c3", new StepFailure("build", 1, "error CS0103"));
            var html = Path.Combine(dir, "out", "report.html");

            HistoryReportHtml.Write(csv, html);

            var text = File.ReadAllText(html);
            Assert.Contains("<polyline", text);
            Assert.Contains("error CS0103", text);
            Assert.Contains("+15 since first sample", text);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static int CountOf(string text, string needle)
    {
        int count = 0;
        for (int i = text.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = text.IndexOf(needle, i + needle.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    // ---------------- Blame ----------------

    private static CommitScore S(int surface, int implementation, params (string Rule, int Points)[] rules) =>
        new(surface + implementation, surface, implementation, rules.ToDictionary(r => r.Rule, r => r.Points));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void FewerThanTwoScores_ReportsInconclusiveWithoutDeltas(int count)
    {
        var chain = new[] { C("a000000", "2026-01-01"), C("b000000", "2026-01-02") };
        var report = BlameAttribution.Attribute(chain, chain.Take(count).ToDictionary(c => c.Sha, _ => S(10, 0)), "linear", []);
        Assert.Equal(2, report.ExitCode);
        Assert.Equal("inconclusive", report.Status);
        Assert.Null(report.TotalDelta);
        var compact = HistoryCommand.BlameCompact(report, null);
        Assert.Contains("inconclusive", compact);
        Assert.DoesNotContain("no commit raised", compact);
        Assert.Contains("\"totalDelta\": null", HistoryCommand.BlameJson(report, null));
    }

    [Fact]
    public void MissingEndpoint_NamesTheComparedCommits()
    {
        var chain = new[] { C("a000000", "2026-01-01"), C("b000000", "2026-01-02"), C("c000000", "2026-01-03") };
        var report = BlameAttribution.Attribute(chain, chain.Skip(1).ToDictionary(c => c.Sha, _ => S(10, 0)), "linear",
            [new BlameSkip(chain[0].Sha, "2026-01-01", "build", "failed")]);
        Assert.Equal("partial", report.Status);
        Assert.Equal(0, report.TotalDelta);
        Assert.Contains("compared b000000..c000000", HistoryCommand.BlameCompact(report, null));
        Assert.Contains("\"comparedBase\": \"b000000\"", HistoryCommand.BlameJson(report, null));
    }

    [Fact]
    public void PolicyChange_DoesNotBlameCodeOrJoinTrendLines()
    {
        var chain = new[] { C("a000000", "2026-01-01"), C("b000000", "2026-01-02") };
        var scores = new Dictionary<string, CommitScore>
        {
            ["a000000"] = S(1, 3) with { ConfigHash = "old" },
            ["b000000"] = S(1, 100) with { ConfigHash = "new" }
        };
        var report = BlameAttribution.Attribute(chain, scores, "linear", []);
        Assert.Equal("policyChanged", report.Status);
        Assert.Empty(report.Culprits);
        Assert.Null(report.TotalDelta);
        Assert.Single(report.PolicyChanges);
        var rows = chain.SelectMany(c => new[] { "(solution)", "Core" }.Select(section =>
            Row(HistoryRunner.Day(c.Day), c.Sha, section, scores[c.Sha].Total) with { Policy = scores[c.Sha].ConfigHash! })).ToArray();
        var html = HistoryReportHtml.Render(rows, [], "mixed.csv");
        Assert.Contains("Scoring policy changed", html);
        Assert.DoesNotContain("<polyline", html);
        Assert.DoesNotContain("since first sample", html);
    }

    [Fact]
    public void Attribute_NamesEachCommitThatRaisedTheScore_LargestFirst_WithTopRules()
    {
        var chain = Enumerable.Range(0, 5).Select(i => C($"c{i}000000", $"2026-01-0{i + 1}", $"commit {i}")).ToList();
        var scores = new Dictionary<string, CommitScore>
        {
            ["c0000000"] = S(100, 20, ("exportedWriteMethod", 50), ("methodComplexity", 20)),
            ["c1000000"] = S(100, 20, ("exportedWriteMethod", 50), ("methodComplexity", 20)),
            ["c2000000"] = S(130, 20, ("exportedWriteMethod", 72), ("methodCount", 8), ("methodComplexity", 20)),
            ["c3000000"] = S(110, 20, ("exportedWriteMethod", 52), ("methodCount", 8), ("methodComplexity", 20)),
            ["c4000000"] = S(110, 26, ("exportedWriteMethod", 52), ("methodCount", 8), ("methodComplexity", 26)),
        };

        var report = BlameAttribution.Attribute(chain, scores, "linear", []);

        Assert.Equal(new[] { "c2000000", "c4000000" }, report.Culprits.Select(c => c.Commit));
        var first = report.Culprits[0];
        Assert.Equal((30, 0, 30), (first.SurfaceDelta, first.ImplementationDelta, first.TotalDelta));
        Assert.Equal(new[] { new RuleDelta("exportedWriteMethod", 22), new RuleDelta("methodCount", 8) }, first.Rules);
        Assert.Equal("commit 2", first.Subject);
        Assert.Equal(1, first.Span);
        Assert.Equal(new[] { new RuleDelta("methodComplexity", 6) }, report.Culprits[1].Rules);
        Assert.Equal((10, 6, 16, 4, 5), (report.SurfaceDelta, report.ImplementationDelta, report.TotalDelta, report.CommitsInRange, report.Scored));
    }

    [Fact]
    public void Attribute_AcrossAnUnscoredCommit_ReportsTheSpan()
    {
        var chain = new[] { C("a000000", "2026-01-01"), C("b000000", "2026-01-02"), C("c000000", "2026-01-03") };
        var scores = new Dictionary<string, CommitScore> { ["a000000"] = S(10, 0), ["c000000"] = S(15, 0) };

        var culprit = Assert.Single(BlameAttribution.Attribute(chain, scores, "linear", []).Culprits);

        Assert.Equal(("c000000", "a000000", 2), (culprit.Commit, culprit.From, culprit.Span));
    }

    [Fact]
    public async Task Bisect_FindsTheExactCommit_InFarFewerScoringsThanLinear()
    {
        var chain = Enumerable.Range(0, 33).Select(i => C($"{i:D7}", "2026-01-01")).ToList();
        int calls = 0;
        var result = await BlameAttribution.BisectAsync(chain, c =>
        {
            calls++;
            var i = int.Parse(c.Sha);
            return Task.FromResult<CommitScore?>(i >= 21 ? S(50, 0, ("exportedReadMethod", 20)) : S(30, 0));
        });

        var culprit = Assert.Single(BlameAttribution.Attribute(chain, result, "bisect", []).Culprits);
        Assert.Equal(("0000021", "0000020", 1), (culprit.Commit, culprit.From, culprit.Span));
        Assert.Equal(new[] { new RuleDelta("exportedReadMethod", 20) }, culprit.Rules);
        Assert.True(calls <= 8, $"bisect scored {calls} of 33 commits");
    }

    [Fact]
    public async Task Bisect_StepsOverUnscorableCommits_AndFindsEveryRisingSpan()
    {
        var chain = Enumerable.Range(0, 20).Select(i => C($"{i:D7}", "2026-01-01")).ToList();
        var result = await BlameAttribution.BisectAsync(chain, c =>
        {
            var i = int.Parse(c.Sha);
            if (i is 9 or 10) return Task.FromResult<CommitScore?>(null);
            return Task.FromResult<CommitScore?>(S(10 + (i >= 4 ? 5 : 0), i >= 15 ? 3 : 0));
        });

        var culprits = BlameAttribution.Attribute(chain, result, "bisect", []).Culprits;
        Assert.Equal(new[] { "0000004", "0000015" }, culprits.Select(c => c.Commit));
        Assert.All(culprits, c => Assert.Equal(1, c.Span));
    }

    [Fact]
    public void ParseScore_ReadsTheSurfaceScoreJsonContract()
    {
        var score = BlameAttribution.ParseScore("""
            { "total": 142, "surfaceTotal": 100, "implementationShapeTotal": 42, "testTotal": 7,
              "byRule": { "exportedWriteMethod": 88, "methodComplexity": 30 }, "edges": [] }
            """);

        Assert.Equal((142, 100, 42), (score.Total, score.Surface, score.Implementation));
        Assert.Equal(88, score.ByRule["exportedWriteMethod"]);
    }

    [Fact]
    public void BlameCompact_ListsCulprits_RulesAndSkips()
    {
        var report = new BlameReport("a".PadRight(40, '0'), "b".PadRight(40, '0'), "linear", 3, 2, 12, 3, 15,
            [new BlameCulprit("c".PadRight(40, '1'), "2026-01-12", "Add ledger", "a".PadRight(40, '0'), 2, 12, 3, 15,
                [new RuleDelta("exportedWriteMethod", 9), new RuleDelta("methodComplexity", 3)])],
            [new BlameSkip("d".PadRight(40, '2'), "2026-01-10", "build", "error CS1002")]);

        var text = HistoryCommand.BlameCompact(report, null);

        Assert.Contains("blame a000000..b000000 (linear): 3 commits, 2 scored; surface +12, implementation +3, total +15", text);
        Assert.Contains("c111111 2026-01-12  surface +12  implementation +3  total +15 (covers 2 commits since a000000)  Add ledger", text);
        Assert.Contains("exportedWriteMethod +9, methodComplexity +3", text);
        Assert.Contains("d222222 2026-01-10  build: error CS1002", text);
        Assert.Contains("\"commit\": \"c111111", HistoryCommand.BlameJson(report, null));
    }
}

/// <summary>
/// The real thing on a three-commit BCL-only repository: worktrees, restore, build, a child
/// <c>snapshot</c> per commit, resume, the HTML report and blame. One test, because every step costs
/// a build per commit.
/// </summary>
public sealed class HistoryEndToEndTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("reforge-history-e2e-").FullName;
    private string Repo => Path.Combine(_root, "repo");
    private readonly List<string> _commits = [];

    public HistoryEndToEndTests()
    {
        Directory.CreateDirectory(Path.Combine(Repo, "App"));
        Directory.CreateDirectory(Path.Combine(_root, "nohooks"));
        Git("init", "-q", "-b", "main");

        Write("App.slnx", """<Solution><Project Path="App/App.csproj" /></Solution>""");
        Write("App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>disable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        Write("App/Greeter.cs", """
            namespace App;

            public class Greeter
            {
                public string Hello(string name) => "Hello, " + name;
            }
            """);
        Commit("2026-01-05", "Initial greeter");

        Write("App/Ledger.cs", """
            using System.Collections.Generic;

            namespace App;

            public class Ledger
            {
                private readonly List<int> _entries = new();

                public void Add(int amount) => _entries.Add(amount);
                public void Remove(int amount) => _entries.Remove(amount);
                public void Clear() => _entries.Clear();
                public int Count() => _entries.Count;

                public int Classify(int a, int b, int c)
                {
                    int score = 0;
                    for (int i = 0; i < a; i++)
                    {
                        if (i % 2 == 0 && b > 0)
                        {
                            score += b;
                        }
                        else if (i % 3 == 0 || c > 0)
                        {
                            while (c > 0)
                            {
                                if (c % 5 == 0) { score--; }
                                else if (c % 7 == 0 && score > 10) { score -= 2; }
                                else { score++; }
                                c--;
                            }
                        }
                        else
                        {
                            switch (b)
                            {
                                case 1: score += 2; break;
                                case 2: score += 3; break;
                                default: score -= 1; break;
                            }
                        }
                    }
                    return score;
                }
            }
            """);
        Commit("2026-01-12", "Add ledger with a complex classifier");

        Write("App/Greeter.cs", """
            namespace App;

            // Greets people.
            public class Greeter
            {
                public string Hello(string name) => "Hello, " + name;
            }
            """);
        Commit("2026-01-19", "Comment the greeter");
    }

    [Fact]
    public async Task History_Resume_Html_And_Blame_OnARealRepository()
    {
        var output = Path.Combine(_root, "out", "history.csv");
        var paths = HistoryPaths.For(output);
        var options = new HistoryOptions { Repo = Repo, Solution = "App.slnx", Jobs = 2 };
        var progress = new StringWriter();

        // A recorded failure for the first commit: honoured until --retry-skipped.
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        HistoryRunner.AppendSkipped(paths.Skipped, "2026-01-05", _commits[0], new StepFailure("build", 1, "seeded"));

        var first = await HistoryRunner.RunAsync(options, output, progress, CancellationToken.None);
        Assert.True((first.Sampled, first.Known, first.Added, first.Skipped) == (3, 1, 2, 0), $"{first}\n{progress}");

        var (header, rows) = HistoryCsv.Read(output);
        Assert.Equal(SectionSnapshotAnalyzer.CsvHeader, header);
        int commit = Array.IndexOf(header, "commit"), clean = Array.IndexOf(header, "clean"), section = Array.IndexOf(header, "section");
        Assert.Equal(new[] { _commits[1], _commits[2] }, rows.Select(r => r[commit]).Distinct());
        Assert.All(rows, r => Assert.Equal("true", r[clean]));
        Assert.Contains(rows, r => r[section] == SectionSnapshotAnalyzer.SolutionRow);
        Assert.True(File.Exists(Path.Combine(paths.Logs, $"2026-01-12-{_commits[1][..7]}.log")));

        var retried = await HistoryRunner.RunAsync(options with { RetrySkipped = true, Jobs = 1 }, output, progress, CancellationToken.None);
        Assert.True((retried.Known, retried.Added) == (2, 1), $"{retried}\n{progress}");

        var resumed = await HistoryRunner.RunAsync(options, output, progress, CancellationToken.None);
        Assert.Equal((3, 3, 0, 0), (resumed.Sampled, resumed.Known, resumed.Added, resumed.Skipped));

        var html = Path.Combine(_root, "out", "history.html");
        HistoryReportHtml.Write(output, html);
        var page = File.ReadAllText(html);
        Assert.Contains("<polyline", page);
        Assert.Contains("3 commits, 2026-01-05 to 2026-01-19", page);
        Assert.DoesNotContain("seeded", page);   // the retried commit is recorded now

        var blame = await HistoryRunner.BlameAsync(options, _commits[0], _commits[2], bisect: false, progress, CancellationToken.None);
        Assert.True(blame.Scored == 3, progress.ToString());
        var culprit = Assert.Single(blame.Culprits);
        Assert.Equal(_commits[1], culprit.Commit);
        Assert.Equal("Add ledger with a complex classifier", culprit.Subject);
        Assert.True(culprit.SurfaceDelta > 0 || culprit.ImplementationDelta > 0);
        Assert.NotEmpty(culprit.Rules);

        // Every temporary worktree is gone.
        Assert.Single(Git("worktree", "list", "--porcelain").Split('\n'), l => l.StartsWith("worktree ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Blame_PolicyOnlyCommitAndUnscorableRange_DoNotAttributeSourceChanges()
    {
        Write("reforge.surface-score.json", """{"weights":{"methodCount":100}}""");
        Commit("2026-01-26", "Adjust method pricing");
        var options = new HistoryOptions { Repo = Repo, Solution = "App.slnx", Jobs = 1 };
        var progress = new StringWriter();
        var changed = await HistoryRunner.BlameAsync(options, _commits[^2], _commits[^1], false, progress, default);
        Assert.True(changed.Scored == 2, progress.ToString());
        Assert.Equal("policyChanged", changed.Status);
        Assert.Equal(_commits[^1], Assert.Single(changed.PolicyChanges).Commit);
        Assert.Null(changed.TotalDelta);
        Assert.Empty(changed.Culprits);

        var skipped = await HistoryRunner.BlameAsync(options with { Solution = "Missing.slnx" },
            _commits[^2], _commits[^1], false, progress, default);
        Assert.Equal(2, skipped.Skipped.Count);
        Assert.Equal("inconclusive", skipped.Status);
        Assert.Equal(2, skipped.ExitCode);
        Assert.Null(skipped.TotalDelta);
    }

    [Fact]
    public void InspectSolutionLegacy_IgnoresUnrelatedLegacyProjectsOutsideSolution()
    {
        var dir = Path.Combine(_root, "legacy-scope");
        Directory.CreateDirectory(Path.Combine(dir, "SdkApp"));
        Directory.CreateDirectory(Path.Combine(dir, "LegacySample"));
        File.WriteAllText(Path.Combine(dir, "SdkApp", "SdkApp.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(dir, "LegacySample", "LegacySample.csproj"),
            "<Project ToolsVersion=\"15.0\" xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"></Project>");
        File.WriteAllText(Path.Combine(dir, "LegacySample", "packages.config"), "<packages />");

        var sdkSln = Path.Combine(dir, "SdkOnly.slnx");
        File.WriteAllText(sdkSln, "<Solution><Project Path=\"SdkApp/SdkApp.csproj\" /></Solution>");
        Assert.Equal((false, false), HistoryRunner.InspectSolutionLegacy(sdkSln, dir));

        var mixedSln = Path.Combine(dir, "Mixed.slnx");
        File.WriteAllText(mixedSln, "<Solution><Project Path=\"SdkApp/SdkApp.csproj\" /><Project Path=\"LegacySample/LegacySample.csproj\" /></Solution>");
        Assert.Equal((true, true), HistoryRunner.InspectSolutionLegacy(mixedSln, dir));
    }

    [Fact]
    public async Task Blame_RejectsBaseOutsideFirstParentChain()
    {
        Git("checkout", "-q", "-b", "side", _commits[0]);
        Write("App/Side.cs", "namespace App; public class Side { }");
        Commit("2026-01-10", "Diverged branch commit");
        var sideSha = _commits[^1];
        Git("checkout", "-q", "main");

        var options = new HistoryOptions { Repo = Repo, Solution = "App.slnx", Jobs = 1 };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            HistoryRunner.BlameAsync(options, sideSha, _commits[2], bisect: false, new StringWriter(), CancellationToken.None));
        Assert.Contains("first-parent chain", ex.Message);
    }

    private void Write(string relative, string text) => File.WriteAllText(Path.Combine(Repo, relative), text);

    private void Commit(string day, string message)
    {
        Git("add", "-A");
        Git(new Dictionary<string, string> { ["GIT_AUTHOR_DATE"] = day + "T12:00:00+00:00", ["GIT_COMMITTER_DATE"] = day + "T12:00:00+00:00" },
            "-c", "user.name=Reforge Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false",
            "-c", $"core.hooksPath={Path.Combine(_root, "nohooks")}", "commit", "-q", "-m", message);
        _commits.Add(Git("rev-parse", "HEAD").Trim());
    }

    private string Git(params string[] args) => Git(new Dictionary<string, string>(), args);

    private string Git(Dictionary<string, string> env, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = Repo,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var (k, v) in env) psi.Environment[k] = v;
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(" ", args)}: {stderr}");
        return stdout.Result;
    }

    public void Dispose()
    {
        try { HistoryRunner.DeleteTree(_root); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
