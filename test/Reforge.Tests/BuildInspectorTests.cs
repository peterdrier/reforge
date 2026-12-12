using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Reforge.Tests;

public class BuildInspectorTests
{
    // Compile as a library: the default (console app) output kind would emit CS5001
    // ("no Main method"), which is exactly the kind of error CountErrors counts.
    private static Compilation Compile(string source) =>
        CSharpCompilation.Create("t",
            new[] { CSharpSyntaxTree.ParseText(source) },
            new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    [Fact]
    public void CountErrors_CleanSource_IsZero()
    {
        var comp = Compile("public sealed class Ok { public int X { get; set; } }");
        var (errors, unresolved) = BuildInspector.CountErrors(new[] { comp }, CancellationToken.None);
        Assert.Equal(0, errors);
        Assert.Equal(0, unresolved);
    }

    [Fact]
    public void CountErrors_UnresolvedBaseType_CountsErrorAndUnresolved()
    {
        // `Undefined` is not declared -> CS0246 (type or namespace not found).
        var comp = Compile("public sealed class Broken : Undefined { }");
        var (errors, unresolved) = BuildInspector.CountErrors(new[] { comp }, CancellationToken.None);
        Assert.True(errors >= 1, $"expected >=1 error, got {errors}");
        Assert.True(unresolved >= 1, $"expected >=1 unresolved, got {unresolved}");
    }

    [Fact]
    public void AppearsUnbuilt_ProjectWithObjCsArtifacts_IsFalse()
    {
        var dir = Path.Combine(Path.GetTempPath(), "reforge-bi-built-" + Guid.NewGuid().ToString("N"));
        var objDir = Path.Combine(dir, "obj", "Debug", "net10.0");
        Directory.CreateDirectory(objDir);
        File.WriteAllText(Path.Combine(objDir, "Proj.GlobalUsings.g.cs"), "// generated");
        var projPath = Path.Combine(dir, "Proj.csproj");
        File.WriteAllText(projPath, "<Project/>");
        try
        {
            Assert.False(BuildInspector.AppearsUnbuilt(new[] { (string?)projPath }));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void AppearsUnbuilt_ProjectWithoutObjArtifacts_IsTrue()
    {
        var dir = Path.Combine(Path.GetTempPath(), "reforge-bi-unbuilt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var projPath = Path.Combine(dir, "Proj.csproj");
        File.WriteAllText(projPath, "<Project/>");
        try
        {
            Assert.True(BuildInspector.AppearsUnbuilt(new[] { (string?)projPath }));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void AppearsUnbuilt_NoKnownPaths_IsFalse()
    {
        Assert.False(BuildInspector.AppearsUnbuilt(new string?[] { null, "" }));
    }

    /// <summary>Restored and built layouts: a sibling obj/, and UseArtifactsOutput's artifacts/obj/&lt;Project&gt;/ at the repo root.</summary>
    [Theory]
    [InlineData("src/Proj/obj/project.assets.json")]
    [InlineData("artifacts/obj/Proj/project.assets.json")]
    [InlineData("artifacts/obj/Proj/debug/Proj.AssemblyInfo.cs")]
    [InlineData("src/Proj/artifacts/obj/Proj/project.assets.json")]
    public void AppearsUnbuilt_RestoreOrBuildOutputInEitherLayout_IsFalse(string artifact)
    {
        var root = Path.Combine(Path.GetTempPath(), "reforge-bi-layout-" + Guid.NewGuid().ToString("N"));
        var projPath = Path.Combine(root, "src", "Proj", "Proj.csproj");
        var file = Path.Combine(root, artifact.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(projPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(projPath, "<Project/>");
        File.WriteAllText(file, "{}");
        try
        {
            Assert.False(BuildInspector.AppearsUnbuilt(new[] { (string?)projPath }));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void AppearsUnbuilt_ArtifactsForAnotherProjectOnly_IsTrue()
    {
        var root = Path.Combine(Path.GetTempPath(), "reforge-bi-other-" + Guid.NewGuid().ToString("N"));
        var projPath = Path.Combine(root, "src", "Proj", "Proj.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(projPath)!);
        Directory.CreateDirectory(Path.Combine(root, "artifacts", "obj", "Other"));
        File.WriteAllText(projPath, "<Project/>");
        File.WriteAllText(Path.Combine(root, "artifacts", "obj", "Other", "project.assets.json"), "{}");
        try
        {
            Assert.True(BuildInspector.AppearsUnbuilt(new[] { (string?)projPath }));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // ---------------- Load failures vs MSBuild warnings ----------------

    private const string Web = @"C:\repo\src\Web\Web.csproj";
    private static readonly HashSet<string> Loaded = new(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(Web) };

    private static string MsbuildFailed(string project, string message) =>
        $"Msbuild failed when processing the file '{project}' with message: {message}";

    /// <summary>The messages MSBuildWorkspace reported on eShopOnWeb, MediatR and AutoMapper, all on projects that loaded.</summary>
    [Theory]
    [InlineData("Package 'Azure.Identity' 1.10.4 has a known moderate severity vulnerability, https://github.com/advisories/GHSA-m5vv-6r4h-3vj9")]
    [InlineData("Package 'System.Text.Json' 8.0.3 has a known high severity vulnerability, https://github.com/advisories/GHSA-8g4q-xg66-9fp4")]
    [InlineData("Microsoft.Extensions.Telemetry.Abstractions 10.0.0 doesn't support net472 and has not been tested with it. Consider upgrading your TargetFramework to net8.0 or later.")]
    [InlineData("Package 'Legacy 1.0.0' was restored using '.NETFramework,Version=v4.6.1, .NETFramework,Version=v4.8' instead of the project target framework 'net8.0'. This package may not be fully compatible with your project.")]
    public void IsLoadFailure_NuGetWarningOnALoadedProject_IsNot(string warning) =>
        Assert.False(BuildInspector.IsLoadFailure(MsbuildFailed(Web, warning), Loaded));

    [Theory]
    [InlineData(@"Cannot open project 'C:\repo\docker-compose.dcproj' because the file extension '.dcproj' is not associated with a language.")]
    [InlineData(@"Cannot open project 'C:\repo\db\Db.sqlproj' because the file extension '.sqlproj' is not associated with a language.")]
    public void IsLoadFailure_NonCSharpProjectFile_IsNot(string message) =>
        Assert.False(BuildInspector.IsLoadFailure(message, Loaded));

    /// <summary>A warning is only harmless on a project that is there; the same text on one that is not is a project lost.</summary>
    [Fact]
    public void IsLoadFailure_NuGetWarningOnAProjectNotInTheWorkspace_Is() =>
        Assert.True(BuildInspector.IsLoadFailure(
            MsbuildFailed(@"C:\repo\src\Gone\Gone.csproj", "Package 'X' 1.0.0 has a known high severity vulnerability, https://example"), Loaded));

    /// <summary>Real evaluation failures from the calibration corpus (Humanizer, modular-monolith) still count, loaded or not.</summary>
    [Theory]
    [InlineData("The \"Nerdbank.GitVersioning.Tasks.GetBuildVersion\" task failed unexpectedly.")]
    [InlineData("The current SDK bundles target framework '11.0' which is not supported by MSBuild.Sdk.SqlProj.")]
    [InlineData("The SDK 'Microsoft.NET.Sdk.Missing' specified could not be found.")]
    public void IsLoadFailure_EvaluationErrorOnALoadedProject_Is(string error) =>
        Assert.True(BuildInspector.IsLoadFailure(MsbuildFailed(Web, error), Loaded));

    [Theory]
    [InlineData(@"Project file not found: 'C:\repo\src\Gone\Gone.csproj'")]
    [InlineData(@"Failed to load solution: 'C:\repo\All.sln'")]
    [InlineData("Something nobody anticipated")]
    public void IsLoadFailure_MissingProjectOrUnrecognisedMessage_Is(string message) =>
        Assert.True(BuildInspector.IsLoadFailure(message, Loaded));

    [Fact]
    public void DescribeDegraded_UnbuiltWording_MentionsDotnetBuild()
    {
        var h = new BuildHealth(Degraded: true, CompilationErrorCount: 142, UnresolvedReferenceCount: 37, AppearsUnbuilt: true);
        var msg = BuildInspector.DescribeDegraded(h);
        Assert.Contains("unbuilt", msg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("dotnet build", msg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("142", msg);
    }

    [Fact]
    public void DescribeDegraded_ErrorsButBuilt_MentionsCompileErrors()
    {
        var h = new BuildHealth(Degraded: true, CompilationErrorCount: 3, UnresolvedReferenceCount: 0, AppearsUnbuilt: false);
        var msg = BuildInspector.DescribeDegraded(h);
        Assert.Contains("3", msg);
        Assert.Contains("error", msg, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------- Build diagnostics: dedup / cap / ordering ----------------

    private static BuildDiagnostic Diag(string id, string project, string file, int line, string message) =>
        new(id, "Error", project, file, line, 1, message);

    [Fact]
    public void DedupAndCap_IdenticalIdFileLineMessage_CollapsesToOne()
    {
        var input = new[]
        {
            Diag("CS0246", "ProjA", "src/Foo.cs", 12, "type 'Bar' not found"),
            Diag("CS0246", "ProjA", "src/Foo.cs", 12, "type 'Bar' not found"),
        };

        var (diags, truncated) = BuildInspector.DedupAndCap(input, max: 25);

        Assert.Single(diags);
        Assert.Equal(0, truncated);
    }

    [Fact]
    public void DedupAndCap_DifferingOnAnyKeyField_AreKept()
    {
        var input = new[]
        {
            Diag("CS0246", "ProjA", "src/Foo.cs", 12, "type 'Bar' not found"),
            Diag("CS0103", "ProjA", "src/Foo.cs", 12, "type 'Bar' not found"), // different id
            Diag("CS0246", "ProjA", "src/Foo.cs", 13, "type 'Bar' not found"), // different line
            Diag("CS0246", "ProjA", "src/Other.cs", 12, "type 'Bar' not found"), // different file
            Diag("CS0246", "ProjA", "src/Foo.cs", 12, "type 'Baz' not found"), // different message
        };

        var (diags, truncated) = BuildInspector.DedupAndCap(input, max: 25);

        Assert.Equal(5, diags.Count);
        Assert.Equal(0, truncated);
    }

    [Fact]
    public void DedupAndCap_OverCap_TruncatesAndReportsCount()
    {
        var input = Enumerable.Range(0, 5)
            .Select(i => Diag("CS0246", "ProjA", $"src/F{i}.cs", 1, "boom"))
            .ToArray();

        var (diags, truncated) = BuildInspector.DedupAndCap(input, max: 2);

        Assert.Equal(2, diags.Count);
        Assert.Equal(3, truncated);
    }

    [Fact]
    public void DedupAndCap_ZeroMax_IsUnlimited()
    {
        var input = Enumerable.Range(0, 40)
            .Select(i => Diag("CS0246", "ProjA", $"src/F{i}.cs", 1, "boom"))
            .ToArray();

        var (diags, truncated) = BuildInspector.DedupAndCap(input, max: 0);

        Assert.Equal(40, diags.Count);
        Assert.Equal(0, truncated);
    }

    [Fact]
    public void DedupAndCap_OrdersByProjectThenFileThenLine()
    {
        var input = new[]
        {
            Diag("CS1", "ProjB", "src/a.cs", 5, "m"),
            Diag("CS2", "ProjA", "src/b.cs", 1, "m"),
            Diag("CS3", "ProjA", "src/a.cs", 9, "m"),
            Diag("CS4", "ProjA", "src/a.cs", 2, "m"),
        };

        var (diags, _) = BuildInspector.DedupAndCap(input, max: 0);

        Assert.Collection(diags,
            d => Assert.Equal(("ProjA", "src/a.cs", 2), (d.Project, d.File, d.Line)),
            d => Assert.Equal(("ProjA", "src/a.cs", 9), (d.Project, d.File, d.Line)),
            d => Assert.Equal(("ProjA", "src/b.cs", 1), (d.Project, d.File, d.Line)),
            d => Assert.Equal(("ProjB", "src/a.cs", 5), (d.Project, d.File, d.Line)));
    }

    [Fact]
    public void CollectDiagnostics_UnresolvedType_CapturesCodeFileLineMessageProject()
    {
        var source = "public sealed class Broken : Undefined { }";
        var tree = CSharpSyntaxTree.ParseText(source, path: "/sln/src/Broken.cs");
        var comp = CSharpCompilation.Create("t",
            new[] { tree },
            new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var (diags, truncated) = BuildInspector.CollectDiagnostics(
            new (Compilation, string)[] { (comp, "MyProject") }, solutionDirectory: "/sln", max: 25, CancellationToken.None);

        Assert.Equal(0, truncated);
        var cs0246 = Assert.Single(diags, d => d.Id == "CS0246");
        Assert.Equal("MyProject", cs0246.Project);
        Assert.Equal("src/Broken.cs", cs0246.File); // solution-relative, forward slashes
        Assert.Equal(1, cs0246.Line);
        Assert.Contains("Undefined", cs0246.Message);
        Assert.Equal("Error", cs0246.Severity);
    }
}

/// <summary>
/// The load count end to end, through a real MSBuildWorkspace open. In the SampleSolution collection
/// because <see cref="WorkspaceHelper.OpenSolutionAsync"/> returns the hot solution other tests in it set.
/// </summary>
[Collection("SampleSolution")]
public class WorkspaceLoadFailureTests
{
    /// <summary>A docker-compose project is not C# and is not a load failure; a listed csproj that is missing is.</summary>
    [Fact]
    public async Task Open_NonCSharpProjectIsNotCounted_MissingProjectIs()
    {
        var dir = Path.Combine(Path.GetTempPath(), "reforge-load-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "docker-compose.dcproj"), "<Project />");
            var sln = Path.Combine(dir, "Mixed.sln");
            File.WriteAllText(sln, """
                Microsoft Visual Studio Solution File, Format Version 12.00
                Project("{E53339B2-1760-4266-BCC7-CA923CBCF16C}") = "docker-compose", "docker-compose.dcproj", "{11111111-1111-1111-1111-111111111111}"
                EndProject
                Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "Gone", "src\Gone\Gone.csproj", "{22222222-2222-2222-2222-222222222222}"
                EndProject
                """.Replace("\n", "\r\n"));

            var (solution, handle) = await WorkspaceHelper.OpenSolutionAsync(sln);
            using (handle)
            {
                var (failures, messages, loaded, total) = BuildInspector.InspectLoad(solution);

                Assert.Contains(WorkspaceHelper.SnapshotOf(solution)!.Diagnostics,
                    diagnostic => diagnostic.Message.Contains(".dcproj", StringComparison.Ordinal));
                Assert.Equal((1, 0, 1), (failures, loaded, total));
                var message = Assert.Single(messages);
                Assert.StartsWith("Project file not found", message, StringComparison.Ordinal);
                Assert.Contains("Gone.csproj", message, StringComparison.Ordinal);
            }
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
