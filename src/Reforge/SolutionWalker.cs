using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace Reforge;

/// <summary>One production document, with the two things every syntax-walking command needs from it.</summary>
public readonly record struct SolutionDocument(
    Project Project,
    Document Document,
    SyntaxNode Root,
    SemanticModel Model);

/// <summary>
/// The walk every syntax-level command starts with: production projects, their documents, and each
/// document's root and semantic model.
/// </summary>
/// <remarks>
/// <para>
/// Extracted because it was written out longhand in every audit command — iterate projects, skip
/// anything named like a test, get the compilation, iterate documents, get root and model, null-guard
/// both, then descend. Issue #31 named this as the real duplication in this codebase: the top-scoring
/// symbols were, structurally, copies of one loop with different innermost bodies, and no rule charged
/// for it because the copies share a <i>shape</i> rather than lines.
/// </para>
/// <para>
/// A command that needs different filtering should not contort itself to use this. The analyzers
/// deliberately do not: <c>FileDependencyGraph</c> counts test LOC separately, <c>SnapshotAnalyzer</c>
/// excludes generated paths, <c>BuildInspector</c> wants diagnostics rather than syntax. Sharing a
/// preamble is worth it where the preamble is genuinely the same, and not otherwise.
/// </para>
/// </remarks>
public static class SolutionWalker
{
    /// <summary>
    /// Every document of every production project, with its root and semantic model. Documents whose
    /// root or model cannot be obtained are skipped, as each call site did individually.
    /// </summary>
    public static async IAsyncEnumerable<SolutionDocument> ProductionDocumentsAsync(
        Solution solution, [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var project in DistinctProjects(solution))
        {
            // Throw, do not `yield break`. Ending the sequence early turns cancellation into a
            // normal end-of-input, and every caller here accumulates findings and then formats
            // them — so a Ctrl+C mid-walk would print a partial audit and exit 0, which reads as
            // "no findings" to anything automated. Before this walk was extracted, the next
            // GetCompilationAsync or model await saw the cancelled token and threw; that behaviour
            // is preserved deliberately.
            ct.ThrowIfCancellationRequested();
            if (SolutionClassifier.IsTestProject(project)) continue;

            // Realizing the compilation is what makes the per-document semantic models cheap; it is
            // also the guard every call site used to write, so it stays.
            var compilation = await project.GetCompilationAsync(ct);
            if (compilation is null) continue;

            foreach (var document in project.Documents)
            {
                ct.ThrowIfCancellationRequested();

                var root = await document.GetSyntaxRootAsync(ct);
                var model = await document.GetSemanticModelAsync(ct);
                if (root is null || model is null) continue;

                yield return new SolutionDocument(project, document, root, model);
            }
        }
    }

    /// <summary>
    /// The solution's projects, each project file once. MSBuildWorkspace loads a multi-targeted project
    /// once per target framework, every copy with the same <see cref="Project.FilePath"/>, so a walk
    /// over <see cref="Solution.Projects"/> counts its files, LOC and findings once per target. Of the
    /// copies the one with the most documents is kept, ties to the ordinally first name, at the first
    /// copy's position. Projects without a file path (ad-hoc) are never merged.
    /// </summary>
    public static IReadOnlyList<Project> DistinctProjects(Solution solution)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var position = new Dictionary<string, int>(comparer);
        var result = new List<Project>();
        foreach (var project in solution.Projects)
        {
            if (project.FilePath is null)
            {
                result.Add(project);
                continue;
            }
            var key = Path.GetFullPath(project.FilePath);
            if (!position.TryGetValue(key, out var i))
            {
                position[key] = result.Count;
                result.Add(project);
            }
            else if (Preferred(project, result[i]))
                result[i] = project;
        }
        return result;
    }

    private static bool Preferred(Project candidate, Project kept)
    {
        var byDocuments = candidate.DocumentIds.Count.CompareTo(kept.DocumentIds.Count);
        return byDocuments != 0 ? byDocuments > 0 : string.CompareOrdinal(candidate.Name, kept.Name) < 0;
    }
}
