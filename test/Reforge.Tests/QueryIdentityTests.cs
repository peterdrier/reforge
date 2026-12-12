using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using Reforge.Commands;

namespace Reforge.Tests;

public class QueryIdentityTests
{
    private static Solution Add(Solution solution, string project, string source, string? target = null,
        MetadataReference? reference = null)
    {
        var id = ProjectId.CreateNewId();
        var directory = Path.GetFullPath(project);
        return solution.AddProject(ProjectInfo.Create(id, VersionStamp.Create(),
                project + target, project, LanguageNames.CSharp, filePath: Path.Combine(directory, project + ".csproj")))
            .AddMetadataReference(id, reference ?? MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
            .AddDocument(DocumentId.CreateNewId(id), "Page.cs", SourceText.From(source),
                filePath: Path.Combine(directory, "Page.cs"));
    }

    private static MetadataReference Reference(string name, string source, params MetadataReference[] references)
    {
        var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var buffer = new MemoryStream();
        var result = compilation.Emit(buffer);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return MetadataReference.CreateFromImage(buffer.ToArray());
    }

    [Theory]
    [InlineData("netstandard", "System.Runtime")]
    [InlineData("System.Runtime", "netstandard")]
    public async Task MixedFrameworks_SearchEveryCoreLibraryWithoutReportingFalseAmbiguity(string first, string second)
    {
        // Model two reference packs in memory without requiring older SDKs on CI.
        const string core = """
            namespace System
            {
                public class Object {}
                public class ValueType {}
                public struct Void {}
                public struct Boolean {}
                public struct Int32 {}
                public class String {}
                public class Enum : ValueType {}
                public class Attribute {}
                public enum AttributeTargets { All = 32767 }
                public class AttributeUsageAttribute : Attribute
                {
                    public AttributeUsageAttribute(AttributeTargets targets) {}
                    public bool AllowMultiple { get; set; }
                    public bool Inherited { get; set; }
                }
                public interface IDisposable { void Dispose(); }
                public class Exception {}
                public struct DateTime { public static DateTime UtcNow => default; }
            }
            """;
        using var workspace = new AdhocWorkspace();
        var one = Add(workspace.CurrentSolution, "Alpha",
            "public class A : System.IDisposable { public void Dispose() {} }", reference: Reference(first, core));
        var both = Add(one, "Beta",
            "public class B : System.IDisposable { public void Dispose() {} }", reference: Reference(second, core));
        var type = Assert.IsAssignableFrom<INamedTypeSymbol>(Assert.Single(await SymbolResolver.ResolveAsync(both, "IDisposable")));
        Assert.Single(await SymbolResolver.ResolveAsync(both, "System.Exception"));
        Assert.Single(await SymbolResolver.ResolveAsync(both, "DateTime.UtcNow"));
        var implementations = await SymbolResolver.FindRelatedTypesAsync(both, type, "IDisposable",
            view => SymbolFinder.FindImplementationsAsync(view, both));
        Assert.Equal(new[] { "A", "B" }, implementations.Select(t => t.Name).Order());
        var selected = Assert.Single(await SymbolResolver.ResolveAsync(both, "System.Runtime::System.IDisposable"));
        Assert.Equal("System.Runtime", selected.ContainingAssembly.Name);
    }

    [Fact]
    public async Task UnrelatedMetadataAssemblies_CanBeDisambiguatedByTheDisplayedName()
    {
        using var workspace = new AdhocWorkspace();
        var framework = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        const string source = "namespace Common; public class Page {}";
        var solution = Add(workspace.CurrentSolution, "App", "");
        var id = solution.ProjectIds.Single();
        solution = solution.AddMetadataReference(id, Reference("Lib.One", source, framework))
            .AddMetadataReference(id, Reference("Lib.Two", source, framework));
        var error = Assert.IsType<SymbolResolution.Ambiguous>(
            await SymbolResolution.ResolveOrExplainAsync(solution, "Common.Page"));
        Assert.DoesNotContain("(:)", error.Message);
        Assert.Equal(2, error.Candidates.Count);
        foreach (var candidate in error.Details)
        {
            var name = $"{candidate.Project}::{candidate.Symbol}";
            Assert.Contains(name, error.Message);
            Assert.Equal(candidate.Project, Assert.Single(await SymbolResolver.ResolveAsync(solution, name)).ContainingAssembly.Name);
        }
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
    public async Task GlobalNamesAndExplicitImplementations_AreResolvableWithoutAProjectPrefix()
    {
        using var workspace = new AdhocWorkspace();
        var solution = Add(workspace.CurrentSolution, "App", """
            namespace Demo;
            public interface IPage { int Size { get; } void Show(); }
            public class Page : IPage
            {
                int IPage.Size => 1;
                void IPage.Show() {}
            }
            """);
        Assert.Single(await SymbolResolver.ResolveAsync(solution, "global::Demo.Page"));
        Assert.Empty(await SymbolResolver.ResolveAsync(solution, "global::Page"));
        Assert.Single(await SymbolResolver.ResolveAsync(solution, "App::global::Demo.Page"));
        Assert.Single(await SymbolResolver.ResolveAsync(solution, "Demo.Page.Demo.IPage.Show"));
        Assert.Single(await SymbolResolver.ResolveAsync(solution, "Demo.Page.Demo.IPage.Size"));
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
