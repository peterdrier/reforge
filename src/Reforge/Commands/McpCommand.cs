using System.CommandLine;
using System.Diagnostics;
using System.Text;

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
        // Load in the background so initialize and tools/list answer at once; tools/call waits.
        var loading = Task.Run(() => LoadAsync(solutionPath, log, shutdown.Token), CancellationToken.None);
        try
        {
            await new McpServer(transport, loading, async ct => await (await loading).AcquireAsync(ct))
                .RunAsync(input, shutdown.Token);
            log.WriteLine("stdin closed, shutting down.");
        }
        finally
        {
            shutdown.Cancel();
            HotWorkspace? hot = null;
            try { hot = await loading; }
            catch { /* cancelled by this shutdown, or a failure LoadAsync has already logged */ }
            if (hot is not null) await hot.DisposeAsync();
            Console.SetOut(originalOut);
        }
    }

    private static async Task<HotWorkspace> LoadAsync(
        string? solutionPath, TextWriter log, CancellationToken ct)
    {
        try
        {
            var identity = WorkspaceIdentity.Resolve(solutionPath);
            log.WriteLine($"Loading workspace {identity.Path}...");
            var sw = Stopwatch.StartNew();
            var workspace = await HotWorkspace.OpenAsync(identity, log, ct);
            log.WriteLine($"Workspace loaded in {sw.ElapsedMilliseconds}ms; watching {identity.Path}");
            return workspace;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.WriteLine($"Workspace load failed: {ex.Message}");
            throw;
        }
    }
}
