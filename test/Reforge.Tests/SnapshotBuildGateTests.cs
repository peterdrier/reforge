namespace Reforge.Tests;

/// <summary>
/// Load health as part of the scoring gate: which projects a solution file lists, how a load
/// failure reads at refusal, and the build columns a snapshot row carries.
/// </summary>
public class SolutionLoadTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "reforge-load-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void ListedProjects_Sln_KeepsCsprojOnly_AndReadsBackslashPaths()
    {
        var dir = TempDir();
        try
        {
            var sln = Path.Combine(dir, "Old.sln");
            File.WriteAllText(sln, """
                Microsoft Visual Studio Solution File, Format Version 12.00
                Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Web", "src\Web\Web.csproj", "{11111111-1111-1111-1111-111111111111}"
                EndProject
                Project("{2150E333-8FDC-42A3-9474-1A3956D46DE8}") = "Solution Items", "Solution Items", "{22222222-2222-2222-2222-222222222222}"
                EndProject
                Project("{F184B08F-C81C-45F6-A57F-5ABD9991F28F}") = "Legacy", "src\Legacy\Legacy.vbproj", "{33333333-3333-3333-3333-333333333333}"
                EndProject
                Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "Core", "src\Core\Core.csproj", "{44444444-4444-4444-4444-444444444444}"
                EndProject
                """.Replace("\n", "\r\n"));

            var listed = BuildInspector.ListedProjects(sln)!;

            Assert.Equal(
                new[] { Path.Combine(dir, "src", "Web", "Web.csproj"), Path.Combine(dir, "src", "Core", "Core.csproj") },
                listed);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ListedProjects_Slnx_ReadsProjectsInsideFolders()
    {
        var dir = TempDir();
        try
        {
            var slnx = Path.Combine(dir, "New.slnx");
            File.WriteAllText(slnx, """
                <Solution>
                  <Folder Name="/src/"><Project Path="src/A/A.csproj" /></Folder>
                  <Project Path="B/B.csproj" />
                </Solution>
                """);

            Assert.Equal(2, BuildInspector.ListedProjects(slnx)!.Count);
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>A filter's project paths are relative to the solution it filters, not to the filter file.</summary>
    [Fact]
    public void ListedProjects_Slnf_ResolvesAgainstTheFilteredSolution()
    {
        var dir = TempDir();
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "filters"));
            var slnf = Path.Combine(dir, "filters", "Core.slnf");
            File.WriteAllText(slnf, """
                { "solution": { "path": "..\\All.sln", "projects": [ "src\\Core\\Core.csproj" ] } }
                """);

            Assert.Equal(new[] { Path.Combine(dir, "src", "Core", "Core.csproj") }, BuildInspector.ListedProjects(slnf));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ListedProjects_AnythingElse_IsUnknown() =>
        Assert.Null(BuildInspector.ListedProjects("/somewhere/App.csproj"));

    [Fact]
    public void LoadComplete_NeedsNoFailuresAndEveryListedProject()
    {
        Assert.True(new BuildHealth(false, 0, 0, false) { ProjectsLoaded = 3, ProjectsTotal = 3 }.LoadComplete);
        Assert.False(new BuildHealth(true, 0, 0, false) { ProjectsLoaded = 2, ProjectsTotal = 3 }.LoadComplete);
        Assert.False(new BuildHealth(true, 0, 0, false) { LoadFailures = 1, ProjectsLoaded = 3, ProjectsTotal = 3 }.LoadComplete);
    }

    /// <summary>
    /// A load failure with zero compile errors still refuses, and the refusal says the load failed
    /// rather than claiming the solution "did not compile" with 0 errors.
    /// </summary>
    [Fact]
    public void Refuse_OnALoadFailure_NamesTheLoadAndListsItsMessage()
    {
        var health = new BuildHealth(Degraded: true, CompilationErrorCount: 0, UnresolvedReferenceCount: 0, AppearsUnbuilt: false)
        {
            LoadFailures = 1,
            LoadFailureMessages = new[] { "Project file not found: 'Missing.csproj'" },
            ProjectsLoaded = 1,
            ProjectsTotal = 2
        };
        var stderr = new StringWriter();

        var exit = DegradedBuildGate.Refuse(health, "snapshot", stderr);
        var text = stderr.ToString();

        Assert.Equal(DegradedBuildGate.DegradedExitCode, exit);
        Assert.StartsWith("ERROR: Solution did not load cleanly", text, StringComparison.Ordinal);
        Assert.Contains("1 of 2 listed projects loaded", text, StringComparison.Ordinal);
        Assert.Contains("load  Project file not found: 'Missing.csproj'", text, StringComparison.Ordinal);
        Assert.DoesNotContain("surface-score", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Refuse_CapsTheLoadFailureList()
    {
        var health = new BuildHealth(true, 0, 0, false)
        {
            LoadFailures = 13,
            LoadFailureMessages = Enumerable.Range(1, 13).Select(i => $"failure {i}").ToList(),
            ProjectsTotal = 13
        };
        var stderr = new StringWriter();

        DegradedBuildGate.Refuse(health, "snapshot", stderr);

        Assert.Contains("failure 10", stderr.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("failure 11", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("(+3 more load failures)", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void PlainSnapshot_AppendRefusesAFileWithAnotherHeader()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "commit_date,commit,solution,loc_prod\n2026-01-01,abc,x.slnx,1\n");
            var ex = Assert.Throws<InvalidDataException>(() => Commands.SnapshotCommand.CheckAppendHeader(path, Commands.SnapshotCommand.CsvHeader));
            Assert.Contains("header does not match", ex.Message, StringComparison.Ordinal);
            Assert.True(Commands.SnapshotCommand.CheckAppendHeader(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), Commands.SnapshotCommand.CsvHeader));
        }
        finally { File.Delete(path); }
    }
}

[Collection("SampleSolution")]
public class SnapshotBuildColumnsTests
{
    private readonly SampleSolutionFixture _fixture;
    public SnapshotBuildColumnsTests(SampleSolutionFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Inspect_TheSampleLoadsEveryListedProject()
    {
        var health = await BuildInspector.InspectAsync(_fixture.Solution, 25, CancellationToken.None);

        Assert.False(health.Degraded);
        Assert.True(health.LoadComplete);
        Assert.Equal(BuildInspector.ListedProjects(_fixture.Solution.FilePath!)!.Count, health.ProjectsTotal);
        Assert.True(health.ProjectsTotal > 1);
        Assert.Equal(health.ProjectsTotal, health.ProjectsLoaded);
    }

    [Fact]
    public async Task SectionRows_OnACleanBuild_AreClean()
    {
        var rows = await SectionSnapshotAnalyzer.AnalyzeAsync(_fixture.Solution, null, CancellationToken.None, score: false);

        Assert.All(rows, r =>
        {
            Assert.True(r.Clean);
            Assert.Equal(0, r.CompileErrors);
            Assert.Equal(0, r.UnresolvedRefs);
            Assert.Equal(r.ProjectsTotal, r.ProjectsLoaded);
        });
        var csv = SectionSnapshotAnalyzer.ToCsv(rows, header: true).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var clean = Array.IndexOf(SectionSnapshotAnalyzer.CsvHeader, "clean");
        Assert.True(clean > 0);
        Assert.Equal("true", csv[1].Split(',')[clean]);
    }

    /// <summary>
    /// Under --allow-degraded the rows are still written, and every one of them says so, so a
    /// history file can be filtered on the column rather than trusted.
    /// </summary>
    [Fact]
    public async Task SectionRows_UnderADegradedBuild_CarryItsCountsAndCleanFalse()
    {
        var degraded = new BuildHealth(true, 40, 31, false) { LoadFailures = 1, ProjectsLoaded = 3, ProjectsTotal = 4 };

        var rows = await SectionSnapshotAnalyzer.AnalyzeAsync(_fixture.Solution, null, CancellationToken.None, score: false, buildHealth: degraded);

        Assert.All(rows, r =>
        {
            Assert.False(r.Clean);
            Assert.Equal((1, 3, 4, 40, 31), (r.LoadFailures, r.ProjectsLoaded, r.ProjectsTotal, r.CompileErrors, r.UnresolvedRefs));
        });
        var line = SectionSnapshotAnalyzer.ToCsv(rows, header: false).Split('\n')[0].Split(',');
        Assert.Equal("false", line[Array.IndexOf(SectionSnapshotAnalyzer.CsvHeader, "clean")]);
        Assert.Equal("40", line[Array.IndexOf(SectionSnapshotAnalyzer.CsvHeader, "compile_errors")]);
    }

    [Fact]
    public async Task PlainRow_CarriesTheBuildColumns_OneCellPerHeader()
    {
        var degraded = new BuildHealth(true, 5, 2, false) { ProjectsLoaded = 4, ProjectsTotal = 4 };
        var (record, _, _) = await SnapshotAnalyzer.AnalyzeAsync(_fixture.Solution, CancellationToken.None, degraded);
        var path = Path.Combine(Path.GetTempPath(), "reforge-plain-" + Guid.NewGuid().ToString("N") + ".csv");
        try
        {
            Commands.SnapshotCommand.AppendCsv(record, path);
            var lines = File.ReadAllLines(path);
            var header = Commands.SnapshotCommand.CsvHeader;
            Assert.Equal(string.Join(",", header), lines[0]);
            var cells = lines[1].Split(',');
            Assert.Equal(header.Length, cells.Length);
            Assert.Equal("false", cells[Array.IndexOf(header, "clean")]);
            Assert.Equal("5", cells[Array.IndexOf(header, "compile_errors")]);
            Assert.Equal("2", cells[Array.IndexOf(header, "unresolved_refs")]);
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// A comma-decimal culture must not leak into any CSV reforge writes: "1,5" would split one
    /// cell into two and shift every later column. Covers all three writers: plain
    /// <c>snapshot --append</c>, <c>snapshot --by-assembly</c> to stdout, and
    /// <c>snapshot --by-assembly --append</c>, with every fractional column set.
    /// </summary>
    [Theory]
    [InlineData("de-DE")]
    [InlineData("es-ES")]
    public async Task CsvRows_UnderACommaDecimalCulture_UseInvariantDecimals(string culture)
    {
        var health = new BuildHealth(true, 0, 0, false) { ProjectsLoaded = 4, ProjectsTotal = 4 };
        var (analyzed, _, _) = await SnapshotAnalyzer.AnalyzeAsync(_fixture.Solution, CancellationToken.None, health);
        var record = analyzed with { AvgReach = 1.5, CoreSizePct = 0.25, AvgFanOut = 2.5, AvgCyclomatic = 3.5, AvgClassLoc = 1234.5, LocProd = 12345 };
        var sections = (await SectionSnapshotAnalyzer.AnalyzeAsync(_fixture.Solution, null, CancellationToken.None, score: false, buildHealth: health))
            .Select(r => r with { CognitiveAvg = 1.5, CyclomaticAvg = 2.5, TestMethodsPerClass = 3.25, TestTokenRatio = 0.5, LocProd = 12345 }).ToList();
        var plainPath = Path.Combine(Path.GetTempPath(), "reforge-culture-" + Guid.NewGuid().ToString("N") + ".csv");
        var sectionPath = Path.Combine(Path.GetTempPath(), "reforge-culture-" + Guid.NewGuid().ToString("N") + ".csv");
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo(culture);
            Assert.Equal(",", System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator);

            Commands.SnapshotCommand.AppendCsv(record, plainPath);
            var header = Commands.SnapshotCommand.CsvHeader;
            var cells = File.ReadAllLines(plainPath)[1].Split(',');
            Assert.Equal(header.Length, cells.Length);
            string Plain(string column) => cells[Array.IndexOf(header, column)];
            Assert.Equal(("1.500", "0.250000", "2.500", "3.500", "1234.5", "12345"),
                (Plain("avg_reach"), Plain("core_size_pct"), Plain("avg_fanout"), Plain("avg_cyclomatic"), Plain("avg_class_loc"), Plain("loc_prod")));

            var sectionHeader = SectionSnapshotAnalyzer.CsvHeader;
            SectionSnapshotAnalyzer.AppendCsv(sections, sectionPath);
            var appended = File.ReadAllLines(sectionPath);
            Assert.Equal(sections.Count + 1, appended.Length);
            var stdout = SectionSnapshotAnalyzer.ToCsv(sections, header: true).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();
            Assert.Equal(appended, stdout);
            var line = appended[1].Split(',');
            Assert.Equal(sectionHeader.Length, line.Length);
            string Section(string column) => line[Array.IndexOf(sectionHeader, column)];
            Assert.Equal(("1.50", "2.50", "3.250", "0.500", "12345"),
                (Section("cognitive_avg"), Section("cyclomatic_avg"), Section("test_methods_per_class"), Section("test_token_ratio"), Section("loc_prod")));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = saved;
            File.Delete(plainPath);
            File.Delete(sectionPath);
        }
    }
}
