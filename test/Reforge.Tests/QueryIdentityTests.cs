using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Reforge.Commands;

namespace Reforge.Tests;

public class QueryIdentityTests
{
    private static Solution Add(Solution solution, string project, string source, string? target = null)
    {
        var id = ProjectId.CreateNewId();
        var directory = Path.GetFullPath(project);
        return solution.AddProject(ProjectInfo.Create(id, VersionStamp.Create(),
                project + target, project, LanguageNames.CSharp, filePath: Path.Combine(directory, project + ".csproj")))
            .AddMetadataReference(id, MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
            .AddDocument(DocumentId.CreateNewId(id), "Page.cs", SourceText.From(source),
                filePath: Path.Combine(directory, "Page.cs"));
    }

    [Theory]
    [InlineData("Alpha", "Beta")]
    [InlineData("Beta", "Alpha")]
    public async Task SameNamedTypes_RequireAProjectAndListSourcePaths(string first, string second)
    {
        using var workspace = new AdhocWorkspace();
        const string source = "namespace Common; public class Page { public void Show() {} }";
        var solution = Add(Add(workspace.CurrentSolution, first, source), second, source);
        var ambiguous = Assert.IsType<SymbolResolution.Ambiguous>(
            await SymbolResolution.ResolveOrExplainAsync(solution, "Common.Page"));
        Assert.Equal(2, ambiguous.Candidates.Count);
        Assert.Contains("Alpha/Page.cs", ambiguous.Message);
        Assert.Contains("Beta/Page.cs", ambiguous.Message);
        Assert.IsType<TransformRefusal>(await RenameCommand.PlanAsync(solution, "Common.Page", "NewPage", default));
        Assert.Equal(2, (await SymbolResolver.ResolveAsync(solution, "Common.Page.Show")).Count);
        var selected = Assert.Single(await SymbolResolver.ResolveAsync(solution, "Beta::Common.Page.Show"));
        Assert.Equal("Beta", selected.ContainingAssembly.Name);
        var path = ambiguous.Details.Single(d => d.Project.EndsWith("Beta.csproj", StringComparison.Ordinal)).Project;
        Assert.Single(await SymbolResolver.ResolveAsync(solution, path + "::Common.Page"));
    }

    [Fact]
    public async Task SharedMultiTargetDeclaration_IsOneCandidate()
    {
        using var workspace = new AdhocWorkspace();
        var one = Add(workspace.CurrentSolution, "App", "public class Page {}", "(net9.0)");
        var two = Add(one, "App", "public class Page {}", "(net10.0)");
        Assert.Single(await SymbolResolver.ResolveAsync(two, "Page"));
    }

    [Fact]
    public async Task DistinctTargetSpecificDeclarations_AreSeparateCandidates()
    {
        using var workspace = new AdhocWorkspace();
        var one = Add(workspace.CurrentSolution, "App", "public class Page {}", "(net9.0)");
        var two = Add(one, "App", "public class Page {}", "(net10.0)");
        var other = two.Projects.Last().DocumentIds.Single();
        two = two.WithDocumentFilePath(other, Path.GetFullPath("App/Other.cs"));
        Assert.Equal(2, (await SymbolResolver.ResolveAsync(two, "Page")).Count);
    }

    [Fact]
    public async Task Inventory_FollowsImmutableSnapshot()
    {
        using var workspace = new AdhocWorkspace();
        var one = Add(workspace.CurrentSolution, "App", "public class Page {}");
        var first = SymbolResolver.InventoryAsync(one);
        await SymbolResolution.ResolveOrExplainAsync(one, "Missing");
        Assert.Same(first, SymbolResolver.InventoryAsync(one));
        var two = one.WithDocumentText(one.Projects.Single().DocumentIds.Single(), SourceText.From("public class Updated {}"));
        Assert.NotSame(first, SymbolResolver.InventoryAsync(two));
        Assert.Empty(await SymbolResolver.ResolveAsync(two, "Page"));
        Assert.Single(await SymbolResolver.ResolveAsync(two, "Updated"));
    }

    [Fact]
    public async Task NamespaceFilter_PreservesCrossNamespaceRiskEvidence()
    {
        using var workspace = new AdhocWorkspace();
        var solution = Add(workspace.CurrentSolution, "App", """
            namespace Logic
            {
                public class Job
                {
                    public void A() { }
                    public void B() { }
                    public void C() { }
                    public void D() { }
                    public void E() { }
                }
            }
            namespace Client { public class Uses { public Uses(Logic.Job j) {} } }
            """);
        var full = Assert.Single(await CodeHealthAnalyzer.AnalyzeAsync(solution, null, default));
        var filtered = Assert.Single(await CodeHealthAnalyzer.AnalyzeAsync(solution, "Logic", default));
        Assert.Equal(1, filtered.DependentCount);
        Assert.Equal(full, filtered);
        Assert.Empty(await CodeHealthAnalyzer.AnalyzeAsync(solution, "Client", default));
    }
}
