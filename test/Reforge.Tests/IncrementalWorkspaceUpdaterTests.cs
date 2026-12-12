using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Reforge.Tests;

/// <summary>
/// The hot server's file-change path, without a server: each case builds a solution over real files
/// in a temp folder, changes the disk, and checks the updater either applies exactly that change or
/// asks for a full MSBuild reload. A wrong "applied" is the failure that matters — it leaves the
/// server answering from a solution that no longer matches the code.
/// </summary>
public sealed class IncrementalWorkspaceUpdaterTests : IDisposable
{
    private const string SdkProject = "<Project Sdk=\"Microsoft.NET.Sdk\">\n</Project>\n";

    private readonly string _root = Directory.CreateTempSubdirectory("reforge-incremental-").FullName;
    private readonly AdhocWorkspace _workspace = new();

    public void Dispose()
    {
        _workspace.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>
    /// A project per entry: (name, csproj path relative to the root, its source files). Two entries
    /// sharing a csproj path model one multi-targeted project, which MSBuildWorkspace loads as one
    /// project per target framework.
    /// </summary>
    private Solution Open(params (string Name, string Csproj, string[] Files)[] projects)
    {
        var infos = projects.Select(p =>
        {
            var id = ProjectId.CreateNewId(p.Name);
            var csproj = Path.Combine(_root, p.Csproj.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(csproj)) Write(p.Csproj, SdkProject);
            return ProjectInfo.Create(id, VersionStamp.Create(), p.Name, p.Name, LanguageNames.CSharp, filePath: csproj,
                documents: p.Files.Select(f =>
                {
                    var path = Path.Combine(_root, f.Replace('/', Path.DirectorySeparatorChar));
                    return DocumentInfo.Create(DocumentId.CreateNewId(id), Path.GetFileName(path), filePath: path,
                        loader: new FileTextLoader(path, defaultEncoding: null));
                }));
        });
        return _workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
            filePath: Path.Combine(_root, "Test.slnx"), projects: infos));
    }

    private Task<IncrementalWorkspaceUpdater.Result> Apply(Solution solution, params string[] paths) =>
        IncrementalWorkspaceUpdater.ApplyAsync(solution, paths.Select(p => Path.Combine(_root, p.Replace('/', Path.DirectorySeparatorChar))), CancellationToken.None);

    private static async Task<string> TextOf(Solution solution, DocumentId id) =>
        (await solution.GetDocument(id)!.GetTextAsync()).ToString();

    private string Full(string relative) => Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));

    // ---------------- Edits ----------------

    [Fact]
    public async Task EditedFile_GetsTheNewText_UnderTheSameDocument()
    {
        Write("Lib/A.cs", "class A { }");
        var solution = Open(("Lib", "Lib/Lib.csproj", ["Lib/A.cs"]));
        var id = solution.GetDocumentIdsWithFilePath(Full("Lib/A.cs")).Single();
        await TextOf(solution, id);

        Write("Lib/A.cs", "class A { void Added() { } }");
        var result = await Apply(solution, "Lib/A.cs");

        Assert.NotNull(result.Solution);
        Assert.Equal(1, result.FilesApplied);
        Assert.Equal("class A { void Added() { } }", await TextOf(result.Solution!, id));
        Assert.Equal(solution.ProjectIds, result.Solution!.ProjectIds);
    }

    [Fact]
    public async Task EditedFile_InAMultiTargetedProject_UpdatesEveryTarget()
    {
        Write("Lib/A.cs", "class A { }");
        var solution = Open(("Lib(net8.0)", "Lib/Lib.csproj", ["Lib/A.cs"]), ("Lib(net10.0)", "Lib/Lib.csproj", ["Lib/A.cs"]));
        var ids = solution.GetDocumentIdsWithFilePath(Full("Lib/A.cs"));
        Assert.Equal(2, ids.Length);

        Write("Lib/A.cs", "class A { int x; }");
        var result = await Apply(solution, "Lib/A.cs");

        Assert.NotNull(result.Solution);
        foreach (var id in ids)
            Assert.Equal("class A { int x; }", await TextOf(result.Solution!, id));
    }

    [Fact]
    public async Task SaveWithoutAChange_AppliesNothing()
    {
        Write("Lib/A.cs", "class A { }");
        var solution = Open(("Lib", "Lib/Lib.csproj", ["Lib/A.cs"]));
        await TextOf(solution, solution.GetDocumentIdsWithFilePath(Full("Lib/A.cs")).Single());

        Write("Lib/A.cs", "class A { }");
        var result = await Apply(solution, "Lib/A.cs");

        Assert.NotNull(result.Solution);
        Assert.Equal(0, result.FilesApplied);
    }

    /// <summary>
    /// Windows paths are case-insensitive, and the watcher does not promise the casing MSBuild used.
    /// Reading a case difference as a new file would add the same source twice.
    /// </summary>
    [Fact]
    public async Task EditedFile_ReportedInDifferentCase_UpdatesTheExistingDocument()
    {
        if (!OperatingSystem.IsWindows()) return;

        Write("Lib/A.cs", "class A { }");
        var solution = Open(("Lib", "Lib/Lib.csproj", ["Lib/A.cs"]));

        Write("Lib/A.cs", "class A { int x; }");
        var result = await Apply(solution, "LIB/a.CS");

        Assert.NotNull(result.Solution);
        Assert.Single(result.Solution!.Projects.Single().Documents);
        Assert.Equal("class A { int x; }", await TextOf(result.Solution!, result.Solution!.Projects.Single().DocumentIds[0]));
    }

    // ---------------- Deletes ----------------

    [Fact]
    public async Task DeletedFile_IsRemovedFromEveryTarget()
    {
        Write("Lib/A.cs", "class A { }");
        Write("Lib/B.cs", "class B { }");
        var solution = Open(("Lib(net8.0)", "Lib/Lib.csproj", ["Lib/A.cs", "Lib/B.cs"]), ("Lib(net10.0)", "Lib/Lib.csproj", ["Lib/A.cs", "Lib/B.cs"]));

        File.Delete(Full("Lib/B.cs"));
        var result = await Apply(solution, "Lib/B.cs");

        Assert.NotNull(result.Solution);
        Assert.Empty(result.Solution!.GetDocumentIdsWithFilePath(Full("Lib/B.cs")));
        Assert.All(result.Solution.Projects, p => Assert.Single(p.Documents));
    }

    /// <summary>Editors save through temp files; a path that is neither on disk nor in the solution is noise.</summary>
    [Fact]
    public async Task PathThatCameAndWent_AppliesNothing()
    {
        Write("Lib/A.cs", "class A { }");
        var solution = Open(("Lib", "Lib/Lib.csproj", ["Lib/A.cs"]));

        var result = await Apply(solution, "Lib/A.cs~RF1a2b.TMP", "Lib/Gone.cs");

        Assert.NotNull(result.Solution);
        Assert.Equal(0, result.FilesApplied);
    }

    // ---------------- New files ----------------

    [Fact]
    public async Task NewFile_InOneSdkProjectsFolder_IsAddedWithItsFolders()
    {
        Write("Lib/A.cs", "class A { }");
        var solution = Open(("Lib", "Lib/Lib.csproj", ["Lib/A.cs"]));

        Write("Lib/Sub/New.cs", "class New { }");
        var result = await Apply(solution, "Lib/Sub/New.cs");

        Assert.NotNull(result.Solution);
        var added = result.Solution!.GetDocument(result.Solution.GetDocumentIdsWithFilePath(Full("Lib/Sub/New.cs")).Single())!;
        Assert.Equal("Lib", added.Project.Name);
        Assert.Equal(new[] { "Sub" }, added.Folders);
        Assert.Equal("class New { }", (await added.GetTextAsync()).ToString());
    }

    [Fact]
    public async Task NewFile_InAMultiTargetedProject_IsAddedToEveryTarget()
    {
        Write("Lib/A.cs", "class A { }");
        var solution = Open(("Lib(net8.0)", "Lib/Lib.csproj", ["Lib/A.cs"]), ("Lib(net10.0)", "Lib/Lib.csproj", ["Lib/A.cs"]));

        Write("Lib/New.cs", "class New { }");
        var result = await Apply(solution, "Lib/New.cs");

        Assert.NotNull(result.Solution);
        Assert.Equal(2, result.Solution!.GetDocumentIdsWithFilePath(Full("Lib/New.cs")).Length);
    }

    [Fact]
    public async Task NewFile_OutsideEveryProjectFolder_NeedsAFullReload()
    {
        Write("Lib/A.cs", "class A { }");
        var solution = Open(("Lib", "Lib/Lib.csproj", ["Lib/A.cs"]));

        Write("Shared/Linked.cs", "class Linked { }");
        var result = await Apply(solution, "Shared/Linked.cs");

        Assert.Null(result.Solution);
        Assert.Contains("Linked.cs", result.FullReloadReason);
    }

    /// <summary>The SDK glob of an outer project also picks up a nested project's files.</summary>
    [Fact]
    public async Task NewFile_UnderNestedProjectFolders_NeedsAFullReload()
    {
        Write("Outer/A.cs", "class A { }");
        Write("Outer/Inner/B.cs", "class B { }");
        var solution = Open(("Outer", "Outer/Outer.csproj", ["Outer/A.cs"]), ("Inner", "Outer/Inner/Inner.csproj", ["Outer/Inner/B.cs"]));

        Write("Outer/Inner/New.cs", "class New { }");
        var result = await Apply(solution, "Outer/Inner/New.cs");

        Assert.Null(result.Solution);
    }

    [Theory]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n    <Compile Remove=\"Legacy/**\" />\n  </ItemGroup>\n</Project>")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>\n  </PropertyGroup>\n</Project>")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <BaseOutputPath>out/</BaseOutputPath>\n  </PropertyGroup>\n</Project>")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <BaseIntermediateOutputPath>tmp/</BaseIntermediateOutputPath>\n  </PropertyGroup>\n</Project>")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\">\n  <Import Project=\"custom.targets\" />\n</Project>")]
    [InlineData("<Project ToolsVersion=\"15.0\">\n</Project>")]
    public async Task NewFile_InAProjectThatMayNotUseTheDefaultGlob_NeedsAFullReload(string csproj)
    {
        Write("Lib/Lib.csproj", csproj);
        Write("Lib/A.cs", "class A { }");
        var solution = Open(("Lib", "Lib/Lib.csproj", ["Lib/A.cs"]));

        Write("Lib/Legacy/New.cs", "class New { }");
        var result = await Apply(solution, "Lib/Legacy/New.cs");

        Assert.Null(result.Solution);
    }

    [Fact]
    public async Task NewFile_WhenADirectoryBuildFileCustomisesItems_NeedsAFullReload()
    {
        Write("Directory.Build.props", "<Project>\n  <PropertyGroup>\n    <DefaultItemExcludes>$(DefaultItemExcludes);Generated/**</DefaultItemExcludes>\n  </PropertyGroup>\n</Project>");
        Write("Lib/A.cs", "class A { }");
        var solution = Open(("Lib", "Lib/Lib.csproj", ["Lib/A.cs"]));

        Write("Lib/Generated/New.cs", "class New { }");
        var result = await Apply(solution, "Lib/Generated/New.cs");

        Assert.Null(result.Solution);
    }

    /// <summary>Another project may link files from this folder via a custom Compile glob.</summary>
    [Fact]
    public async Task NewFile_WhenSiblingProjectLinksSources_NeedsAFullReload()
    {
        Write("A/Existing.cs", "class Existing { }");
        Write("B/B.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n    <Compile Include=\"../A/**/*.cs\" />\n  </ItemGroup>\n</Project>\n");
        Write("B/Own.cs", "class Own { }");
        var solution = Open(
            ("A", "A/A.csproj", ["A/Existing.cs"]),
            ("B", "B/B.csproj", ["B/Own.cs", "A/Existing.cs"]));

        Write("A/New.cs", "class New { }");
        var result = await Apply(solution, "A/New.cs");

        Assert.Null(result.Solution);
    }

    /// <summary>The SDK excludes dot-folders inside a project from its default glob.</summary>
    [Fact]
    public async Task NewFile_InAHiddenFolder_NeedsAFullReload()
    {
        Write("Lib/A.cs", "class A { }");
        var solution = Open(("Lib", "Lib/Lib.csproj", ["Lib/A.cs"]));

        Write("Lib/.scratch/New.cs", "class New { }");
        var result = await Apply(solution, "Lib/.scratch/New.cs");

        Assert.Null(result.Solution);
    }

    // ---------------- Folders ----------------

    [Fact]
    public async Task DeletedFolder_RemovesEveryDocumentUnderIt()
    {
        Write("Lib/A.cs", "class A { }");
        Write("Lib/Sub/B.cs", "class B { }");
        Write("Lib/Sub/Deeper/C.cs", "class C { }");
        var solution = Open(("Lib", "Lib/Lib.csproj", ["Lib/A.cs", "Lib/Sub/B.cs", "Lib/Sub/Deeper/C.cs"]));

        Directory.Delete(Full("Lib/Sub"), recursive: true);
        var result = await Apply(solution, "Lib/Sub");

        Assert.NotNull(result.Solution);
        Assert.Equal(2, result.FilesApplied);
        Assert.Equal(new[] { "A.cs" }, result.Solution!.Projects.Single().Documents.Select(d => d.Name));
    }

    /// <summary>A folder move raises one event per folder name and none for the files it carries.</summary>
    [Fact]
    public async Task MovedFolder_MovesItsDocuments()
    {
        Write("Lib/A.cs", "class A { }");
        Write("Lib/Old/B.cs", "class B { }");
        var solution = Open(("Lib", "Lib/Lib.csproj", ["Lib/A.cs", "Lib/Old/B.cs"]));

        Directory.Move(Full("Lib/Old"), Full("Lib/New"));
        var result = await Apply(solution, "Lib/Old", "Lib/New");

        Assert.NotNull(result.Solution);
        Assert.Empty(result.Solution!.GetDocumentIdsWithFilePath(Full("Lib/Old/B.cs")));
        var moved = result.Solution.GetDocument(result.Solution.GetDocumentIdsWithFilePath(Full("Lib/New/B.cs")).Single())!;
        Assert.Equal(new[] { "New" }, moved.Folders);
    }

    // ---------------- Build inputs ----------------

    [Theory]
    [InlineData("Lib/Lib.csproj")]
    [InlineData("Test.slnx")]
    [InlineData("Test.sln")]
    [InlineData("Directory.Build.props")]
    [InlineData("Lib/Directory.Build.targets")]
    [InlineData("Directory.Packages.props")]
    public async Task BuildInputChange_NeedsAFullReload(string path)
    {
        Write("Lib/A.cs", "class A { }");
        var solution = Open(("Lib", "Lib/Lib.csproj", ["Lib/A.cs"]));

        var result = await Apply(solution, path);

        Assert.Null(result.Solution);
        Assert.Contains(Path.GetFileName(path), result.FullReloadReason);
    }

    /// <summary>A batch is all or nothing: one change that needs MSBuild sends the whole batch there.</summary>
    [Fact]
    public async Task Batch_WithOneUnattributableFile_AppliesNoneOfIt()
    {
        Write("Lib/A.cs", "class A { }");
        var solution = Open(("Lib", "Lib/Lib.csproj", ["Lib/A.cs"]));

        Write("Lib/A.cs", "class A { int x; }");
        Write("Loose.cs", "class Loose { }");
        var result = await Apply(solution, "Lib/A.cs", "Loose.cs");

        Assert.Null(result.Solution);
    }

    [Theory]
    [InlineData("Lib/bin/Debug/A.cs", true)]
    [InlineData("Lib/obj/Debug/net10.0/Lib.AssemblyInfo.cs", true)]
    [InlineData("Lib/obj", true)]
    [InlineData(".worktrees/task/Lib/Lib.csproj", true)]
    [InlineData(".claude/worktrees/task/App.slnx", true)]
    [InlineData(".git/worktrees/task", true)]
    [InlineData("Lib/worktrees/Example.cs", false)]
    [InlineData("Lib/Binder.cs", false)]
    [InlineData("Lib/Objects/A.cs", false)]
    public void BuildOutput_IsIgnored(string relative, bool ignored) =>
        Assert.Equal(ignored, IncrementalWorkspaceUpdater.IsIgnored(_root, Full(relative)));

    [Fact]
    public void BuildOutput_IsMeasuredFromTheRoot_SoASolutionUnderABinFolderIsStillWatched()
    {
        var root = Path.Combine(_root, "bin", "Repo");
        Assert.False(IncrementalWorkspaceUpdater.IsIgnored(root, Path.Combine(root, "Lib", "A.cs")));
    }

    [Fact]
    public void AWorktreeServer_WatchesItsOwnSources()
    {
        var root = Path.Combine(_root, ".worktrees", "task");
        Assert.False(IncrementalWorkspaceUpdater.IsIgnored(root, Path.Combine(root, "Lib", "A.cs")));
    }
}
