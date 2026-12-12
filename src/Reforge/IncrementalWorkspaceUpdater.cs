using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Reforge;

/// <summary>
/// Applies a batch of changed paths to a hot <see cref="Solution"/> without re-running MSBuild, or
/// says a full reload is needed. Every decision is made against the disk, not against the
/// watcher's event kinds: editors save through temp files and renames, so "Created" often means
/// "edited" and a directory move raises one event for the folder and none for the files in it.
/// </summary>
/// <remarks>
/// Correctness over coverage. Anything this cannot attribute exactly — a build input, a new file no
/// single SDK-style project unambiguously globs, a read that keeps failing — returns a full-reload
/// verdict rather than a guess. The input solution is never mutated, so a refusal part-way through
/// a batch leaves nothing half-applied.
/// </remarks>
internal static class IncrementalWorkspaceUpdater
{
    /// <summary>The outcome of one batch.</summary>
    /// <param name="Solution">The updated solution, or null when a full reload is required.</param>
    /// <param name="FilesApplied">How many files changed the solution; 0 means nothing to swap.</param>
    /// <param name="FullReloadReason">Why the batch could not be applied incrementally.</param>
    internal readonly record struct Result(Solution? Solution, int FilesApplied, string? FullReloadReason)
    {
        public static Result FullReload(string reason) => new(null, 0, reason);
    }

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>File names that change what MSBuild evaluates. Any one of them means a full reload.</summary>
    internal static readonly string[] BuildInputNames =
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"];

    private static readonly string[] BuildInputExtensions = [".csproj", ".sln", ".slnx", ".slnf"];

    /// <summary>
    /// Anything in a project file or Directory.Build file that can change which <c>.cs</c> files the
    /// SDK's default glob picks up. Deliberately broad: a false positive costs one full reload.
    /// </summary>
    private static readonly Regex GlobOverride = new(
        @"<Compile[\s>/]|<Import[\s>]|EnableDefault(Compile)?Items|DefaultItemExcludes|DefaultExcludesInProjectFolder|BaseOutputPath|BaseIntermediateOutputPath|OutputPath|IntermediateOutputPath|ArtifactsPath|UseArtifactsOutput",
        RegexOptions.CultureInvariant);

    internal static bool IsBuildInput(string path)
    {
        var name = Path.GetFileName(path);
        return BuildInputNames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
               || BuildInputExtensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Ignore build output, Git metadata and nested worktrees. Measure from the watch root
    /// so opening a solution inside a worktree still watches its own files.
    /// </summary>
    internal static bool IsIgnored(string root, string path)
    {
        var parts = Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Equals("bin", StringComparison.OrdinalIgnoreCase) || parts[i].Equals("obj", StringComparison.OrdinalIgnoreCase)
                || parts[i].Equals(".git", PathComparison) || parts[i].Equals(".worktrees", PathComparison)
                || (i > 0 && parts[i - 1].Equals(".claude", PathComparison) && parts[i].Equals("worktrees", PathComparison)))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Reconciles <paramref name="solution"/> with the current disk state of every changed path.
    /// A path may be a file or a directory, and may no longer exist.
    /// </summary>
    internal static async Task<Result> ApplyAsync(Solution solution, IEnumerable<string> changedPaths, CancellationToken ct)
    {
        var root = Path.GetDirectoryName(solution.FilePath) ?? Directory.GetCurrentDirectory();

        // Expand every changed path into the .cs files it could affect. A directory event stands
        // for every file under it: the documents the solution has there, and the files now on disk.
        var files = new HashSet<string>(PathComparer);
        foreach (var raw in changedPaths)
        {
            var path = Path.GetFullPath(raw);
            if (IsBuildInput(path))
                return Result.FullReload($"{Path.GetFileName(path)} changed");

            if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                files.Add(path);

            if (!File.Exists(path))
            {
                files.UnionWith(DocumentPathsUnder(solution, path));
                if (Directory.Exists(path))
                {
                    try { files.UnionWith(SourceFilesUnder(root, path)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        return Result.FullReload($"could not enumerate {path}: {ex.Message}");
                    }
                }
            }
        }

        var applied = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var ids = solution.GetDocumentIdsWithFilePath(file);
            if (ids.IsEmpty && IsIgnored(root, file)) continue;
            if (ids.Any(id => solution.GetDocument(id) is null))
                return Result.FullReload($"{Path.GetFileName(file)} is not a regular source document");

            var exists = File.Exists(file);
            if (ids.IsEmpty && !exists)
                continue; // a temp file that came and went

            if (!exists)
            {
                solution = solution.RemoveDocuments(ids);
                applied++;
                continue;
            }

            SourceText? previous = null;
            if (!ids.IsEmpty) solution.GetDocument(ids[0])!.TryGetText(out previous);

            var text = await TryReadTextAsync(file, previous, ct);
            if (text is null)
                return Result.FullReload($"could not read {file}");

            if (!ids.IsEmpty)
            {
                if (previous is not null && previous.ContentEquals(text))
                    continue; // saved without a change, or swept in by a directory event

                // One path maps to several documents in a multi-targeted project: one per target.
                solution = solution.WithDocumentText(ids, text);
                applied++;
                continue;
            }

            var owners = FindOwningProjects(solution, file);
            if (owners is null)
                return Result.FullReload($"no single SDK-style project unambiguously includes new file {file}");

            var projectDir = Path.GetDirectoryName(owners[0].FilePath)!;
            var folders = Path.GetRelativePath(projectDir, file).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[..^1];
            foreach (var project in owners)
                solution = solution.AddDocument(DocumentId.CreateNewId(project.Id, file), Path.GetFileName(file), text, folders, file);
            applied++;
        }

        return new Result(solution, applied, null);
    }

    private static IEnumerable<string> DocumentPathsUnder(Solution solution, string directory)
    {
        var prefix = Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar;
        return solution.Projects.SelectMany(p => p.Documents)
            .Select(d => d.FilePath)
            .Where(p => p is not null && p.StartsWith(prefix, PathComparison))
            .Select(p => p!);
    }

    private static IEnumerable<string> SourceFilesUnder(string root, string directory) =>
        Directory.EnumerateFiles(directory, "*.cs", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
            .Where(f => !IsIgnored(root, f));

    /// <summary>
    /// The projects a new file belongs to under the SDK's default <c>**/*.cs</c> glob, or null when
    /// that is not certain: no project folder contains it, more than one does (nested projects both
    /// glob it), the project or a Directory.Build file customises compile items, or the file sits in
    /// a hidden folder the SDK excludes. Several projects come back only for one multi-targeted
    /// project file — MSBuildWorkspace loads one project per target framework.
    /// </summary>
    internal static IReadOnlyList<Project>? FindOwningProjects(Solution solution, string file)
    {
        var candidates = solution.Projects
            .Where(p => p.Language == LanguageNames.CSharp && p.FilePath is not null
                        && file.StartsWith(Path.GetDirectoryName(p.FilePath)! + Path.DirectorySeparatorChar, PathComparison))
            .ToList();

        if (candidates.Select(p => p.FilePath).Distinct(PathComparer).Count() != 1)
            return null;

        var projectFile = candidates[0].FilePath!;
        var projectDir = Path.GetDirectoryName(projectFile)!;

        var folders = Path.GetRelativePath(projectDir, file).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[..^1];
        if (folders.Any(f => f.StartsWith('.')))
            return null;

        if (!UsesDefaultCompileGlob(projectFile))
            return null;

        // Another project may link files outside its own directory (e.g. `<Compile Include="../A/**/*.cs" />`
        // or a shared `<Import>`). Fall back to MSBuild unless every other C# project also relies purely
        // on the SDK default glob.
        foreach (var otherProjectFile in solution.Projects
                     .Where(p => p.Language == LanguageNames.CSharp && p.FilePath is not null)
                     .Select(p => p.FilePath!)
                     .Distinct(PathComparer))
        {
            if (PathComparer.Equals(otherProjectFile, projectFile)) continue;
            if (!UsesDefaultCompileGlob(otherProjectFile))
                return null;
        }

        return candidates;
    }

    internal static bool UsesDefaultCompileGlob(string projectFile)
    {
        try
        {
            var project = File.ReadAllText(projectFile);
            if (!project.Contains("Sdk=", StringComparison.Ordinal) || GlobOverride.IsMatch(project))
                return false;

            for (var dir = new DirectoryInfo(Path.GetDirectoryName(projectFile)!); dir is not null; dir = dir.Parent)
                foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets" })
                {
                    var path = Path.Combine(dir.FullName, name);
                    if (File.Exists(path) && GlobOverride.IsMatch(File.ReadAllText(path)))
                        return false;
                }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads a file's current text, retrying briefly while an editor or build still holds it open.
    /// Null when it cannot be read; the caller falls back to a full reload rather than keep stale text.
    /// </summary>
    private static async Task<SourceText?> TryReadTextAsync(string path, SourceText? previous, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return SourceText.From(stream, previous?.Encoding, previous?.ChecksumAlgorithm ?? SourceHashAlgorithm.Sha256);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 5) return null;
                await Task.Delay(50 * attempt, ct);
            }
        }
    }
}
