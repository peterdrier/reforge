using System.CommandLine;
using System.Net;
using System.Net.Sockets;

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

    private static async Task RunAsync(string? solutionPath, int port, int idleMinutes, CancellationToken cancellationToken)
    {
        // Server messages go to the stderr captured here, never to Console.Error: a request
        // redirects Console.Error into the client's response while it runs, and reloads run
        // concurrently with requests, so a reload line would otherwise land in someone's output.
        var log = Console.Error;

        // Shutdown is triggered by Ctrl+C (framework token), the `stop` command (shutdown
        // sentinel), or the idle timeout — all converge on this token so the finally block's
        // cleanup runs exactly once.
        using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var identity = WorkspaceIdentity.Resolve(solutionPath);
        var portFile = ServerClient.PortFilePath(identity);
        Directory.CreateDirectory(Path.GetDirectoryName(portFile)!);
        using var portLock = ReservePortFile(portFile, identity);
        var instance = Guid.NewGuid();
        var pendingPortFile = $"{portFile}.{instance:N}.tmp";

        log.WriteLine("Loading workspace...");
        await using var workspace = await HotWorkspace.OpenAsync(identity, log, shutdownCts.Token);

        TcpListener? listener = null;
        Timer? idleTimer = null;
        var stoppedListening = false;
        void StopListening()
        {
            if (stoppedListening) return;
            stoppedListening = true;
            listener?.Stop();
            RemovePortFile(portFile, log);
            RemovePortFile(pendingPortFile, log);
            portLock.Dispose();
        }

        try
        {
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            var actualPort = ((IPEndPoint)listener.LocalEndpoint).Port;

            // Write port file. The contents carry the protocol version as well as the port — see
            // ServerClient: it is the only place a client and server built from different commits
            // can discover the mismatch before committing to a wire format neither can parse.
            var advertisement = ServerClient.FormatPortFile(actualPort, identity, instance);
            await File.WriteAllTextAsync(pendingPortFile, advertisement, cancellationToken);
            File.Move(pendingPortFile, portFile, overwrite: true);

            log.WriteLine($"Reforge server listening on port {actualPort}");
            log.WriteLine($"Port file: {portFile}");
            log.WriteLine("Press Ctrl+C to stop.");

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
                await HandleClientAsync(client, workspace, instance, shutdownCts, StopListening);

                idleTimer?.Change(idleMs, Timeout.Infinite);
            }
        }
        finally
        {
            // Teardown order matters: everything that can still call into shutdownCts or the
            // channel is stopped and awaited before anything it touches goes away.
            if (idleTimer is not null)
                await idleTimer.DisposeAsync(); // waits out a callback already running
            shutdownCts.Cancel();
            StopListening();
        }
    }

    private static FileStream ReservePortFile(string portFile, WorkspaceIdentity identity)
    {
        try { return ServerClient.LockPortFile(portFile); }
        catch (IOException ex)
        {
            throw new InvalidOperationException(
                $"Could not reserve the hot server endpoint for {identity.Path} (configuration '{identity.Configuration}'). " +
                $"Another server may be running. {ex.Message}", ex);
        }
    }

    private static void RemovePortFile(string path, TextWriter log)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.WriteLine($"Could not remove port file {path}: {ex.Message}");
        }
    }

    private static async Task HandleClientAsync(
        TcpClient client, HotWorkspace workspace, Guid instance, CancellationTokenSource shutdownCts,
        Action stopListening)
    {
        using (client)
        {
            StreamWriter? writer = null;
            try
            {
                var stream = client.GetStream();
                // Keep the socket open for the error frame if request handling throws.
                using var reader = new StreamReader(stream, leaveOpen: true);
                writer = new StreamWriter(stream) { AutoFlush = true };

                var result = await RunRequestAsync(reader, shutdownCts, workspace, instance);
                if (shutdownCts.IsCancellationRequested)
                    stopListening(); // Release the endpoint before acknowledging shutdown.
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
    internal readonly record struct RequestResult(int ExitCode, string Stderr, string Stdout, bool WorkspaceMismatch = false);

    /// <summary>
    /// Reads one request and runs it. Separated from the socket handling so the caller can always
    /// produce a response, including when this throws.
    /// </summary>
    internal static async Task<RequestResult> RunRequestAsync(
        StreamReader reader, CancellationTokenSource shutdownCts, HotWorkspace? workspace = null, Guid? instance = null)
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

        // Shutdown is independent of request framing. The instance marker keeps an advertisement
        // left by a dead process from stopping a different server that inherited its port.
        var trimmedRequest = request.Trim();
        if (trimmedRequest == ServerClient.ShutdownRequest ||
            (instance is { } id && trimmedRequest == ServerClient.ScopedShutdownRequest(id)))
        {
            shutdownCts.Cancel();
            return new RequestResult(0, "", ServerClient.ShutdownAcknowledgement + Environment.NewLine);
        }

        var parsed = ServerClient.ParseRequest(request);
        if (parsed is null)
            return new RequestResult(1,
                $"error: unrecognized request framing; this server speaks protocol v{ServerClient.ProtocolVersion}.{Environment.NewLine}", "");

        // The client's working directory travels with the request, so a relative
        // --config/--baseline/--append resolves against the caller's directory rather than wherever
        // `reforge serve` happened to start.
        var (clientWorkingDirectory, args, identity) = parsed.Value;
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

        if (workspace is not null && !workspace.Identity.Matches(identity))
            return new RequestResult(1, "", "", WorkspaceMismatch: true);

        using var lease = workspace is null ? null : await workspace.AcquireAsync(shutdownCts.Token);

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
        try
        {
            if (!TrySetCurrentDirectory(clientWorkingDirectory) && workspace is not null)
                return new RequestResult(1, "", "", WorkspaceMismatch: true);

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
                Description = "Maximum number of results to return"
            };

            var rootCommand = new System.CommandLine.RootCommand("Reforge")
            {
                solutionOption,
                formatOption
            };

            // The same list the cold path builds from, minus the commands that cannot run in this
            // process. Before this shared registry the server carried its own copy, last updated
            // 2026-04-13, and every command added after that date resolved to help text and exit 0.
            foreach (var command in CommandRegistry.CreateAll(
                         new CommandOptions(solutionOption, formatOption, limitOption),
                         relayEligibleOnly: true))
                rootCommand.Add(command);

            var commandLine = rootCommand.Parse(args);
            if (workspace is not null && !MatchesRequest(commandLine.GetValue(solutionOption), workspace.Identity))
                return new RequestResult(1, "", "", WorkspaceMismatch: true);

            using var snapshot = lease is null ? null : WorkspaceHelper.UseSnapshot(lease.Snapshot);
            var exitCode = await commandLine.InvokeAsync();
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
    /// Tries to adopt the request working directory so relative arguments have their client meaning.
    /// </summary>
    private static bool TrySetCurrentDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        try { Directory.SetCurrentDirectory(directory); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static bool MatchesRequest(string? solutionPath, WorkspaceIdentity identity)
    {
        try { return identity.Matches(WorkspaceIdentity.Resolve(solutionPath)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Writes the framed response. The framing — exit code plus a length-prefixed stderr section —
    /// is what lets the client tell a failed command from a successful one and keep the two streams
    /// apart; see <see cref="ServerClient.FormatResponse"/> for why it is length-prefixed.
    /// </summary>
    private static async Task WriteResultAsync(StreamWriter writer, RequestResult result)
        => await writer.WriteAsync(result.WorkspaceMismatch
            ? ServerClient.WorkspaceMismatch
            : ServerClient.FormatResponse(result.ExitCode, result.Stderr, result.Stdout));
}
