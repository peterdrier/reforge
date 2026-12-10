using System.CommandLine;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

namespace Reforge.Commands;

public static class ServeCommand
{
    public static Command Create(Option<string?> solutionOption)
    {
        var portOption = new Option<int>("--port")
        {
            Description = "TCP port to listen on (default: auto-assign)",
            DefaultValueFactory = _ => 0
        };

        var idleTimeoutOption = new Option<int>("--idle-timeout")
        {
            Description = "Minutes of inactivity before auto-shutdown (default: 5, 0 to disable)",
            DefaultValueFactory = _ => 5
        };

        var command = new Command("serve", "Start hot workspace server for fast repeated queries")
        {
            portOption,
            idleTimeoutOption
        };

        command.SetAction((parseResult, cancellationToken) => RunAsync(
            parseResult.GetValue(solutionOption),
            parseResult.GetValue(portOption),
            parseResult.GetValue(idleTimeoutOption),
            cancellationToken));

        return command;
    }

    /// <summary>How long the watcher must stay quiet before a burst of file events is applied.</summary>
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(300);

    private static async Task RunAsync(string? solutionPath, int port, int idleMinutes, CancellationToken cancellationToken)
    {
        // Server messages go to the stderr captured here, never to Console.Error: a request
        // redirects Console.Error into the client's response while it runs, and reloads run
        // concurrently with requests, so a reload line would otherwise land in someone's output.
        var log = Console.Error;

        log.WriteLine("Loading workspace...");
        var (solution, workspace) = await OpenWorkspaceCold(solutionPath, log);

        // Set hot workspace so commands skip re-opening
        WorkspaceHelper.HotSolution = solution;

        var solutionFilePath = solution.FilePath!;
        var solutionDir = Path.GetDirectoryName(solutionFilePath) ?? Directory.GetCurrentDirectory();
        var portFile = Path.Combine(solutionDir, ".reforge-port");

        // Shutdown is triggered by Ctrl+C (framework token), the `stop` command (shutdown
        // sentinel), or the idle timeout — all converge on this token so the finally block's
        // cleanup runs exactly once.
        using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Watcher callbacks only ever write to this channel; one loop owns every reload. Writing to
        // a completed channel is a no-op, so a late event during shutdown touches nothing disposed.
        var changes = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        var reloadLoop = RunReloadLoopAsync(changes.Reader, solutionFilePath, log, shutdownCts.Token);

        TcpListener? listener = null;
        FileSystemWatcher[] watchers = [];
        Timer? idleTimer = null;
        var portFileWritten = false;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            var actualPort = ((IPEndPoint)listener.LocalEndpoint).Port;

            // Write port file. The contents carry the protocol version as well as the port — see
            // ServerClient: it is the only place a client and server built from different commits
            // can discover the mismatch before committing to a wire format neither can parse.
            await File.WriteAllTextAsync(portFile, ServerClient.FormatPortFile(actualPort), cancellationToken);
            portFileWritten = true;

            log.WriteLine($"Reforge server listening on port {actualPort}");
            log.WriteLine($"Port file: {portFile}");
            log.WriteLine("Press Ctrl+C to stop.");

            watchers = StartWatchers(solutionDir, solutionFilePath, changes.Writer, log);

            var idleMs = idleMinutes > 0 ? idleMinutes * 60_000 : Timeout.Infinite;
            if (idleMs != Timeout.Infinite)
            {
                log.WriteLine($"Idle timeout: {idleMinutes} min.");
                idleTimer = new Timer(_ =>
                {
                    log.WriteLine($"Idle timeout ({idleMinutes} min) reached, shutting down.");
                    shutdownCts.Cancel();
                }, null, idleMs, Timeout.Infinite);
            }

            while (!shutdownCts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(shutdownCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                // Pause the idle timer while handling so an in-flight query is never
                // interrupted; restart it once the query completes.
                idleTimer?.Change(Timeout.Infinite, Timeout.Infinite);

                // Process clients sequentially — Roslyn isn't thread-safe for mutations
                await HandleClientAsync(client, shutdownCts);

                idleTimer?.Change(idleMs, Timeout.Infinite);
            }
        }
        finally
        {
            // Teardown order matters: everything that can still call into shutdownCts or the
            // channel is stopped and awaited before anything it touches goes away.
            if (idleTimer is not null)
                await idleTimer.DisposeAsync(); // waits out a callback already running
            foreach (var watcher in watchers)
                watcher.Dispose();
            changes.Writer.TryComplete();
            shutdownCts.Cancel();
            await reloadLoop; // never faults; it logs its own failures
            listener?.Stop();
            WorkspaceHelper.HotSolution = null;
            workspace.Dispose();

            if (portFileWritten)
            {
                // Best effort: a locked or permission-denied port file must not turn a clean
                // shutdown into a failure. `stop` and the client both treat a stale one as no server.
                try { File.Delete(portFile); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log.WriteLine($"Could not remove port file {portFile}: {ex.Message}");
                }
            }
        }
    }

    private static async Task<(Solution, MSBuildWorkspace)> OpenWorkspaceCold(string? solutionPath, TextWriter log)
    {
        var resolved = solutionPath ?? WorkspaceHelper.FindSolutionFile();

        var workspace = MSBuildWorkspace.Create();
        workspace.RegisterWorkspaceFailedHandler(e =>
        {
            log.WriteLine($"workspace: {e.Diagnostic.Message}");
        });

        var solution = await workspace.OpenSolutionAsync(resolved);
        return (solution, workspace);
    }

    /// <summary>
    /// Two watchers: one for source files and the build inputs that decide which sources exist, one
    /// for folders — moving or deleting a folder raises one event for the folder and none for the
    /// files in it, so without the second a folder move would leave the solution stale.
    /// </summary>
    internal static FileSystemWatcher[] StartWatchers(
        string root, string solutionFilePath, ChannelWriter<string> changes, TextWriter log)
    {
        void Enqueue(string path)
        {
            if (!IncrementalWorkspaceUpdater.IsIgnored(root, path))
                changes.TryWrite(path);
        }

        var files = new FileSystemWatcher(root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
            InternalBufferSize = 64 * 1024
        };
        foreach (var filter in new[]
                 {
                     "*.cs", "*.csproj", "*.slnx", "*.sln",
                     "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"
                 })
            files.Filters.Add(filter);

        var folders = new FileSystemWatcher(root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.DirectoryName,
            InternalBufferSize = 64 * 1024
        };

        var watchers = new[] { files, folders };
        foreach (var watcher in watchers)
        {
            watcher.Changed += (_, e) => Enqueue(e.FullPath);
            watcher.Created += (_, e) => Enqueue(e.FullPath);
            watcher.Deleted += (_, e) => Enqueue(e.FullPath);
            watcher.Renamed += (_, e) =>
            {
                Enqueue(e.OldFullPath);
                Enqueue(e.FullPath);
            };
            // A buffer overflow means events were lost, so nothing short of a full reload is
            // trustworthy. The solution file is a build input, which forces exactly that.
            watcher.Error += (_, e) =>
            {
                log.WriteLine($"File watcher error ({e.GetException().Message}); scheduling a full reload.");
                changes.TryWrite(solutionFilePath);
            };
            watcher.EnableRaisingEvents = true;
        }

        return watchers;
    }

    /// <summary>
    /// The only writer of <see cref="WorkspaceHelper.HotSolution"/> while the server runs. Batches
    /// file events until the watcher is quiet for <see cref="Debounce"/>, then applies them. Events
    /// that arrive during a reload queue up for the next batch rather than being dropped. Exits
    /// when <paramref name="ct"/> is cancelled or the channel completes, and never faults: a failed
    /// reload is logged and the previous solution stays live.
    /// </summary>
    internal static async Task RunReloadLoopAsync(
        ChannelReader<string> changes, string solutionFilePath, TextWriter log, CancellationToken ct)
    {
        var batch = new HashSet<string>(StringComparer.Ordinal);
        var fullReloadPending = false;
        try
        {
            while (await changes.WaitToReadAsync(ct))
            {
                Drain(changes, batch);
                do await Task.Delay(Debounce, ct);
                while (Drain(changes, batch) > 0);

                try
                {
                    await ApplyChangesAsync(batch, solutionFilePath, forceFullReload: fullReloadPending, log, ct);
                    fullReloadPending = false;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // Remember that the solution missed a batch so a later single-file edit cannot
                    // apply incrementally on top of stale project state.
                    fullReloadPending = true;
                    log.WriteLine($"Reload failed: {ex.Message}");
                }
                batch.Clear();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // shutting down
        }
    }

    private static int Drain(ChannelReader<string> changes, HashSet<string> batch)
    {
        var count = 0;
        for (; changes.TryRead(out var path); count++)
            batch.Add(path);
        return count;
    }

    private static async Task ApplyChangesAsync(
        IReadOnlyCollection<string> paths, string solutionFilePath, bool forceFullReload, TextWriter log, CancellationToken ct)
    {
        var current = WorkspaceHelper.HotSolution;
        if (current is null) return;

        var sw = Stopwatch.StartNew();
        string fullReloadReason;
        if (forceFullReload)
        {
            fullReloadReason = "previous reload failed";
        }
        else
        {
            var result = await IncrementalWorkspaceUpdater.ApplyAsync(current, paths, ct);
            if (result.Solution is not null)
            {
                if (result.FilesApplied == 0) return;

                // Immutable snapshot swap: a query already running keeps the Solution it started with.
                WorkspaceHelper.HotSolution = result.Solution;
                log.WriteLine($"Workspace incrementally updated ({result.FilesApplied} file(s)) in {sw.ElapsedMilliseconds}ms");
                return;
            }
            fullReloadReason = result.FullReloadReason ?? "incremental update declined";
        }

        log.WriteLine($"File changes need a full reload ({fullReloadReason}); reloading workspace...");
        var workspace = MSBuildWorkspace.Create();
        workspace.RegisterWorkspaceFailedHandler(_ =>
        {
            // Suppress diagnostics during reload
        });
        Solution reloaded;
        try
        {
            reloaded = await workspace.OpenSolutionAsync(solutionFilePath, cancellationToken: ct);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }

        // Swap, and let the previous workspace be collected rather than disposed: an in-flight
        // query may still hold a Solution from it.
        WorkspaceHelper.HotSolution = reloaded;
        log.WriteLine($"Workspace reloaded in {sw.ElapsedMilliseconds}ms");
    }

    private static async Task HandleClientAsync(TcpClient client, CancellationTokenSource shutdownCts)
    {
        using (client)
        {
            StreamWriter? writer = null;
            try
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream);
                writer = new StreamWriter(stream) { AutoFlush = true };

                var result = await RunRequestAsync(reader, shutdownCts);
                await WriteResultAsync(writer, result);
            }
            catch (Exception ex)
            {
                // Answer the client even when handling failed. Staying silent here left the client
                // reading an empty response, which it could only interpret as "ran, printed
                // nothing" — a crash indistinguishable from a clean run with no findings.
                Console.Error.WriteLine($"Client error: {ex.Message}");
                if (writer is not null)
                {
                    try
                    {
                        await WriteResultAsync(writer,
                            new RequestResult(1, $"error: {ex.Message}{Environment.NewLine}", ""));
                    }
                    catch
                    {
                        // The socket is already gone — the stderr line above is the only record
                        // left, and failing here would take down the accept loop with it.
                    }
                }
            }
            finally
            {
                writer?.Dispose();
            }
        }
    }

    /// <summary>One request's outcome: the command's exit code and each output stream, kept apart.</summary>
    internal readonly record struct RequestResult(int ExitCode, string Stderr, string Stdout);

    /// <summary>
    /// Reads one request and runs it. Separated from the socket handling so the caller can always
    /// produce a response, including when this throws.
    /// </summary>
    internal static async Task<RequestResult> RunRequestAsync(
        StreamReader reader, CancellationTokenSource shutdownCts)
    {
        // Read the whole request, not a fixed number of lines: the argument payload is
        // length-prefixed and may contain newlines, so the frame ends at end-of-stream. The client
        // half-closes its send side once the request is written, which is what produces that.
        //
        // Bounded, because the accept loop is sequential — a client that connects and then stalls
        // would otherwise hold up every other request indefinitely. The timeout covers only reading
        // the request bytes (immediate over loopback), never the command's execution, which follows.
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCts.Token);
        readCts.CancelAfter(TimeSpan.FromSeconds(30));
        var request = await reader.ReadToEndAsync(readCts.Token);

        if (string.IsNullOrWhiteSpace(request))
            return new RequestResult(1, $"error: empty command{Environment.NewLine}", "");

        // Shutdown sentinel from the `stop` command — ack, then trip the cancellation that
        // unwinds the accept loop and runs cleanup. Deliberately a bare line rather than a framed
        // request, so `stop` from any build can always shut a server down.
        if (request.Trim() == ServerClient.ShutdownRequest)
        {
            shutdownCts.Cancel();
            return new RequestResult(0, "", $"ok: shutting down{Environment.NewLine}");
        }

        var parsed = ServerClient.ParseRequest(request);
        if (parsed is null)
            return new RequestResult(1,
                $"error: unrecognized request framing; this server speaks protocol v{ServerClient.ProtocolVersion}.{Environment.NewLine}", "");

        // The client's working directory travels with the request, so a relative
        // --config/--baseline/--append resolves against the caller's directory rather than wherever
        // `reforge serve` happened to start.
        var (clientWorkingDirectory, args) = parsed.Value;
        if (args.Length == 0)
            return new RequestResult(1, $"error: empty command{Environment.NewLine}", "");

        // Refuse anything the registry says this host does not serve, naming the command. The
        // client filters the same way, so reaching here means a version-skewed client or a
        // hand-written socket — either way the caller gets an error and a non-zero code rather
        // than the root help text and exit 0.
        var requested = CommandRegistry.FindCommandToken(args);
        if (requested is null || !CommandRegistry.IsRelayEligible(requested))
        {
            var name = requested ?? (args.Length == 0 ? "" : args[0]);
            return new RequestResult(1,
                $"error: '{name}' is not a command the reforge server can run.{Environment.NewLine}", "");
        }

        // Capture both streams. stderr used to go to TextWriter.Null, which threw away the only
        // actionable message some commands produce — `section-shape --section <unknown>` reports
        // the bad filter on stderr and then prints a legitimate-looking empty result on stdout.
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        var capturedOut = new StringWriter();
        var capturedErr = new StringWriter();
        Console.SetOut(capturedOut);
        Console.SetError(capturedErr);

        // Adopting the client's directory is safe because the accept loop is sequential (see the
        // comment there — Roslyn is not thread-safe for mutation), so no other request observes it.
        var serverWorkingDirectory = Directory.GetCurrentDirectory();
        TrySetCurrentDirectory(clientWorkingDirectory);

        try
        {
            var solutionOption = new Option<string?>("--solution")
            {
                Recursive = true
            };
            var formatOption = new Option<OutputFormat>("--format")
            {
                DefaultValueFactory = _ => OutputFormat.Compact,
                Recursive = true
            };
            var limitOption = new Option<int?>("--limit")
            {
                Description = "Maximum number of results to return",
                Recursive = true
            };

            var rootCommand = new System.CommandLine.RootCommand("Reforge")
            {
                solutionOption,
                formatOption,
                limitOption
            };

            // The same list the cold path builds from, minus the commands that cannot run in this
            // process. Before this shared registry the server carried its own copy, last updated
            // 2026-04-13, and every command added after that date resolved to help text and exit 0.
            foreach (var command in CommandRegistry.CreateAll(
                         new CommandOptions(solutionOption, formatOption, limitOption),
                         relayEligibleOnly: true))
                rootCommand.Add(command);

            var exitCode = await rootCommand.Parse(args).InvokeAsync();
            return new RequestResult(exitCode, capturedErr.ToString(), capturedOut.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
            TrySetCurrentDirectory(serverWorkingDirectory);
        }
    }

    /// <summary>
    /// Best-effort <c>chdir</c>. A client may send a directory this process cannot enter (deleted,
    /// or on a machine-local path a container does not share); that is not worth failing the whole
    /// request over, since only relative path arguments depend on it.
    /// </summary>
    private static void TrySetCurrentDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        try { Directory.SetCurrentDirectory(directory); } catch { /* keep the current directory */ }
    }

    /// <summary>
    /// Writes the framed response. The framing — exit code plus a length-prefixed stderr section —
    /// is what lets the client tell a failed command from a successful one and keep the two streams
    /// apart; see <see cref="ServerClient.FormatResponse"/> for why it is length-prefixed.
    /// </summary>
    private static async Task WriteResultAsync(StreamWriter writer, RequestResult result)
        => await writer.WriteAsync(ServerClient.FormatResponse(result.ExitCode, result.Stderr, result.Stdout));
}
