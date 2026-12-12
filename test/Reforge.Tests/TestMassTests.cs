namespace Reforge.Tests;

/// <summary>
/// The test-mass column (#37): size of each section's test corpus, attributed by project reference.
/// The sample solution carries four test projects on purpose: one referencing a single section, one
/// referencing two with a name that breaks the tie, one referencing two with a name that doesn't,
/// and one whose name merely CONTAINS a section name without naming it.
/// </summary>
[Collection("SampleSolution")]
public class TestMassTests
{
    private readonly SampleSolutionFixture _fixture;
    public TestMassTests(SampleSolutionFixture fixture) => _fixture = fixture;

    private async Task<ScoreReport> Score()
    {
        var engine = new SurfaceScoreEngine(
            SurfaceScoreConfig.Default(), LocationHelper.GetSolutionDirectory(_fixture.Solution));
        return await engine.ScoreAsync(_fixture.Solution, CancellationToken.None);
    }

    [Fact]
    public async Task TestProject_IsAttributedByReference_NotByItsOwnName()
    {
        var report = await Score();

        // SampleSolution.Camp.Tests references SampleSolution.Camp and nothing else.
        var camp = report.TestsBySection["Camp"];
        Assert.Equal(1, camp.Projects);
        Assert.Equal(1, camp.Files);
        Assert.True(camp.Loc > 0);
        // Ratio against the section's own production LOC, which is what makes two sections
        // comparable — raw test LOC scales with section size.
        Assert.Equal(
            (int)Math.Round(camp.Loc * 100.0 / report.MetricsBySection["Camp"].LocProd),
            camp.LocVsProdPercent);
    }

    [Fact]
    public async Task AmbiguousReferences_AreBrokenByTheProjectName()
    {
        var report = await Score();

        // SampleSolution.Lodge.IntegrationTests references Lodge AND Camp. Its name names Lodge.
        Assert.Equal(1, report.TestsBySection["Lodge"].Projects);
        // ...and the Camp column does not also count it: attribution is one section per project.
        Assert.Equal(1, report.TestsBySection["Camp"].Projects);
    }

    [Fact]
    public async Task UnattributableProject_IsInTheRollupAndNoSection_WithADiagnostic()
    {
        var report = await Score();

        Assert.Contains("SampleSolution.Bridge.Tests", report.UnattributedTestProjects);
        Assert.Contains(report.Diagnostics,
            d => d.Code == "unattributedTestProject" && d.Message.Contains("SampleSolution.Bridge.Tests"));

        // The rollup counts all four; the sections account for two. An unattributed project is
        // reported as missing from the columns rather than assigned to a section it doesn't test.
        Assert.Equal(4, report.Tests.Projects);
        Assert.Equal(2, report.TestsBySection.Values.Sum(t => t.Projects));
        Assert.True(report.Tests.Loc > report.TestsBySection.Values.Sum(t => t.Loc));
    }

    [Fact]
    public async Task BuildIntermediates_AreNotTestCode()
    {
        var report = await Score();

        // Each sample test project has exactly one hand-written file. The SDK adds AssemblyInfo and
        // GlobalUsings under obj/, which a document walk sees and a symbol walk doesn't.
        Assert.Equal(4, report.Tests.Files);
    }

    [Fact]
    public async Task ContainingASectionName_IsNotNamingIt()
    {
        var report = await Score();

        // SampleSolution.Campus.Tests references Camp and Lodge, and "Campus" contains "Camp". The
        // tie-break matches whole dotted segments, so it declines rather than handing one section
        // another's entire test corpus.
        Assert.Contains("SampleSolution.Campus.Tests", report.UnattributedTestProjects);
        Assert.Equal(1, report.TestsBySection["Camp"].Projects);
    }

    // ---------------- Layered repos: what the test names decides ----------------

    private const string Shared = "namespace Shop.Shared { public static class Guard { public static int NotNegative(int v) => v < 0 ? 0 : v; } }";
    private const string Ordering = """
        namespace Shop.Ordering
        {
            public class Order { public int Qty { get; private set; } public void Add(int n) => Qty += Shop.Shared.Guard.NotNegative(n); }
            public class OrderService { public Order Place(int n) { var order = new Order(); order.Add(n); return order; } }
        }
        """;

    private static Task<ScoreReport> ScoreLayered(string testName, string testSource) => AdhocProjects.ScoreAsync(
        new AdhocProject("Shop.Shared", Shared, []),
        new AdhocProject("Shop.Ordering", Ordering, ["Shop.Shared"]),
        new AdhocProject(testName, testSource, ["Shop.Shared", "Shop.Ordering"]));

    [Fact]
    public async Task ANameThatNamesNoSection_IsAttributedToTheSectionItsSourceNamesMost()
    {
        var report = await ScoreLayered("Shop.Acceptance.Tests", """
            namespace Shop.Acceptance.Tests
            {
                public class OrderTests
                {
                    public int PlacesAnOrder() => new Shop.Ordering.OrderService().Place(2).Qty;
                    public int AddsToAnOrder() { var order = new Shop.Ordering.Order(); order.Add(3); return order.Qty; }
                    public int GuardsNegatives() => Shop.Shared.Guard.NotNegative(-1);
                }
            }
            """);

        Assert.DoesNotContain("Shop.Acceptance.Tests", report.UnattributedTestProjects);
        Assert.Equal(1, report.TestsBySection["Ordering"].Projects);
        Assert.False(report.TestsBySection.ContainsKey("Shared"));
    }

    [Fact]
    public async Task GeneratedSibling_ChangesNeitherTestMassNorAttribution()
    {
        const string Handwritten = """
            namespace Xunit { public sealed class FactAttribute : System.Attribute { } }
            namespace Shop.Acceptance.Tests
            {
                public class OrderTests
                {
                    [Xunit.Fact]
                    public void PlacesAnOrder() => new Shop.Ordering.OrderService().Place(2);
                }
            }

            """;
        const string Generated = """
            [System.CodeDom.Compiler.GeneratedCode("fixtures", "1")]
            public class GeneratedTests
            {
                [Xunit.Fact]
                public void GuardsNumbers()
                {
                    Shop.Shared.Guard.NotNegative(-1);
                    Shop.Shared.Guard.NotNegative(-2);
                }
            }
            """;
        var before = await ScoreLayered("Shop.Acceptance.Tests", Handwritten);
        var after = await ScoreLayered("Shop.Acceptance.Tests", Handwritten + Generated);

        Assert.Equal(1, before.Tests.Methods);
        Assert.Equal(before.Tests, after.Tests);
        Assert.Equal(before.TestsBySection["Ordering"], after.TestsBySection["Ordering"]);
        Assert.False(after.TestsBySection.ContainsKey("Shared"));
        var beforeTokens = Assert.IsType<TokenCensus>(before.Tokens);
        var afterTokens = Assert.IsType<TokenCensus>(after.Tokens);
        Assert.Equal(beforeTokens.BySection["Ordering"].Tests, afterTokens.BySection["Ordering"].Tests);
    }

    [Theory]
    [InlineData("public int Both() => Shop.Shared.Guard.NotNegative(new Shop.Ordering.Order().Qty);")]  // Guard, NotNegative vs Order, Qty
    [InlineData("public void Neither() { }")]
    public async Task ATieOrNothingNamed_StaysUnattributed(string member)
    {
        var report = await ScoreLayered("Shop.Bridge.Tests",
            $$"""namespace Shop.Bridge.Tests { public class BridgeTests { {{member}} } }""");

        Assert.Contains("Shop.Bridge.Tests", report.UnattributedTestProjects);
        Assert.Empty(report.TestsBySection);
    }

    [Fact]
    public async Task TestMass_ScoresNothing()
    {
        var report = await Score();

        Assert.True(report.Tests.Loc > 0);
        Assert.Equal(report.SurfaceTotal + report.ImplementationShapeTotal, report.Total);
        Assert.DoesNotContain(report.ByRule.Keys, k => k.Contains("test", StringComparison.OrdinalIgnoreCase));
    }
}
