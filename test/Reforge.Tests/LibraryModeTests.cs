using System.Text.Json;
using Reforge.Commands;

namespace Reforge.Tests;

/// <summary>
/// Library mode: <c>exportedUnusedExternally</c> is not charged, anywhere it is read, and nothing
/// else moves. Application mode stays the default.
/// </summary>
[Collection("SampleSolution")]
public class LibraryModeTests
{
    private readonly SampleSolutionFixture _fixture;

    public LibraryModeTests(SampleSolutionFixture fixture) => _fixture = fixture;

    private async Task<ScoreReport> ScoreAsync(bool library)
    {
        var config = SurfaceScoreConfig.Default();
        config.LibraryMode = library;
        var engine = new SurfaceScoreEngine(config, LocationHelper.GetSolutionDirectory(_fixture.Solution));
        return await engine.ScoreAsync(_fixture.Solution, CancellationToken.None);
    }

    [Fact]
    public void ApplicationModeIsTheDefault()
    {
        Assert.False(SurfaceScoreConfig.Default().LibraryMode);
        Assert.False(new ScoreReport().LibraryMode);
    }

    [Fact]
    public async Task LibraryMode_DropsTheUnusedSurcharge_AndNothingElseOnTheSurface()
    {
        var application = await ScoreAsync(library: false);
        var library = await ScoreAsync(library: true);

        Assert.True(application.ByRule.GetValueOrDefault("exportedUnusedExternally") > 0);
        Assert.False(library.ByRule.ContainsKey("exportedUnusedExternally"));
        Assert.True(library.LibraryMode);

        // actionDispatcher prices each folded arm at what its method would pay as surface, which
        // includes the surcharge; every other rule is untouched.
        foreach (var (rule, points) in application.ByRule)
        {
            if (rule is "exportedUnusedExternally" or "actionDispatcher") continue;
            Assert.Equal(points, library.ByRule.GetValueOrDefault(rule));
        }
        Assert.True(library.ByRule.GetValueOrDefault("actionDispatcher") <= application.ByRule.GetValueOrDefault("actionDispatcher"));
        Assert.Equal(library.SurfaceTotal + library.ImplementationShapeTotal, library.Total);
    }

    /// <summary>
    /// Folding public reads behind one selector must still cost more than keeping them. In
    /// application mode each read pays the surcharge and so does each folded arm; library mode has
    /// to drop it from both sides or the fold gets cheaper.
    /// </summary>
    [Theory]
    [InlineData("WideReadCollapse")]
    [InlineData("ReadSelectorInlineArms")]
    [InlineData("ReadSelectorDelegating")]
    [InlineData("WriteSelectorInlineArms")]
    public async Task LibraryMode_KeepsFoldingMethodsIntoADispatcherFromPaying(string pair)
    {
        var root = Path.Combine(SampleSolutionFixture.FindRepoRoot(AppContext.BaseDirectory), "test", "ScoringCorpus", "Pairs", pair);
        var config = SurfaceScoreConfig.Default();
        config.LibraryMode = true;
        int before = (await IsolatedVariantScorer.ScoreAsync(Path.Combine(root, "before", "Code.cs"), "Corpus.Main", root, config)).Total;
        int after = (await IsolatedVariantScorer.ScoreAsync(Path.Combine(root, "after", "Code.cs"), "Corpus.Main", root, config)).Total;
        Assert.True(after > before, $"{pair}: folded {after} <= separate {before}");
    }

    [Fact]
    public void ConfigFile_TurnsItOn()
    {
        var dir = Path.Combine(Path.GetTempPath(), "reforge-library-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, SurfaceScoreConfig.DefaultFileName);
            File.WriteAllText(path, """{ "libraryMode": true }""");
            var config = SurfaceScoreConfig.LoadOrDefault(null, dir, out var loadedFrom);
            Assert.Equal(path, loadedFrom);
            Assert.True(config.LibraryMode);
            Assert.Null(config.UnreadConfigKeysWarning());
            // The weight itself is untouched: the mode is a switch, not an override a user has to undo.
            Assert.Equal(SurfaceScoreConfig.Default().Weight("exportedUnusedExternally"), config.Weight("exportedUnusedExternally"));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Json_CarriesLibraryMode_OnlyWhenOn()
    {
        Assert.False(Json(new ScoreReport()).RootElement.TryGetProperty("libraryMode", out _));
        Assert.True(Json(new ScoreReport { LibraryMode = true }).RootElement.GetProperty("libraryMode").GetBoolean());
    }

    [Theory]
    [InlineData("""{ "total": 10 }""", false, false)]
    [InlineData("""{ "total": 10, "libraryMode": true }""", true, false)]
    [InlineData("""{ "total": 10 }""", true, true)]
    [InlineData("""{ "total": 10, "libraryMode": true }""", false, true)]
    public void ABaselineFromTheOtherMode_IsNotCompared(string baseline, bool libraryNow, bool refused)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, baseline);
            var message = SurfaceScoreBaseline.ModeMismatch(path, libraryNow);
            Assert.Equal(refused, message is not null);
            if (refused) Assert.Contains(libraryNow ? "library mode" : "application mode", message);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TheCommandOffersTheFlag()
    {
        var command = CommandRegistry.CreateAll(new CommandOptions(
                new System.CommandLine.Option<string?>("--solution"),
                new System.CommandLine.Option<OutputFormat>("--format"),
                new System.CommandLine.Option<int?>("--limit")))
            .Single(c => c.Name == "surface-score");
        Assert.Contains(command.Options, o => o.Name == "--library");
    }

    private static JsonDocument Json(ScoreReport report)
    {
        var original = Console.Out;
        var sw = new StringWriter();
        Console.SetOut(sw);
        try { SurfaceScoreCommand.WriteJson(report, null, 10, 25, null); }
        finally { Console.SetOut(original); }
        return JsonDocument.Parse(sw.ToString());
    }
}
