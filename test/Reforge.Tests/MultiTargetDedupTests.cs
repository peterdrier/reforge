using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Reforge.Tests;

/// <summary>
/// MSBuildWorkspace loads a multi-targeted project once per target framework, every copy with the same
/// project file. Each pass that walks projects must count such a project once: the same solution
/// single-targeted is the reference, and the multi-targeted one must report exactly what it does.
/// </summary>
public class MultiTargetDedupTests
{
    private const string Core = """
        namespace Mt.Core;

        public sealed class Store
        {
            public int Load(int id) => id + 1;

            public int Save(int id)
            {
                if (id > 0) return id;
                return 0;
            }

            public int Count(int id) => id * 2;
        }
        """;

    // Three calls into Core and none of its own: a plain pipe, so misplaced reports it once.
    private const string Web = """
        namespace Mt.Web;

        public sealed class Reporter
        {
            private readonly Mt.Core.Store _store;
            public Reporter(Mt.Core.Store store) => _store = store;

            public int Summarize(int id) => _store.Load(id) + _store.Save(id) + _store.Count(id);
        }
        """;

    // Single-targeted, bound to Core's net8.0 copy: not the copy kept, so its edge to Store needs
    // the declaring file found by location.
    private const string Api = """
        namespace Mt.Api;

        public sealed class Host
        {
            public Mt.Core.Store Store { get; } = new();
        }
        """;

    private const string Tests = """
        namespace Xunit { public sealed class FactAttribute : System.Attribute { } }

        namespace Mt.Core.Tests
        {
            public sealed class StoreTests
            {
                [Xunit.Fact] public void Loads() => new Mt.Core.Store().Load(1);
                [Xunit.Fact] public void Saves() => new Mt.Core.Store().Save(1);
            }
        }
        """;

    private sealed record Spec(string Name, string Source, bool MultiTarget, params string[] References);

    private static readonly Spec[] Projects =
    {
        new("Mt.Core", Core, true),
        new("Mt.Web", Web, true, "Mt.Core"),
        new("Mt.Api", Api, false, "Mt.Core"),
        new("Mt.Core.Tests", Tests, true, "Mt.Core"),
    };

    private static readonly string[] Frameworks = { "net8.0", "net10.0" };

    private static readonly Lazy<MetadataReference[]> RuntimeReferences = new(() =>
        (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(p))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToArray());

    /// <summary>
    /// Runs <paramref name="body"/> against the solution above, with its multi-targeted projects loaded
    /// once per framework (<paramref name="multiTarget"/>) or once. Same files, same relative paths.
    /// </summary>
    private static async Task<T> WithSolutionAsync<T>(bool multiTarget, Func<Solution, string, Task<T>> body)
    {
        var dir = Directory.CreateTempSubdirectory("reforge-multitarget-").FullName;
        try
        {
            // Each project's copies: (name, id) per framework, or one plain copy.
            var copies = Projects.ToDictionary(p => p.Name, p => multiTarget && p.MultiTarget
                ? Frameworks.Select(f => (Name: $"{p.Name}({f})", Framework: (string?)f)).ToList()
                : new List<(string Name, string? Framework)> { (p.Name, null) });
            var ids = copies.Values.SelectMany(c => c).ToDictionary(c => c.Name, c => ProjectId.CreateNewId(c.Name));

            var infos = new List<ProjectInfo>();
            foreach (var p in Projects)
            {
                var csproj = Path.Combine(dir, p.Name, p.Name + ".csproj");
                var file = Path.Combine(dir, p.Name, p.Name.Split('.').Last() + ".cs");
                Directory.CreateDirectory(Path.GetDirectoryName(csproj)!);
                File.WriteAllText(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
                File.WriteAllText(file, p.Source);

                foreach (var (name, framework) in copies[p.Name])
                {
                    var id = ids[name];
                    // A copy references the same framework's copy where there is one; a single-targeted
                    // project references the first framework's, as MSBuild's nearest-match would.
                    var references = p.References.Select(r => copies[r].FirstOrDefault(c => c.Framework == framework).Name ?? copies[r][0].Name);
                    infos.Add(ProjectInfo.Create(id, VersionStamp.Create(), name, p.Name, LanguageNames.CSharp,
                        filePath: csproj,
                        compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                        documents: new[]
                        {
                            DocumentInfo.Create(DocumentId.CreateNewId(id), Path.GetFileName(file), filePath: file,
                                loader: TextLoader.From(TextAndVersion.Create(SourceText.From(p.Source), VersionStamp.Create(), file)))
                        },
                        projectReferences: references.Select(r => new ProjectReference(ids[r])),
                        metadataReferences: RuntimeReferences.Value));
                }
            }

            using var workspace = new AdhocWorkspace();
            var solution = workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
                filePath: Path.Combine(dir, "Mt.slnx"), projects: infos));
            foreach (var project in solution.Projects)
            {
                var errors = (await project.GetCompilationAsync())!.GetDiagnostics()
                    .Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                Assert.True(errors.Count == 0, $"{project.Name} does not compile: {string.Join("; ", errors.Take(3))}");
            }
            return await body(solution, dir);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>The pass under test, run on both shapes of the solution.</summary>
    private static async Task<(T Single, T Multi)> BothAsync<T>(Func<Solution, string, Task<T>> pass) =>
        (await WithSolutionAsync(false, pass), await WithSolutionAsync(true, pass));

    [Fact]
    public async Task TheMultiTargetedSolution_HasACopyPerFramework()
    {
        var (single, multi) = await BothAsync((s, _) => Task.FromResult(s.Projects.Count()));
        Assert.Equal((4, 7), (single, multi));
    }

    [Fact]
    public async Task DistinctProjects_KeepsOneCopyPerProjectFile()
    {
        var names = await WithSolutionAsync(true, (s, _) => Task.FromResult(SolutionWalker.DistinctProjects(s).Select(p => p.Name).ToList()));

        // Equal document counts, so the ordinally first name: "(net10.0)" sorts before "(net8.0)".
        Assert.Equal(new[] { "Mt.Core(net10.0)", "Mt.Web(net10.0)", "Mt.Api", "Mt.Core.Tests(net10.0)" }, names);
    }

    [Fact]
    public async Task ProductionDocuments_YieldEachFileOnce()
    {
        var (single, multi) = await BothAsync(async (s, _) =>
        {
            var files = new List<string>();
            await foreach (var doc in SolutionWalker.ProductionDocumentsAsync(s))
                files.Add(Path.GetFileName(doc.Document.FilePath!));
            return files;
        });

        Assert.Equal(new[] { "Core.cs", "Web.cs", "Api.cs" }, single);
        Assert.Equal(single, multi);
    }

    [Fact]
    public async Task TestMass_CountsATestProjectOnce()
    {
        var (single, multi) = await BothAsync(async (s, dir) =>
        {
            var classified = await SolutionClassifier.ClassifyAsync(s, SurfaceScoreConfig.Default(), dir, CancellationToken.None);
            var (bySection, total, unattributed) = await TestMassAnalyzer.AnalyzeAsync(s, classified, new Dictionary<string, SectionMetrics>(), CancellationToken.None);
            var files = await TestMassAnalyzer.CollectFilesAsync(s, classified, CancellationToken.None);
            return (Total: total, Core: bySection["Core"], unattributed.Count, CollectedFiles: files.Values.Sum(f => f.Count));
        });

        Assert.Equal((1, 1, 2), (single.Total.Projects, single.Total.Files, single.Total.Methods));
        Assert.Equal(single.Total.Loc, single.Core.Loc);
        Assert.Equal((0, 1), (single.Count, single.CollectedFiles));
        Assert.Equal(single, multi);
    }

    [Fact]
    public async Task FileDependencyGraph_CountsEachFileOnce_AndKeepsTheEdgeFromAConsumerOfTheOtherCopy()
    {
        var (single, multi) = await BothAsync(async (s, _) =>
        {
            var graph = await FileDependencyGraph.BuildAsync(s, CancellationToken.None);
            var edges = graph.Files.SelectMany((f, i) => graph.Adj[i].Select(j => $"{f} -> {graph.Files[j]}")).Order(StringComparer.Ordinal).ToList();
            return (Files: string.Join(",", graph.Files), graph.TotalProdLoc, graph.TotalTestLoc, graph.TestFileCount, graph.ClassCount, Edges: string.Join(",", edges));
        });

        Assert.Equal(1, single.TestFileCount);
        Assert.Equal(3, single.ClassCount);
        Assert.Equal("Mt.Api/Api.cs -> Mt.Core/Core.cs,Mt.Web/Web.cs -> Mt.Core/Core.cs", single.Edges);
        Assert.Equal(single, multi);
    }

    [Fact]
    public async Task FileDependencyGraph_PreservesTargetSpecificProductionFiles_WhileDedupingShared()
    {
        var dir = Path.Combine(Path.GetTempPath(), "reforge-mt-tfms-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "Lib"));
        try
        {
            var csproj = Path.Combine(dir, "Lib", "Lib.csproj");
            var common = Path.Combine(dir, "Lib", "Common.cs");
            var legacy = Path.Combine(dir, "Lib", "Legacy.cs");
            var modern = Path.Combine(dir, "Lib", "Modern.cs");
            File.WriteAllText(common, "namespace Lib; public class Common { }");
            File.WriteAllText(legacy, "namespace Lib; public class Legacy { public Common? C; }");
            File.WriteAllText(modern, "namespace Lib; public class Modern { public Common? C; }");

            using var workspace = new AdhocWorkspace();
            var id1 = ProjectId.CreateNewId("Lib(net472)");
            var id2 = ProjectId.CreateNewId("Lib(net10.0)");
            var refs = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(p))
                .Select(p => MetadataReference.CreateFromFile(p)).ToArray();

            static DocumentInfo Doc(ProjectId pid, string path) =>
                DocumentInfo.Create(DocumentId.CreateNewId(pid), Path.GetFileName(path), filePath: path,
                    loader: TextLoader.From(TextAndVersion.Create(Microsoft.CodeAnalysis.Text.SourceText.From(File.ReadAllText(path)), VersionStamp.Create(), path)));

            var solution = workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
                filePath: Path.Combine(dir, "Test.slnx"),
                projects:
                [
                    ProjectInfo.Create(id1, VersionStamp.Create(), "Lib(net472)", "Lib", LanguageNames.CSharp, filePath: csproj,
                        documents: [Doc(id1, common), Doc(id1, legacy)], metadataReferences: refs),
                    ProjectInfo.Create(id2, VersionStamp.Create(), "Lib(net10.0)", "Lib", LanguageNames.CSharp, filePath: csproj,
                        documents: [Doc(id2, common), Doc(id2, modern)], metadataReferences: refs)
                ]));

            var graph = await FileDependencyGraph.BuildAsync(solution, CancellationToken.None);

            Assert.Equal(new[] { "Lib/Common.cs", "Lib/Legacy.cs", "Lib/Modern.cs" }, graph.Files.Order(StringComparer.Ordinal));
            Assert.Equal(3, graph.ClassCount);

            var walked = new List<string>();
            await foreach (var doc in SolutionWalker.ProductionDocumentsAsync(solution))
                walked.Add(Path.GetFileName(doc.Document.FilePath!));
            Assert.Equal(new[] { "Common.cs", "Legacy.cs", "Modern.cs" }, walked.Order(StringComparer.Ordinal));

            var snap = (await SnapshotAnalyzer.AnalyzeAsync(solution, CancellationToken.None, new BuildHealth(false, 0, 0, false))).Record;
            Assert.Equal(3, snap.Classes);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task TestMass_PreservesTargetSpecificTestFiles_WhileCountingOneTestProject()
    {
        var dir = Path.Combine(Path.GetTempPath(), "reforge-mt-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "Lib"));
        Directory.CreateDirectory(Path.Combine(dir, "Lib.Tests"));
        try
        {
            var prodCsproj = Path.Combine(dir, "Lib", "Lib.csproj");
            var testCsproj = Path.Combine(dir, "Lib.Tests", "Lib.Tests.csproj");
            var prodFile = Path.Combine(dir, "Lib", "Core.cs");
            var common = Path.Combine(dir, "Lib.Tests", "CommonTests.cs");
            var legacy = Path.Combine(dir, "Lib.Tests", "LegacyTests.cs");
            var modern = Path.Combine(dir, "Lib.Tests", "ModernTests.cs");
            File.WriteAllText(prodFile, "namespace Lib; public class Core { }");
            File.WriteAllText(common, "using Xunit; namespace Lib.Tests; public class CommonTests { [Fact] public void A() { } }");
            File.WriteAllText(legacy, "using Xunit; namespace Lib.Tests; public class LegacyTests { [Fact] public void B() { } }");
            File.WriteAllText(modern, "using Xunit; namespace Lib.Tests; public class ModernTests { [Fact] public void C() { } }");

            using var workspace = new AdhocWorkspace();
            var prodId = ProjectId.CreateNewId("Lib");
            var t1 = ProjectId.CreateNewId("Lib.Tests(net472)");
            var t2 = ProjectId.CreateNewId("Lib.Tests(net10.0)");
            var refs = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(p))
                .Select(p => MetadataReference.CreateFromFile(p)).ToArray();

            static DocumentInfo Doc(ProjectId pid, string path) =>
                DocumentInfo.Create(DocumentId.CreateNewId(pid), Path.GetFileName(path), filePath: path,
                    loader: TextLoader.From(TextAndVersion.Create(Microsoft.CodeAnalysis.Text.SourceText.From(File.ReadAllText(path)), VersionStamp.Create(), path)));

            var solution = workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
                filePath: Path.Combine(dir, "Test.slnx"),
                projects:
                [
                    ProjectInfo.Create(prodId, VersionStamp.Create(), "Lib", "Lib", LanguageNames.CSharp, filePath: prodCsproj,
                        documents: [Doc(prodId, prodFile)], metadataReferences: refs),
                    ProjectInfo.Create(t1, VersionStamp.Create(), "Lib.Tests(net472)", "Lib.Tests", LanguageNames.CSharp, filePath: testCsproj,
                        documents: [Doc(t1, common), Doc(t1, legacy)], projectReferences: [new ProjectReference(prodId)], metadataReferences: refs),
                    ProjectInfo.Create(t2, VersionStamp.Create(), "Lib.Tests(net10.0)", "Lib.Tests", LanguageNames.CSharp, filePath: testCsproj,
                        documents: [Doc(t2, common), Doc(t2, modern)], projectReferences: [new ProjectReference(prodId)], metadataReferences: refs)
                ]));

            var classified = await SolutionClassifier.ClassifyAsync(solution, SurfaceScoreConfig.Default(), dir, CancellationToken.None);
            var (_, total, _) = await TestMassAnalyzer.AnalyzeAsync(solution, classified, new Dictionary<string, SectionMetrics>(), CancellationToken.None);
            var collected = await TestMassAnalyzer.CollectFilesAsync(solution, classified, CancellationToken.None);

            Assert.Equal(1, total.Projects);
            Assert.Equal(3, total.Files);
            Assert.Equal(3, total.Methods);
            Assert.Equal(3, collected.Values.Sum(v => v.Count));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Snapshot_RecordsWhatTheSingleTargetedSolutionDoes()
    {
        var health = new BuildHealth(false, 0, 0, false);
        var (single, multi) = await BothAsync(async (s, _) =>
            (await SnapshotAnalyzer.AnalyzeAsync(s, CancellationToken.None, health)).Record);

        Assert.Equal((1, 3), (single.FilesTest, single.Classes));
        Assert.Equal(single, multi);
    }

    [Fact]
    public async Task Misplaced_ReportsAMethodOnce()
    {
        var (single, multi) = await BothAsync(async (s, dir) =>
        {
            var classified = await SolutionClassifier.ClassifyAsync(s, SurfaceScoreConfig.Default(), dir, CancellationToken.None);
            var report = await MisplacedAnalyzer.AnalyzeAsync(s, classified, dir, ct: CancellationToken.None);
            return report.Findings.Select(f => $"{f.Method} {f.Verdict} {f.TargetSection}").ToList();
        });

        Assert.Equal(new[] { "Reporter.Summarize Move Core" }, single);
        Assert.Equal(single, multi);
    }

    [Fact]
    public void DistinctProjects_PrefersTheCopyWithMoreDocuments_AtTheFirstCopysPosition()
    {
        using var workspace = new AdhocWorkspace();
        var lib = Path.Combine(Path.GetTempPath(), "Lib", "Lib.csproj");
        var solution = workspace.CurrentSolution;
        solution = Add(solution, "Lib(net472)", lib, documents: 1);
        solution = Add(solution, "Other", Path.Combine(Path.GetTempPath(), "Other", "Other.csproj"), documents: 1);
        solution = Add(solution, "Lib(net8.0)", lib, documents: 2);

        Assert.Equal(new[] { "Lib(net8.0)", "Other" }, SolutionWalker.DistinctProjects(solution).Select(p => p.Name));
    }

    [Fact]
    public void DistinctProjects_NeverMergesProjectsWithoutAFile()
    {
        using var workspace = new AdhocWorkspace();
        var solution = Add(Add(workspace.CurrentSolution, "Same", null, 1), "Same", null, 1);

        Assert.Equal(2, SolutionWalker.DistinctProjects(solution).Count);
    }

    [Fact]
    public void DistinctProjects_ComparesPathsAsTheFileSystemDoes()
    {
        using var workspace = new AdhocWorkspace();
        var lower = Path.Combine(Path.GetTempPath(), "lib", "lib.csproj");
        var solution = Add(Add(workspace.CurrentSolution, "a", lower, 1), "b", lower.ToUpperInvariant(), 1);

        Assert.Equal(OperatingSystem.IsWindows() ? 1 : 2, SolutionWalker.DistinctProjects(solution).Count);
    }

    private static Solution Add(Solution solution, string name, string? filePath, int documents)
    {
        var id = ProjectId.CreateNewId(name);
        solution = solution.AddProject(ProjectInfo.Create(id, VersionStamp.Create(), name, name, LanguageNames.CSharp, filePath: filePath));
        for (int i = 0; i < documents; i++)
            solution = solution.AddDocument(DocumentId.CreateNewId(id), $"D{i}.cs", "class C { }");
        return solution;
    }
}
