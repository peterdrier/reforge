using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

namespace Reforge;

internal sealed record WorkspaceSnapshot(
    WorkspaceIdentity Identity,
    Solution Solution,
    ImmutableArray<WorkspaceDiagnostic> Diagnostics,
    ImmutableArray<string> ListedProjects)
{
    internal WorkspaceSnapshot WithSolution(Solution solution)
    {
        if (ReferenceEquals(Solution, solution)) return this;
        var snapshot = this with { Solution = solution };
        WorkspaceHelper.Remember(snapshot);
        return snapshot;
    }
}

public static class WorkspaceHelper
{
    private static readonly ConditionalWeakTable<Solution, WorkspaceSnapshot> Snapshots = new();
    private static readonly AsyncLocal<WorkspaceSnapshot?> CurrentSnapshot = new();

    // In-memory command fixtures supply a solution without an MSBuild workspace.
    private static readonly AsyncLocal<Solution?> InMemorySolution = new();
    internal static Solution? HotSolution { get => InMemorySolution.Value; set => InMemorySolution.Value = value; }

    internal static WorkspaceSnapshot? SnapshotOf(Solution solution) => Snapshots.TryGetValue(solution, out var snapshot) ? snapshot : null;
    internal static void Remember(WorkspaceSnapshot snapshot) => Snapshots.Add(snapshot.Solution, snapshot);

    internal static IDisposable UseSnapshot(WorkspaceSnapshot snapshot)
    {
        var previous = CurrentSnapshot.Value;
        CurrentSnapshot.Value = snapshot;
        return new Scope(() => CurrentSnapshot.Value = previous);
    }

    private sealed class Scope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose() { }
    }

    /// <summary>Opens the requested solution or filter. The caller owns the returned handle.</summary>
    public static async Task<(Solution solution, IDisposable handle)> OpenSolutionAsync(string? solutionPath)
    {
        if (HotSolution is { } fixture)
            return (fixture, new NoOpDisposable());

        var hot = CurrentSnapshot.Value;
        if (hot is not null && solutionPath is null)
            return (hot.Solution, new NoOpDisposable());

        var identity = WorkspaceIdentity.Resolve(solutionPath);
        if (hot is not null && hot.Identity.Matches(identity))
            return (hot.Solution, new NoOpDisposable());

        var snapshot = await LoadAsync(identity, Console.Error, CancellationToken.None);
        return (snapshot.Solution, snapshot.Solution.Workspace);
    }

    internal static async Task<WorkspaceSnapshot> LoadAsync(
        WorkspaceIdentity identity, TextWriter log, CancellationToken ct)
    {
        var listed = BuildInspector.ListedProjects(identity.Path);
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (identity.Configuration.Length != 0)
            properties["Configuration"] = identity.Configuration;
        var workspace = MSBuildWorkspace.Create(properties);
        var diagnostics = new List<WorkspaceDiagnostic>();
        workspace.RegisterWorkspaceFailedHandler(e =>
        {
            lock (diagnostics) diagnostics.Add(e.Diagnostic);
            log.WriteLine($"workspace: {e.Diagnostic.Message}");
        });

        try
        {
            var solution = await workspace.OpenSolutionAsync(identity.Path, cancellationToken: ct);
            WorkspaceSnapshot snapshot;
            lock (diagnostics)
                snapshot = new(identity, solution, diagnostics.ToImmutableArray(),
                    listed is null ? default : listed.ToImmutableArray());
            Remember(snapshot);
            return snapshot;
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }
}
