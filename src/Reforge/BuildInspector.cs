using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace Reforge;

/// <summary>
/// A single error-severity compiler diagnostic retained from the workspace compile, so a
/// degraded score can name WHICH errors it hit (file/line/CS-code/message), not just a count.
/// <see cref="Column"/> is captured for fidelity but not currently rendered by any format.
/// </summary>
public sealed record BuildDiagnostic(
    string Id,
    string Severity,
    string Project,
    string File,
    int Line,
    int Column,
    string Message);

/// <summary>
/// Build-health of an analyzed solution. When <see cref="Degraded"/> is true the
/// semantic model is incomplete (a project failed to load, or the solution did not compile
/// cleanly), so any score computed against it is partial. <see cref="AppearsUnbuilt"/> only flavors
/// the warning wording; it is not the authoritative degraded signal.
/// <see cref="Diagnostics"/> holds the deduped, capped list of the actual errors (empty
/// when not degraded); <see cref="DiagnosticsTruncated"/> is how many were dropped by the cap.
/// </summary>
public sealed record BuildHealth(
    bool Degraded,
    int CompilationErrorCount,
    int UnresolvedReferenceCount,
    bool AppearsUnbuilt)
{
    public IReadOnlyList<BuildDiagnostic> Diagnostics { get; init; } = Array.Empty<BuildDiagnostic>();
    public int DiagnosticsTruncated { get; init; }

    /// <summary>Projects MSBuild could not load, with the workspace's message for each.</summary>
    public int LoadFailures { get; init; }
    public IReadOnlyList<string> LoadFailureMessages { get; init; } = Array.Empty<string>();

    /// <summary>
    /// C# projects the solution file lists, and how many of those the workspace holds. A project
    /// that is missing contributes no types and no errors, so it deflates every metric silently.
    /// </summary>
    public int ProjectsLoaded { get; init; }
    public int ProjectsTotal { get; init; }

    /// <summary>True when every listed project loaded. Compile errors are the other half of <see cref="Degraded"/>.</summary>
    public bool LoadComplete => LoadFailures == 0 && ProjectsLoaded >= ProjectsTotal;
}

/// <summary>
/// Assesses whether a solution compiled cleanly. surface-score relies on a complete
/// semantic model; an unbuilt/erroring solution silently under-counts cross-project
/// rules (DI registration, cross-section service/interface, entity-return). This
/// inspector surfaces that state, and retains the actual error diagnostics so a degraded
/// score can name which errors it hit — not just how many.
/// </summary>
public static class BuildInspector
{
    // Canonical "didn't build / didn't restore" diagnostic codes:
    // CS0246 type-or-namespace not found, CS0234 name not in namespace,
    // CS0012 type defined in an unreferenced assembly.
    private static readonly HashSet<string> UnresolvedReferenceCodes =
        new(StringComparer.Ordinal) { "CS0246", "CS0234", "CS0012" };

    /// <summary>
    /// Inspects every project's compilation plus the on-disk build-artifact probe.
    /// Reuses Roslyn's per-project compilation cache, so calling this after the
    /// scoring passes adds no meaningful compilation cost. <paramref name="maxDiagnostics"/>
    /// caps the retained per-error list (0 = unlimited); the counts are never capped.
    /// </summary>
    public static async Task<BuildHealth> InspectAsync(Solution solution, int maxDiagnostics, CancellationToken ct)
    {
        // GetDiagnostics binds every method body and caches nothing, so each project's is taken once
        // and both the counts and the retained list are read off it.
        var solutionDir = LocationHelper.GetSolutionDirectory(solution);
        var raw = new List<BuildDiagnostic>();
        int errors = 0, unresolved = 0;
        foreach (var project in solution.Projects)
        {
            var compilation = await project.GetCompilationAsync(ct);
            if (compilation is null) continue;
            foreach (var d in compilation.GetDiagnostics(ct))
            {
                if (d.Severity != DiagnosticSeverity.Error) continue;
                errors++;
                if (UnresolvedReferenceCodes.Contains(d.Id)) unresolved++;
                raw.Add(ToBuildDiagnostic(d, project.Name, solutionDir));
            }
        }

        var appearsUnbuilt = AppearsUnbuilt(solution.Projects.Select(p => p.FilePath));
        var (diagnostics, truncated) = DedupAndCap(raw, maxDiagnostics);
        var (loadFailures, loadMessages, loaded, total) = InspectLoad(solution);

        return new BuildHealth(errors > 0 || loadFailures > 0 || loaded < total, errors, unresolved, appearsUnbuilt)
        {
            Diagnostics = diagnostics,
            DiagnosticsTruncated = truncated,
            LoadFailures = loadFailures,
            LoadFailureMessages = loadMessages,
            ProjectsLoaded = loaded,
            ProjectsTotal = total
        };
    }

    /// <summary>
    /// Load failures recorded when this solution was opened (see <see cref="IsLoadFailure"/>), and how
    /// many of the C# projects its solution file lists are in the workspace. Failures recorded for a
    /// different open in this process are not this solution's and are ignored.
    /// </summary>
    internal static (int Failures, IReadOnlyList<string> Messages, int Loaded, int Total) InspectLoad(Solution solution)
    {
        var snapshot = WorkspaceHelper.SnapshotOf(solution);
        var inWorkspace = new HashSet<string>(
            solution.Projects.Where(p => p.FilePath is not null).Select(p => Path.GetFullPath(p.FilePath!)),
            WorkspaceIdentity.PathComparer);
        IReadOnlyList<string>? listed = snapshot is not null
            ? snapshot.ListedProjects.IsDefault ? null : snapshot.ListedProjects
            : File.Exists(solution.FilePath) ? ListedProjects(solution.FilePath!) : null;
        // With no solution file to read (an in-memory workspace, or a kind this does not parse)
        // there is no list to check against, so only the failures count.
        var (loaded, total) = listed is null
            ? (inWorkspace.Count, inWorkspace.Count)
            : (listed.Count(inWorkspace.Contains), listed.Count);

        if (snapshot is null) return (0, Array.Empty<string>(), loaded, total);
        var failures = snapshot.Diagnostics.Where(d => d.Kind == WorkspaceDiagnosticKind.Failure)
            .Select(d => d.Message).Where(m => IsLoadFailure(m, inWorkspace)).ToList();
        return (failures.Count, failures, loaded, total);
    }

    // A filter can be complete for queries and scoring while excluding callers of an edited API.
    // Roslyn stores the parent manifest in Solution.FilePath, even for an open filter.
    internal static string? FilteredWriteRisk(Solution solution)
    {
        var snapshot = WorkspaceHelper.SnapshotOf(solution);
        if (snapshot is null || !snapshot.Identity.Path.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase))
            return null;

        const string unknown = "Cannot verify the parent solution of this filter. Use the full solution to apply changes.";
        if (solution.FilePath is not { } parent || parent.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase))
            return unknown;
        try
        {
            if (ListedProjects(parent) is not { } listed) return unknown;
            var loaded = solution.Projects.Select(p => p.FilePath).OfType<string>().Select(Path.GetFullPath);
            int excluded = listed.Except(loaded, WorkspaceIdentity.PathComparer).Count();
            return excluded == 0 ? null :
                $"Solution filter excludes {excluded} C# project(s) that may contain callers. Use --solution \"{parent}\" to apply changes.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return unknown;
        }
    }

    /// <summary>
    /// Whether a failure-kind workspace diagnostic means a C# project did not load. MSBuildWorkspace
    /// reports every MSBuild log item at that kind, warnings included, so the message decides. Not a
    /// failure: one about a non-C# project file (<c>.dcproj</c>, <c>.sqlproj</c>; reforge loads C#
    /// only), or a known NuGet or package warning about a C# project that is in the workspace
    /// (<paramref name="loadedProjects"/>, full paths). Anything else counts, so an unrecognised
    /// message still degrades the build.
    /// </summary>
    internal static bool IsLoadFailure(string message, IReadOnlySet<string> loadedProjects)
    {
        var named = NamedProjectFile.Match(message);
        if (!named.Success) return true;
        var path = named.Groups["path"].Value;
        if (!path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) return false;
        return !(NonFatalWarning.IsMatch(message) && loadedProjects.Contains(Path.GetFullPath(path)));
    }

    /// <summary>The project file a workspace message is about: its first quoted path ending in <c>proj</c>.</summary>
    private static readonly Regex NamedProjectFile = new(@"'(?<path>[^'\r\n]+?\.\w*proj)'", RegexOptions.CultureInvariant);

    /// <summary>
    /// MSBuild warnings the workspace reports as failures: NuGet audit (NU1901–NU1904), a package
    /// restored for another framework (NU1701), and a package that does not support the target
    /// framework (<c>SuppressTfmSupportBuildWarnings</c>).
    /// </summary>
    private static readonly Regex NonFatalWarning = new(
        @"has a known (?:low|moderate|high|critical) severity vulnerability" +
        @"|was restored using '[^']*' instead of the project target framework" +
        @"|doesn't support \S+ and has not been tested with it",
        RegexOptions.CultureInvariant);

    private static readonly Regex SlnProjectLine =
        new(@"^Project\(""\{[^}]+\}""\)\s*=\s*""[^""]*""\s*,\s*""(?<path>[^""]+)""", RegexOptions.Multiline);

    /// <summary>
    /// The full paths of the <c>.csproj</c> files a .sln, .slnx or .slnf lists, or null for any
    /// other file. Solution folders and other project kinds are left out: reforge loads C# only.
    /// </summary>
    internal static IReadOnlyList<string>? ListedProjects(string solutionPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(solutionPath))!;
        IEnumerable<string> relative;
        switch (Path.GetExtension(solutionPath).ToLowerInvariant())
        {
            case ".sln":
                relative = SlnProjectLine.Matches(File.ReadAllText(solutionPath)).Select(m => m.Groups["path"].Value);
                break;
            case ".slnx":
                relative = XDocument.Load(solutionPath).Descendants("Project")
                    .Select(p => (string?)p.Attribute("Path")).OfType<string>();
                break;
            case ".slnf":
                // The filter's project paths are relative to the solution it filters, not to itself.
                using (var json = JsonDocument.Parse(File.ReadAllText(solutionPath), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }))
                {
                    var sln = json.RootElement.GetProperty("solution");
                    var slnPath = sln.GetProperty("path").GetString() ?? "";
                    dir = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(dir, ToLocal(slnPath))))!;
                    relative = sln.GetProperty("projects").EnumerateArray().Select(p => p.GetString() ?? "").ToList();
                }
                break;
            default:
                return null;
        }

        return relative
            .Where(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .Select(p => Path.GetFullPath(Path.Combine(dir, ToLocal(p))))
            .Distinct(WorkspaceIdentity.PathComparer)
            .ToList();
    }

    /// <summary>Solution files write paths with backslashes; Linux and macOS need them flipped.</summary>
    private static string ToLocal(string path) => path.Replace('\\', Path.DirectorySeparatorChar);

    /// <summary>
    /// Retains the error-severity diagnostics (the detail the counts throw away) across the
    /// given per-project compilations, mapped to solution-relative <see cref="BuildDiagnostic"/>s,
    /// then deduped + capped via <see cref="DedupAndCap"/>.
    /// </summary>
    internal static (IReadOnlyList<BuildDiagnostic> Diagnostics, int Truncated) CollectDiagnostics(
        IEnumerable<(Compilation Compilation, string Project)> compilations,
        string solutionDirectory,
        int max,
        CancellationToken ct)
    {
        var raw = new List<BuildDiagnostic>();
        foreach (var (compilation, project) in compilations)
            foreach (var d in compilation.GetDiagnostics(ct))
            {
                if (d.Severity != DiagnosticSeverity.Error) continue;
                raw.Add(ToBuildDiagnostic(d, project, solutionDirectory));
            }
        return DedupAndCap(raw, max);
    }

    private static BuildDiagnostic ToBuildDiagnostic(Diagnostic d, string project, string solutionDirectory)
    {
        string file = "";
        int line = 0, column = 0;
        if (d.Location.IsInSource)
        {
            var span = d.Location.GetLineSpan();
            file = LocationHelper.NormalizePath(span.Path, solutionDirectory);
            line = span.StartLinePosition.Line + 1;     // 0-based -> 1-based
            column = span.StartLinePosition.Character + 1;
        }
        return new BuildDiagnostic(d.Id, d.Severity.ToString(), project, file, line, column, d.GetMessage());
    }

    /// <summary>
    /// Dedups identical diagnostics by (Id + file + line + message), orders deterministically
    /// by (project, file, line), and caps the result at <paramref name="max"/> (0 or negative =
    /// unlimited). Returns the kept list plus how many were dropped by the cap.
    /// </summary>
    internal static (IReadOnlyList<BuildDiagnostic> Diagnostics, int Truncated) DedupAndCap(
        IEnumerable<BuildDiagnostic> diagnostics, int max)
    {
        // Structural tuple key dedups on exactly (Id, file, line, message) — no delimiter,
        // so no field value can forge a match across a separator boundary.
        var seen = new HashSet<(string Id, string File, int Line, string Message)>();
        var deduped = new List<BuildDiagnostic>();
        foreach (var d in diagnostics)
        {
            if (seen.Add((d.Id, d.File, d.Line, d.Message)))
                deduped.Add(d);
        }

        deduped.Sort((a, b) =>
        {
            int c = string.CompareOrdinal(a.Project, b.Project);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.File, b.File);
            if (c != 0) return c;
            return a.Line.CompareTo(b.Line);
        });

        if (max <= 0 || deduped.Count <= max)
            return (deduped, 0);

        return (deduped.Take(max).ToList(), deduped.Count - max);
    }

    /// <summary>Counts error-severity diagnostics across the given compilations, and the unresolved-reference subset.</summary>
    internal static (int errors, int unresolved) CountErrors(IEnumerable<Compilation> compilations, CancellationToken ct)
    {
        int errors = 0, unresolved = 0;
        foreach (var compilation in compilations)
        {
            foreach (var d in compilation.GetDiagnostics(ct))
            {
                if (d.Severity != DiagnosticSeverity.Error) continue;
                errors++;
                if (UnresolvedReferenceCodes.Contains(d.Id)) unresolved++;
            }
        }
        return (errors, unresolved);
    }

    /// <summary>
    /// Best-effort: true when at least one project path is inspectable and none show
    /// restore or build artifacts (<c>project.assets.json</c> or any <c>*.cs</c>) in its
    /// intermediate directory: a sibling <c>obj/</c>, or under <c>UseArtifactsOutput</c>
    /// <c>artifacts/obj/&lt;ProjectName&gt;/</c> in the project's directory or any above it.
    /// Unknown/unreadable paths contribute nothing. All-unknown returns false (can't tell).
    /// </summary>
    internal static bool AppearsUnbuilt(IEnumerable<string?> projectFilePaths)
    {
        bool anyInspectable = false;
        foreach (var path in projectFilePaths)
        {
            if (string.IsNullOrEmpty(path)) continue;
            var dir = Path.GetDirectoryName(path);
            if (dir is null) continue;

            bool looksBuilt;
            try
            {
                looksBuilt = HasBuildOutput(Path.Combine(dir, "obj"))
                    || ArtifactsObjDirectories(dir, Path.GetFileNameWithoutExtension(path)).Any(HasBuildOutput);
            }
            catch
            {
                continue; // unreadable -> unknown, skip
            }

            anyInspectable = true;
            if (looksBuilt) return false; // at least one project built -> not "unbuilt"
        }
        return anyInspectable; // saw projects, none built -> appears unbuilt
    }

    private static bool HasBuildOutput(string objDir) =>
        Directory.Exists(objDir)
        && (File.Exists(Path.Combine(objDir, "project.assets.json"))
            || Directory.EnumerateFiles(objDir, "*.cs", SearchOption.AllDirectories).Any());

    /// <summary><c>artifacts/obj/&lt;projectName&gt;</c> in <paramref name="projectDir"/> and each directory above it.</summary>
    private static IEnumerable<string> ArtifactsObjDirectories(string projectDir, string projectName)
    {
        for (var dir = new DirectoryInfo(projectDir); dir is not null; dir = dir.Parent)
            yield return Path.Combine(dir.FullName, "artifacts", "obj", projectName);
    }

    /// <summary>Human/agent-facing one-line description of a degraded build. Pure; no I/O.</summary>
    /// <param name="subject">
    /// What the caller was asked to produce, named as the user named it. More than one command
    /// analyzes off this semantic model now, and a message that says "Surface-score is PARTIAL" to
    /// someone who ran <c>section-shape</c> reads as a bug in the tool rather than a fact about
    /// their build — especially followed, as it is, by a line that names the right command.
    /// <para>Defaults to <c>Surface-score</c> so the string embedded in <c>surface-score</c>'s JSON
    /// <c>diagnostics</c> array is unchanged; consumers match on it.</para>
    /// </param>
    public static string DescribeDegraded(BuildHealth h, string subject = "Surface-score")
    {
        var counts = $"{h.CompilationErrorCount} compile error(s), {h.UnresolvedReferenceCount} unresolved reference(s)";
        if (!h.LoadComplete)
            return $"Solution did not load cleanly ({h.LoadFailures} load failure(s), {h.ProjectsLoaded} of {h.ProjectsTotal} listed projects loaded, {counts}). " +
                   $"{subject} is PARTIAL: types in the missing projects are absent from every metric. Restore and build the solution, then re-run.";
        return h.AppearsUnbuilt
            ? $"Solution appears unbuilt ({counts}). {subject} is PARTIAL: cross-section/DI/entity rules under-count. Run `dotnet build` first, then re-run."
            : $"Solution did not compile cleanly ({counts}). {subject} is PARTIAL: cross-section/DI/entity rules may under-count.";
    }
}
