using System.CommandLine;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

namespace Reforge.Commands;

/// <summary>
/// <c>reforge mcp</c> — the query commands as MCP tools over stdio (see <see cref="McpServer"/>),
/// answered from a hot workspace kept current the same way <c>reforge serve</c> keeps its own:
/// incremental document edits, a full MSBuild reload when a build input changes.
/// </summary>
public static class McpCommand
{
    public static Command Create(Option<string?> solutionOption)
    {
        var command = new Command("mcp",
            "Serve the query commands as MCP tools over stdio (JSON-RPC 2.0) on a hot workspace. Logs go to stderr.");

        command.SetAction((parseResult, cancellationToken) =>
            RunAsync(parseResult.GetValue(solutionOption), cancellationToken));

        return command;
    }

    private sealed record HotWorkspace(MSBuildWorkspace Workspace, FileSystemWatcher[] Watchers, Task ReloadLoop);

    private static async Task RunAsync(string? solutionPath, CancellationToken cancellationToken)
    {
        // stdout is the transport and carries frames only. The server writes frames to its own
        // writer over the raw stream, and Console.Out points at stderr for the whole session, so a
        // stray Console.WriteLine anywhere logs instead of corrupting the protocol.
        var log = Console.Error;
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        await using var transport = new StreamWriter(Console.OpenStandardOutput(), utf8) { NewLine = "\n" };
        using var input = new StreamReader(Console.OpenStandardInput(), utf8);
        var originalOut = Console.Out;
        Console.SetOut(log);

        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var changes = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });

        // Load in the background so initialize and tools/list answer at once; tools/call waits.
        var loading = Task.Run(() => LoadAsync(solutionPath, changes, log, shutdown.Token), CancellationToken.None);
        try
        {
            await new McpServer(transport, loading).RunAsync(input, shutdown.Token);
            log.WriteLine("stdin closed, shutting down.");
        }
        finally
        {
            // Same order as `serve`: stop everything that can still swap HotSolution before
            // clearing it and disposing the workspace it came from.
            shutdown.Cancel();
            changes.Writer.TryComplete();
            HotWorkspace? hot = null;
            try { hot = await loading; }
            catch { /* cancelled by this shutdown, or a failure LoadAsync has already logged */ }
            if (hot is not null)
            {
                foreach (var watcher in hot.Watchers)
                    watcher.Dispose();
                await hot.ReloadLoop; // never faults; it logs its own failures
                hot.Workspace.Dispose();
            }
            WorkspaceHelper.HotSolution = null;
            Console.SetOut(originalOut);
        }
    }

    private static async Task<HotWorkspace> LoadAsync(
        string? solutionPath, Channel<string> changes, TextWriter log, CancellationToken ct)
    {
        try
        {
            var resolved = solutionPath ?? WorkspaceHelper.FindSolutionFile();
            log.WriteLine($"Loading workspace {resolved}...");
            var sw = Stopwatch.StartNew();

            var workspace = MSBuildWorkspace.Create();
            workspace.RegisterWorkspaceFailedHandler(e => log.WriteLine($"workspace: {e.Diagnostic.Message}"));
            Solution solution;
            try
            {
                solution = await workspace.OpenSolutionAsync(resolved, cancellationToken: ct);
            }
            catch
            {
                workspace.Dispose();
                throw;
            }

            WorkspaceHelper.HotSolution = solution;
            var solutionFilePath = solution.FilePath!;
            var root = Path.GetDirectoryName(solutionFilePath) ?? Directory.GetCurrentDirectory();
            var reloadLoop = ServeCommand.RunReloadLoopAsync(changes.Reader, solutionFilePath, log, ct);
            var watchers = ServeCommand.StartWatchers(root, solutionFilePath, changes.Writer, log);
            log.WriteLine($"Workspace loaded in {sw.ElapsedMilliseconds}ms; watching {root}");
            return new HotWorkspace(workspace, watchers, reloadLoop);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.WriteLine($"Workspace load failed: {ex.Message}");
            throw;
        }
    }
}
