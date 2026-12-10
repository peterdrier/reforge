using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Reforge.Tests;

/// <summary>
/// <see cref="SolutionClassifier.IsTestProject"/>: the project file's declaration and test framework
/// packages, then whole test words in the name or a test directory. Every pass that splits
/// production from tests must agree with it, or a project is scored by one and counted as test
/// mass by another.
/// </summary>
public sealed class TestProjectDetectionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("reforge-testdetect-").FullName;
    private readonly AdhocWorkspace _workspace = new();

    public void Dispose()
    {
        _workspace.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("App.Tests")]
    [InlineData("App.Test")]
    [InlineData("App.UnitTests")]
    [InlineData("App.IntegrationTests")]
    [InlineData("App.FunctionalTests")]
    [InlineData("SampleSolution.Lodge.IntegrationTests")]
    [InlineData("Tests")]
    [InlineData("Test")]
    [InlineData("TestProject")]
    [InlineData("App.TestHelpers")]
    [InlineData("App.Specs")]
    [InlineData("App.UnitSpecs")]
    [InlineData("app.tests")]
    [InlineData("APP.TESTS")]
    [InlineData("App.Tests(net8.0)")]   // MSBuildWorkspace names each target of a multi-targeted project
    public void TestWordInName_IsTest(string name) =>
        Assert.True(SolutionClassifier.IsTestProject(Project(name)));

    [Theory]
    [InlineData("App.Contest")]
    [InlineData("App.Contests")]
    [InlineData("App.Attestation")]
    [InlineData("App.Latest")]
    [InlineData("App.Backtest")]
    [InlineData("App.Protest")]
    [InlineData("App.Greatest")]
    [InlineData("App.Specification")]
    [InlineData("App.Inspection")]
    [InlineData("App.Integration")]
    [InlineData("App.Testing")]          // a shipped Foo.Testing package is product code
    [InlineData("App.TestingUtilities")]
    [InlineData("CONTEST")]
    public void TestLettersInsideAnotherWord_IsNotTest(string name) =>
        Assert.False(SolutionClassifier.IsTestProject(Project(name)));

    [Fact]
    public void DeclaredTrue_IsTestWhateverTheName() =>
        Assert.True(SolutionClassifier.IsTestProject(Project("App.Acceptance",
            Csproj("<PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>"))));

    [Fact]
    public void DeclaredFalse_OverridesTheName() =>
        Assert.False(SolutionClassifier.IsTestProject(Project("App.Tests",
            Csproj("<PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup>"))));

    [Fact]
    public void DeclaredFalse_DoesNotOverrideAFrameworkPackage()
    {
        // A shared fixture library: kept out of `dotnet test`, still test code.
        var project = Project("App.Fixtures", Csproj("""
            <PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup>
            <ItemGroup><PackageReference Include="xunit.v3.extensibility.core" /></ItemGroup>
            """));
        Assert.True(SolutionClassifier.IsTestProject(project));
    }

    [Fact]
    public void ConditionedDeclaration_IsLeftToTheName()
    {
        // An opt-in suite: excluded from `dotnet test` unless a variable is set.
        var project = Project("App.IntegrationTests", Csproj("""
            <PropertyGroup Condition="'$(RUN_INTEGRATION)' != '1'"><IsTestProject>false</IsTestProject></PropertyGroup>
            """));
        Assert.True(SolutionClassifier.IsTestProject(project));
    }

    [Fact]
    public void ChooseOtherwiseDeclaration_IsTreatedAsConditional()
    {
        var project = Project("App.Tests", Csproj("""
            <Choose>
              <When Condition="'$(RUN_ALL)' == '1'">
                <PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>
              </When>
              <Otherwise>
                <PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup>
              </Otherwise>
            </Choose>
            """));
        Assert.True(SolutionClassifier.IsTestProject(project));
    }

    [Fact]
    public void ConditionedPackageReference_IsNotDecisiveTestEvidence()
    {
        var project = Project("App.Core", Csproj("""
            <PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup>
            <ItemGroup Condition="'$(EnableTests)' == 'true'">
              <PackageReference Include="xunit" Version="2.9.0" />
            </ItemGroup>
            """));
        Assert.False(SolutionClassifier.IsTestProject(project));
    }

    [Theory]
    [InlineData("app.tests(net8.0)")]
    [InlineData("APP.TESTS(net10.0)")]
    [InlineData("app.specs(net8.0)")]
    public void LowercaseOrUppercaseTestName_WithTargetFrameworkSuffix_IsTest(string name) =>
        Assert.True(SolutionClassifier.IsTestProject(Project(name)));

    [Fact]
    public void LastLiteralDeclarationWins_PropertyValuesIgnored()
    {
        Assert.False(SolutionClassifier.IsTestProject(Project("App.Tests", Csproj("""
            <PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>
            <PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup>
            <PropertyGroup><IsTestProject>$(SomethingElse)</IsTestProject></PropertyGroup>
            """))));
    }

    [Theory]
    [InlineData("Microsoft.NET.Test.Sdk")]
    [InlineData("xunit")]
    [InlineData("xunit.v3")]
    [InlineData("NUnit")]
    [InlineData("MSTest.TestFramework")]
    [InlineData("TUnit")]
    [InlineData("microsoft.net.test.sdk")]
    public void TestFrameworkPackage_IsTestWhateverTheName(string package)
    {
        var csproj = Csproj($"""<ItemGroup><PackageReference Include="{package}" Version="1.0.0" /></ItemGroup>""");
        Assert.True(SolutionClassifier.IsTestProject(Project("MyApp.Acceptance", csproj)));
        Assert.True(SolutionClassifier.IsTestProject(Project("MyApp.Specs", csproj)));
    }

    [Theory]
    [InlineData("""<Project Sdk="MSTest.Sdk/3.6.1"></Project>""")]
    [InlineData("""<Project><Sdk Name="MSTest.Sdk" Version="3.6.1" /></Project>""")]
    public void MSTestSdk_IsTest(string csproj) =>
        Assert.True(SolutionClassifier.IsTestProject(Project("MyApp.Acceptance", csproj)));

    [Theory]
    [InlineData("xunit.assert")]
    [InlineData("xunit.abstractions")]
    [InlineData("FluentAssertions")]
    [InlineData("NSubstitute")]
    public void AssertionOrMockingPackage_IsNotTest(string package) =>
        Assert.False(SolutionClassifier.IsTestProject(Project("MyApp.Assertions",
            Csproj($"""<ItemGroup><PackageReference Include="{package}" /></ItemGroup>"""))));

    [Fact]
    public void LegacyNamespacedProjectFile_IsRead() =>
        Assert.True(SolutionClassifier.IsTestProject(Project("MyApp.Acceptance", """
            <Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <ItemGroup><PackageReference Include="NUnit" Version="3.14.0" /></ItemGroup>
            </Project>
            """)));

    [Fact]
    public void MissingOrUnreadableProjectFile_FallsBackToTheName()
    {
        var missing = _workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(), "App.Tests", "App.Tests",
            LanguageNames.CSharp, filePath: Path.Combine(_dir, "nowhere", "App.Tests.csproj")));
        Assert.True(SolutionClassifier.IsTestProject(missing));
        Assert.True(SolutionClassifier.IsTestProject(Project("App.Tests", "<Project><not xml")));
        Assert.False(SolutionClassifier.IsTestProject(Project("App.Core", "<Project><not xml")));
    }

    [Fact]
    public void HostTestFrameworkReferences_DoNotMakeAProjectTest()
    {
        // An ad-hoc project handed the test host's own assemblies (xunit.core, testhost among them),
        // as every ad-hoc fixture in this suite is.
        Assert.Contains(RuntimeReferences.Value, r => Path.GetFileName(r.FilePath) == "xunit.core.dll");
        var project = _workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(), "Shop.Core", "Shop.Core",
            LanguageNames.CSharp, metadataReferences: RuntimeReferences.Value));
        Assert.False(SolutionClassifier.IsTestProject(project));
    }

    [Theory]
    [InlineData("test/Fixtures/Foo/Foo.csproj")]
    [InlineData("tests/Benchmarks/Bench/Bench.csproj")]
    [InlineData("Tests/WebSites/TodoApp/TodoApp.csproj")]
    [InlineData("src/Sub/test/Host/Host.csproj")]
    [InlineData("../tests/Sut/Sut.csproj")]           // tests beside the solution's directory
    public void UnderATestDirectory_IsTest(string relativePath) =>
        Assert.True(SolutionClassifier.IsTestProject(InSolution("repo", relativePath)));

    [Theory]
    [InlineData("src/Foo/Foo.csproj")]
    [InlineData("Foo/Foo.csproj")]
    [InlineData("testing/Foo/Foo.csproj")]
    [InlineData("contest/Foo/Foo.csproj")]
    [InlineData("src/Foo.Tests.Shared/Foo.csproj")]   // only a whole directory name counts
    public void NotUnderATestDirectory_IsNotTest(string relativePath) =>
        Assert.False(SolutionClassifier.IsTestProject(InSolution("repo", relativePath)));

    [Fact]
    public void DeclaredFalse_UnderTests_IsProduction() =>
        Assert.False(SolutionClassifier.IsTestProject(InSolution("repo", "tests/Tools/Gen/Gen.csproj",
            Csproj("<PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup>"))));

    [Fact]
    public void ASolutionInsideATestDirectory_DoesNotMakeItsProjectsTests()
    {
        // test/SampleSolution/SampleSolution.slnx: the solution's own location is not read, only the
        // path from it to each project.
        Assert.False(SolutionClassifier.IsTestProject(
            InSolution("repo/test/SampleSolution", "SampleSolution.Camp/SampleSolution.Camp.csproj")));
    }

    [Fact]
    public void WithoutASolutionFile_TheDirectoryIsNotRead()
    {
        var project = _workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(), "Fixture", "Fixture",
            LanguageNames.CSharp, filePath: Path.Combine(_dir, "test", "Fixture", "Fixture.csproj")));
        Assert.Null(project.Solution.FilePath);
        Assert.False(SolutionClassifier.IsTestProject(project));
    }

    [Fact]
    public async Task EveryPass_SplitsTheSameProjects()
    {
        var solution = Solution(
            ("Shop.Core", null, "namespace Shop.Core; public class Order { public int Total(int a) => a + 1; }"),
            ("Shop.Contest", null, "namespace Shop.Contest; public class Entry { public Shop.Core.Order? Order { get; set; } }"),
            ("Shop.Tests", "<PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup>",
                "namespace Shop.Tests; public class Tally { public int Count(int a) => a; }"),
            ("Shop.Specs", null, Branchy("Shop.Specs", "SpecsOnly")),
            ("Shop.Acceptance", """<ItemGroup><PackageReference Include="xunit" /></ItemGroup>""", Branchy("Shop.Acceptance", "AcceptanceOnly")));
        var production = new[] { "Shop.Contest", "Shop.Core", "Shop.Tests" };

        Assert.Equal(production, solution.Projects.Where(p => !SolutionClassifier.IsTestProject(p)).Select(p => p.Name).Order());

        var walked = new SortedSet<string>(StringComparer.Ordinal);
        await foreach (var doc in SolutionWalker.ProductionDocumentsAsync(solution)) walked.Add(doc.Project.Name);
        Assert.Equal(production, walked);

        var classified = await SolutionClassifier.ClassifyAsync(solution, SurfaceScoreConfig.Default(), _dir, CancellationToken.None);
        Assert.Equal(production, classified.Select(c => c.Type.ContainingAssembly.Name).Distinct().Order());

        var graph = await FileDependencyGraph.BuildAsync(solution, CancellationToken.None);
        Assert.Equal(production, graph.Assemblies.Distinct().Order());
        Assert.Equal(2, graph.TestFileCount);

        var (record, _, _) = await SnapshotAnalyzer.AnalyzeAsync(solution, CancellationToken.None);
        Assert.Equal(3, record.FilesProd);
        Assert.Equal(2, record.FilesTest);
        Assert.DoesNotContain("Only", record.MaxCyclomaticMethod);

        var (_, tests, _) = await TestMassAnalyzer.AnalyzeAsync(solution, classified, new Dictionary<string, SectionMetrics>(), CancellationToken.None);
        Assert.Equal(2, tests.Projects);
    }

    private static readonly Lazy<PortableExecutableReference[]> RuntimeReferences = new(() =>
        (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(p))
            .Select(p => MetadataReference.CreateFromFile(p))
            .ToArray());

    private static string Csproj(string body) => $"""
        <Project Sdk="Microsoft.NET.Sdk">
        {body}
        </Project>
        """;

    /// <summary>A method with more branches than anything production declares, so it tops any pass that sees it.</summary>
    private static string Branchy(string ns, string method) => $$"""
        namespace {{ns}};
        public class Checks
        {
            public int {{method}}(int a)
            {
                if (a > 1) return 1; if (a > 2) return 2; if (a > 3) return 3; if (a > 4) return 4;
                if (a > 5) return 5; if (a > 6) return 6; if (a > 7) return 7; return 0;
            }
        }
        """;

    /// <summary>A project with no documents; its project file is written to disk when one is given.</summary>
    private Project Project(string name, string? projectFile = null)
    {
        string? path = null;
        if (projectFile is not null)
        {
            path = Path.Combine(_dir, Guid.NewGuid().ToString("N"), name + ".csproj");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, projectFile);
        }
        return _workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(), name, name,
            LanguageNames.CSharp, filePath: path));
    }

    /// <summary>
    /// One project, named after its file, at <paramref name="relativePath"/> from a solution in
    /// <paramref name="solutionDir"/> (both under the temp directory). Its project file is written
    /// only when a body is given.
    /// </summary>
    private Project InSolution(string solutionDir, string relativePath, string? projectFile = null)
    {
        var root = Path.Combine(_dir, solutionDir);
        var path = Path.GetFullPath(Path.Combine(root, relativePath));
        if (projectFile is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, projectFile);
        }
        var name = Path.GetFileNameWithoutExtension(path);
        var info = ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(), name, name, LanguageNames.CSharp, filePath: path);
        return _workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
            filePath: Path.Combine(root, "Repo.slnx"), projects: [info])).Projects.Single();
    }

    /// <summary>
    /// One solution of single-file projects, each referencing the first. A project with a project
    /// file body gets that file on disk; the rest get none.
    /// </summary>
    private Solution Solution(params (string Name, string? ProjectFileBody, string Source)[] projects)
    {
        var ids = projects.Select(p => ProjectId.CreateNewId(p.Name)).ToArray();
        var infos = projects.Select((p, i) =>
        {
            var directory = Path.Combine(_dir, p.Name);
            Directory.CreateDirectory(directory);
            string? csproj = null;
            if (p.ProjectFileBody is not null)
                File.WriteAllText(csproj = Path.Combine(directory, p.Name + ".csproj"), Csproj(p.ProjectFileBody));
            var file = Path.Combine(directory, p.Name + ".cs");
            return ProjectInfo.Create(ids[i], VersionStamp.Create(), p.Name, p.Name, LanguageNames.CSharp,
                filePath: csproj,
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable),
                documents: [DocumentInfo.Create(DocumentId.CreateNewId(ids[i]), Path.GetFileName(file), filePath: file,
                    loader: TextLoader.From(TextAndVersion.Create(SourceText.From(p.Source, Encoding.UTF8), VersionStamp.Create(), file)))],
                projectReferences: i == 0 ? [] : [new ProjectReference(ids[0])],
                metadataReferences: RuntimeReferences.Value);
        }).ToList();
        return _workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
            filePath: Path.Combine(_dir, "Shop.slnx"), projects: infos));
    }
}
