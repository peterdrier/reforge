using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Reforge.Tests;

/// <summary>
/// One project of an ad-hoc solution: its source, what the workspace hands its compilation
/// (<paramref name="References"/>, as MSBuild would after flowing transitive references) and what
/// its csproj declares (<paramref name="Declares"/>, the references when null).
/// </summary>
internal sealed record AdhocProject(string Name, string Source, string[] References, string[]? Declares = null,
    OutputKind Kind = OutputKind.DynamicallyLinkedLibrary);

/// <summary>Scores a solution of ad-hoc projects whose csproj files are written to disk.</summary>
internal static class AdhocProjects
{
    private static readonly Lazy<MetadataReference[]> RuntimeReferences = new(() =>
        (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(p))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToArray());

    public static Task<ScoreReport> ScoreAsync(params AdhocProject[] projects) =>
        ScoreAsync(SurfaceScoreConfig.Default(), projects);

    public static async Task<ScoreReport> ScoreAsync(SurfaceScoreConfig config, params AdhocProject[] projects)
    {
        var dir = Directory.CreateTempSubdirectory("reforge-adhoc-").FullName;
        try
        {
            var ids = projects.ToDictionary(p => p.Name, p => ProjectId.CreateNewId(p.Name), StringComparer.Ordinal);
            var infos = new List<ProjectInfo>();
            foreach (var p in projects)
            {
                var csproj = Path.Combine(dir, p.Name + ".csproj");
                File.WriteAllText(csproj, string.Join("\n", new[] { "<Project Sdk=\"Microsoft.NET.Sdk\">", "  <ItemGroup>" }
                    .Concat((p.Declares ?? p.References).Select(d => $"    <ProjectReference Include=\"{d}.csproj\" />"))
                    .Concat(new[] { "  </ItemGroup>", "</Project>" })));
                var file = Path.Combine(dir, p.Name, p.Name + ".cs");
                infos.Add(ProjectInfo.Create(ids[p.Name], VersionStamp.Create(), p.Name, p.Name, LanguageNames.CSharp,
                    filePath: csproj,
                    compilationOptions: new CSharpCompilationOptions(p.Kind),
                    documents: new[]
                    {
                        DocumentInfo.Create(DocumentId.CreateNewId(ids[p.Name]), Path.GetFileName(file), filePath: file,
                            loader: TextLoader.From(TextAndVersion.Create(SourceText.From(p.Source), VersionStamp.Create(), file)))
                    },
                    projectReferences: p.References.Select(r => new ProjectReference(ids[r])),
                    metadataReferences: RuntimeReferences.Value));
            }

            using var workspace = new AdhocWorkspace();
            var solution = workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
                filePath: Path.Combine(dir, "Adhoc.slnx"), projects: infos));
            foreach (var project in solution.Projects)
            {
                var errors = (await project.GetCompilationAsync())!.GetDiagnostics()
                    .Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                Assert.True(errors.Count == 0, $"{project.Name} does not compile: {string.Join("; ", errors.Take(3))}");
            }
            return await new SurfaceScoreEngine(config, dir).ScoreAsync(solution, CancellationToken.None);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    public static IEnumerable<ScoreEntry> Entries(this ScoreReport report, string rule) =>
        report.Groups.Values.SelectMany(g => g.Entries).Where(e => e.Rule == rule);

    public static int Points(this ScoreReport report, string rule) => report.ByRule.GetValueOrDefault(rule);
}
