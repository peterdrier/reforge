using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

namespace Reforge;

public static class WorkspaceHelper
{
    /// <summary>
    /// When set by the serve command, OpenSolutionAsync returns this solution
    /// with a no-op disposable instead of opening a new workspace.
    /// </summary>
    internal static Solution? HotSolution { get; set; }

    /// <summary>
    /// Workspace load failures (MSBuild could not evaluate or load a project) reported while this
    /// process last opened a solution cold. Warnings are not counted. 0 in hot mode.
    /// </summary>
    public static int LoadFailures => _loadFailures;
    private static int _loadFailures;

    /// <summary>The message of each load failure counted in <see cref="LoadFailures"/>.</summary>
    public static IReadOnlyList<string> LoadFailureMessages => _loadFailureMessages;
    private static List<string> _loadFailureMessages = new();

    /// <summary>
    /// The path last opened cold (a .sln, .slnx or .slnf) and the <see cref="Solution.FilePath"/>
    /// it produced. A .slnf opens as its parent .sln, so the opened path is the only record of which
    /// projects were asked for. The pair also lets a caller tell whether the load failures above
    /// belong to the solution in hand or to some other open in this process.
    /// </summary>
    internal static (string Requested, string? SolutionFilePath)? LastOpened { get; private set; }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose() { }
    }

    /// <summary>
    /// Opens a solution and returns the Solution + a disposable handle.
    /// In normal (cold) mode, the handle is the MSBuildWorkspace.
    /// In hot mode (HotSolution is set), the handle is a no-op.
    /// The caller is responsible for disposing the handle.
    /// </summary>
    /// <param name="solutionPath">
    /// Explicit path to a .slnx or .sln file. If null, searches upward from CWD.
    /// </param>
    public static async Task<(Solution solution, IDisposable handle)> OpenSolutionAsync(string? solutionPath)
    {
        if (HotSolution is not null)
            return (HotSolution, new NoOpDisposable());

        var resolved = solutionPath ?? FindSolutionFile();

        _loadFailures = 0;
        var messages = new List<string>();
        _loadFailureMessages = messages;
        LastOpened = null;
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Environment.GetEnvironmentVariable("REFORGE_CONFIGURATION") is { Length: > 0 } configuration)
            properties["Configuration"] = configuration;
        var workspace = MSBuildWorkspace.Create(properties);
        workspace.RegisterWorkspaceFailedHandler(e =>
        {
            if (e.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
            {
                Interlocked.Increment(ref _loadFailures);
                lock (messages) messages.Add(e.Diagnostic.Message);
            }
            Console.Error.WriteLine($"workspace: {e.Diagnostic.Message}");
        });

        try
        {
            var solution = await workspace.OpenSolutionAsync(resolved);
            LastOpened = (Path.GetFullPath(resolved), solution.FilePath);
            return (solution, workspace);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Searches upward from CWD for a solution file.
    /// Prefers .slnx over .sln. Errors if multiple candidates exist in the same directory.
    /// </summary>
    internal static string FindSolutionFile()
    {
        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());

        while (dir is not null)
        {
            // Prefer .slnx
            var slnxFiles = dir.GetFiles("*.slnx");
            if (slnxFiles.Length == 1)
                return slnxFiles[0].FullName;
            if (slnxFiles.Length > 1)
            {
                var candidates = string.Join(Environment.NewLine, slnxFiles.Select(f => f.FullName));
                throw new InvalidOperationException(
                    $"Multiple .slnx files found in {dir.FullName}. Specify one with --solution:{Environment.NewLine}{candidates}");
            }

            // Fall back to .sln
            var slnFiles = dir.GetFiles("*.sln");
            if (slnFiles.Length == 1)
                return slnFiles[0].FullName;
            if (slnFiles.Length > 1)
            {
                var candidates = string.Join(Environment.NewLine, slnFiles.Select(f => f.FullName));
                throw new InvalidOperationException(
                    $"Multiple .sln files found in {dir.FullName}. Specify one with --solution:{Environment.NewLine}{candidates}");
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException(
            "No .slnx or .sln file found in the current directory or any parent directory. Specify one with --solution.");
    }
}
