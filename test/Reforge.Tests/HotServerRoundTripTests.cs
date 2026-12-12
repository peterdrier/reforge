using System.CommandLine;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Reforge.Tests;

/// <summary>
/// A real <c>reforge serve</c> process, driven over loopback TCP. Every server runs against its own
/// temp copy of a solution, so its port file can never collide with a developer's running server,
/// and its stderr is kept so a test can tell an incremental update from a full MSBuild reload.
/// </summary>
internal sealed class HotServerProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly List<string> _log = new();
    private readonly string? _copyRoot;

    public string SolutionPath { get; }
    public string PortFile { get; }
    public int Port { get; private set; }

    private HotServerProcess(Process process, string? copyRoot, WorkspaceIdentity identity)
    {
        _process = process;
        _copyRoot = copyRoot;
        SolutionPath = identity.Path;
        PortFile = ServerClient.PortFilePath(identity);
    }

    /// <summary>Copies <paramref name="sourceDir"/> to a fresh temp folder and serves the solution in it.</summary>
    public static async Task<HotServerProcess> StartAsync(string sourceDir, string solutionFileName)
    {
        var copyRoot = Directory.CreateTempSubdirectory("reforge-hot-").FullName;
        CopyTree(sourceDir, copyRoot);
        return await StartInDirectoryAsync(copyRoot, solutionFileName, ownsDirectory: true);
    }

    public static async Task<HotServerProcess> StartInDirectoryAsync(
        string directory, string solutionFileName, bool ownsDirectory = false)
    {
        var identity = WorkspaceIdentity.Resolve(Path.Combine(directory, solutionFileName));

        // The Reforge.dll beside this test assembly is byte-identical to the one loaded here, so the
        // server advertises this process's build identity and the client's version gate admits it.
        var psi = CreateStartInfo(directory, "serve", "--solution", identity.Path, "--port", "0", "--idle-timeout", "5");

        var server = new HotServerProcess(new Process { StartInfo = psi }, ownsDirectory ? directory : null, identity);
        server._process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                lock (server._log) server._log.Add(e.Data);
        };
        server._process.OutputDataReceived += (_, _) => { };
        server._process.Start();
        server._process.BeginErrorReadLine();
        server._process.BeginOutputReadLine();

        try
        {
            await server.WaitUntilListeningAsync();
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
        return server;
    }

    public static ProcessStartInfo CreateStartInfo(string directory, params string[] args)
    {
        var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = directory
        };
        psi.ArgumentList.Add(typeof(ServerClient).Assembly.Location);
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        return psi;
    }

    private static void CopyTree(string source, string destination)
    {
        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            var name = Path.GetFileName(dir);
            if (name is "bin" or "obj" or ".reforge-ports") continue;
            CopyTree(dir, Directory.CreateDirectory(Path.Combine(destination, name)).FullName);
        }
        foreach (var file in Directory.EnumerateFiles(source))
            if (Path.GetFileName(file) != ".reforge-port")
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
    }

    private async Task WaitUntilListeningAsync()
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromMinutes(2))
        {
            if (_process.HasExited)
                throw new InvalidOperationException($"reforge serve exited with {_process.ExitCode} before listening:\n{Log}");

            if (File.Exists(PortFile))
            {
                try
                {
                    var endpoint = ServerClient.ParsePortFile(await File.ReadAllTextAsync(PortFile));
                    if (endpoint is not null)
                    {
                        Port = endpoint.Port;
                        return;
                    }
                }
                catch (IOException)
                {
                    // still being written
                }
            }
            await Task.Delay(100);
        }
        throw new TimeoutException($"reforge serve did not write its port file:\n{Log}");
    }

    public string Log
    {
        get { lock (_log) return string.Join('\n', _log); }
    }

    public int LogLineCount
    {
        get { lock (_log) return _log.Count; }
    }

    public IReadOnlyList<string> LogSince(int line)
    {
        lock (_log) return _log.Skip(line).ToList();
    }

    /// <summary>Waits for a server log line, written after <paramref name="sinceLine"/>, that matches.</summary>
    public async Task<string> WaitForLogAsync(int sinceLine, Func<string, bool> match)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(60))
        {
            var hit = LogSince(sinceLine).FirstOrDefault(match);
            if (hit is not null) return hit;
            await Task.Delay(50);
        }
        throw new TimeoutException($"no matching server log line after line {sinceLine}:\n{Log}");
    }

    /// <summary>
    /// Relays through the production client, exactly as <c>Program</c> does, capturing what it
    /// prints. A null exit code means the client refused to relay — the test fails on that.
    /// </summary>
    public async Task<(int? ExitCode, string Stdout, string Stderr)> RelayAsync(params string[] args)
    {
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            var exitCode = await ServerClient.TryRelayAsync([.. args, "--solution", SolutionPath]);
            return (exitCode, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
        }
    }

    /// <summary>Sends raw bytes over a socket — for what the production client would never send.</summary>
    public async Task<string> SendRawAsync(string request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, Port);
        var stream = client.GetStream();
        var bytes = new UTF8Encoding(false).GetBytes(request);
        await stream.WriteAsync(bytes);
        client.Client.Shutdown(SocketShutdown.Send);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    public async Task<int> WaitForExitAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await _process.WaitForExitAsync(timeout.Token);
        return _process.ExitCode;
    }

    /// <summary>Writes the file the way editors do — a temp file renamed over the target — so the
    /// server can never observe it half-written.</summary>
    public static void WriteAtomically(string path, string content)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, content);
        File.Move(temp, path, overwrite: true);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited)
            {
                try
                {
                    await SendRawAsync(ServerClient.ShutdownRequest + "\n");
                    await WaitForExitAsync();
                }
                catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
        }
        finally
        {
            _process.Dispose();
            if (_copyRoot is not null)
            {
                try { Directory.Delete(_copyRoot, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}

/// <summary>One live server over a temp copy of SampleSolution, shared by the round-trip tests.</summary>
public sealed class HotSampleServerFixture : IAsyncLifetime
{
    internal HotServerProcess Server { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var repoRoot = SampleSolutionFixture.FindRepoRoot(Path.GetDirectoryName(typeof(HotSampleServerFixture).Assembly.Location)!);
        Server = await HotServerProcess.StartAsync(Path.Combine(repoRoot, "test", "SampleSolution"), "SampleSolution.slnx");
    }

    public async Task DisposeAsync() => await Server.DisposeAsync();
}

/// <summary>
/// S004: the hot path over a real socket. The registry and dispatch tests in
/// <see cref="CommandRegistryTests"/> stop short of the wire; these exercise the client, the framing
/// and the server process together, which is the only place a framing or stream-capture regression
/// would show.
/// </summary>
public class HotServerRoundTripTests : IClassFixture<HotSampleServerFixture>
{
    private readonly HotServerProcess _server;

    public HotServerRoundTripTests(HotSampleServerFixture fixture) => _server = fixture.Server;

    /// <summary>
    /// A valid invocation of every relay-eligible command against SampleSolution, and a line its
    /// real output contains. The help text contains none of these, so a command the server cannot
    /// dispatch fails here rather than passing as "exit 0, some output".
    /// </summary>
    public static TheoryData<string[], string> ValidInvocations => new()
    {
        { ["references", "IUserService"], "references of SampleSolution.Core.Interfaces.IUserService" },
        { ["callers", "UserService.GetUserAsync"], "callers of SampleSolution.Services.UserService.GetUserAsync" },
        { ["implementations", "IUserService"], "implementations of SampleSolution.Core.Interfaces.IUserService" },
        { ["members", "UserService"], "members of SampleSolution.Services.UserService" },
        { ["dependencies", "UserService"], "dependencies of SampleSolution.Services.UserService" },
        { ["injected", "IUserService"], "injected of SampleSolution.Core.Interfaces.IUserService" },
        { ["inheritors", "SampleSolution.Core.Data.DbContext"], "inheritors of SampleSolution.Core.Data.DbContext" },
        { ["call-chain", "BaseRepository.ExecuteQueryAsync"], "call-chain of SampleSolution.Services.Data.BaseRepository.ExecuteQueryAsync" },
        { ["usages", "IUserService"], "usages of SampleSolution.Core.Interfaces.IUserService" },
        { ["parameters", "--name", "isPrivileged"], "parameters of name~'isPrivileged'" },
        { ["dbset-usage", "UserService"], "dbset-usage of SampleSolution.Services.UserService" },
        { ["ownership-violations", "--owner", "UserService", "--tables", "Users"], "ownership-violations of UserService owning Users" },
        { ["service-map"], "services in service-map" },
        { ["health"], "types analyzed" },
        { ["snapshot"], "reforge snapshot — SampleSolution.slnx" },
        { ["cycles"], "reforge cycles" },
        { ["audit-auth"], "audit-auth of issues" },
        { ["audit-cache"], "audit-cache of issues" },
        { ["audit-immutable", "--types", "User"], "audit-immutable of User" },
        { ["audit-ef"], "audit-ef of EF Core patterns" },
        { ["audit-surface", "IUserService"], "SampleSolution.Core.Interfaces.IUserService - 2 methods" },
        { ["audit-downstream", "UserService"], "SampleSolution.Services.UserService - 14 methods" },
        { ["surface-score"], "surface-score: surface=" },
        { ["section-shape"], "section-shape (9 sections)" },
        { ["misplaced"], "AppDbContext.OnModelCreating" },
    };

    /// <summary>The table above has to grow with the registry, or a new command goes untested.</summary>
    [Fact]
    public void ValidInvocations_CoverEveryRelayEligibleCommand()
    {
        var covered = ValidInvocations.Select(row => ((string[])row[0])[0]).Order(StringComparer.Ordinal);
        var eligible = CommandRegistry.Specs.Where(s => s.RelayEligible).Select(s => s.Name).Order(StringComparer.Ordinal);

        Assert.Equal(eligible, covered);
    }

    [Theory]
    [MemberData(nameof(ValidInvocations))]
    public async Task EveryRelayEligibleCommand_RunsOnTheServer(string[] args, string expected)
    {
        var (exitCode, stdout, stderr) = await _server.RelayAsync(args);

        Assert.True(exitCode is not null, $"the client did not relay: {stderr}");
        Assert.True(exitCode == 0, $"exit {exitCode}\nstderr: {stderr}\nstdout: {stdout}");
        Assert.Contains(expected, stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("Usage:", stdout, StringComparison.Ordinal);
    }

    /// <summary>Every relay-eligible command with a required argument or option, read off the registry.</summary>
    public static TheoryData<string> CommandsWithRequiredInput()
    {
        var options = new CommandOptions(
            new Option<string?>("--solution") { Recursive = true },
            new Option<OutputFormat>("--format") { Recursive = true },
            new Option<int?>("--limit") { Recursive = true });

        var data = new TheoryData<string>();
        foreach (var spec in CommandRegistry.Specs.Where(s => s.RelayEligible))
        {
            var command = CommandRegistry.Create(spec.Name, options);
            if (command.Arguments.Any(a => a.Arity.MinimumNumberOfValues > 0) || command.Options.Any(o => o.Required))
                data.Add(spec.Name);
        }
        return data;
    }

    /// <summary>
    /// A parse error has to come back as one, as on the cold path: non-zero, with the reason on the
    /// client's stderr rather than the server's console. (The usage text on stdout is what the cold
    /// path prints too; the exit code is what tells a script it is not a result.)
    /// </summary>
    [Theory]
    [MemberData(nameof(CommandsWithRequiredInput))]
    public async Task CommandMissingRequiredInput_FailsWithTheParseErrorOnStderr(string command)
    {
        var (exitCode, _, stderr) = await _server.RelayAsync(command);

        Assert.True(exitCode is not null, $"the client did not relay: {stderr}");
        Assert.NotEqual(0, exitCode);
        Assert.Contains("required", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("skill")]        // relay-ineligible: the server never registers it
    [InlineData("serve")]        // would nest a server
    [InlineData("stop")]         // shutdown goes through the bare sentinel, never a framed request
    [InlineData("no-such-command")]
    public async Task CommandTheServerCannotRun_IsRefusedOverTheWire(string command)
    {
        var raw = await _server.SendRawAsync(ServerClient.FormatRequest(Directory.GetCurrentDirectory(), [command]));
        var response = ServerClient.ParseResponse(raw);

        Assert.NotNull(response);
        Assert.NotEqual(0, response!.Value.ExitCode);
        Assert.Contains($"'{command}' is not a command the reforge server can run", response.Value.Stderr, StringComparison.Ordinal);
        Assert.Equal("", response.Value.Stdout);
    }

    [Fact]
    public async Task UnframedRequest_IsRefusedOverTheWire()
    {
        var response = ServerClient.ParseResponse(await _server.SendRawAsync("references IUserService\n"));

        Assert.NotNull(response);
        Assert.NotEqual(0, response!.Value.ExitCode);
        Assert.Contains("framing", response.Value.Stderr, StringComparison.Ordinal);
        Assert.Equal("", response.Value.Stdout);
    }

    /// <summary>JSON on stdout has to survive the wire intact, with nothing from stderr mixed in.</summary>
    [Fact]
    public async Task JsonOutput_ArrivesOnStdoutAlone_AndParses()
    {
        var (exitCode, stdout, stderr) = await _server.RelayAsync("--format", "json", "references", "IUserService");

        Assert.Equal(0, exitCode);
        using var json = JsonDocument.Parse(stdout);
        Assert.Equal("references", json.RootElement.GetProperty("command").GetString());
        Assert.DoesNotContain("{", stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// surface-score reports its token total on stderr and its scores on stdout. Each has to land
    /// on its own side of the frame.
    /// </summary>
    [Fact]
    public async Task StderrAndStdout_StayApartAcrossTheWire()
    {
        var (exitCode, stdout, stderr) = await _server.RelayAsync("surface-score");

        Assert.Equal(0, exitCode);
        Assert.Contains("tokens: total", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("tokens: total", stdout, StringComparison.Ordinal);
        Assert.Contains("surface-score:", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("surface-score:", stderr, StringComparison.Ordinal);
    }
}

/// <summary>
/// The file-watcher path of a live server, each test against its own one-project solution so edits
/// cannot leak between tests. "Without a full reload" is read off the server's own log: it names
/// which kind of reload it did.
/// </summary>
public class HotServerReloadTests
{
    private static string CreateMiniSolution()
    {
        var dir = Directory.CreateTempSubdirectory("reforge-mini-src-").FullName;
        File.WriteAllText(Path.Combine(dir, "Mini.slnx"), "<Solution>\n  <Project Path=\"Lib/Lib.csproj\" />\n</Solution>\n");
        Directory.CreateDirectory(Path.Combine(dir, "Lib"));
        File.WriteAllText(Path.Combine(dir, "Lib", "Lib.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n");
        File.WriteAllText(Path.Combine(dir, "Lib", "Greeter.cs"), "namespace Mini;\n\npublic class Greeter\n{\n    public void Hello() { }\n}\n");
        File.WriteAllText(Path.Combine(dir, "Lib", "Caller.cs"), "namespace Mini;\n\npublic class Caller\n{\n    public void Run(Greeter g) => g.Hello();\n}\n");
        return dir;
    }

    private static async Task<HotServerProcess> StartMiniServerAsync()
    {
        var source = CreateMiniSolution();
        try
        {
            return await HotServerProcess.StartAsync(source, "Mini.slnx");
        }
        finally
        {
            Directory.Delete(source, recursive: true);
        }
    }

    private static bool IsIncremental(string line) => line.StartsWith("Workspace incrementally updated", StringComparison.Ordinal);
    private static bool IsFullReload(string line) => line.StartsWith("Workspace reloaded", StringComparison.Ordinal);

    [Fact]
    public async Task RelayRequiresTheRequestedSolutionAndConfiguration()
    {
        await using var server = await StartMiniServerAsync();
        var sibling = CreateMiniSolution();
        var serverDirectory = Path.GetDirectoryName(server.SolutionPath)!;
        var otherSolution = Path.Combine(serverDirectory, "Other.slnx");
        File.Copy(server.SolutionPath, otherSolution);
        var originalDirectory = Directory.GetCurrentDirectory();
        var configuration = Environment.GetEnvironmentVariable("REFORGE_CONFIGURATION");
        try
        {
            Directory.SetCurrentDirectory(serverDirectory);
            Assert.Equal(0, await ServerClient.TryRelayAsync(["members", "Greeter", "--solution=./Mini.slnx"]));
            Assert.Null(await ServerClient.TryRelayAsync(["members", "Greeter", "--solution", "Other.slnx"]));
            Assert.Null(await ServerClient.TryRelayAsync(["members", "Greeter", "--solution=Other.slnx"]));
            Assert.Null(await ServerClient.TryRelayAsync(["members", "Greeter", "--solution", Path.Combine(sibling, "Mini.slnx")]));
            Assert.Null(await ServerClient.TryRelayAsync(["members", "Greeter", "--solution", "Missing.slnx"]));

            var identity = WorkspaceIdentity.Resolve(server.SolutionPath);
            var wrongConfig = identity with { Configuration = identity.Configuration + "-other" };
            foreach (var request in new[]
                     {
                         ServerClient.FormatRequest(serverDirectory, ["members", "Greeter", "--solution=Other.slnx"], identity),
                         ServerClient.FormatRequest(serverDirectory, ["members", "Greeter", "--solution=Mini.slnx"], wrongConfig)
                     })
                Assert.Equal(ServerClient.WorkspaceMismatch, await server.SendRawAsync(request));

            Environment.SetEnvironmentVariable("REFORGE_CONFIGURATION", wrongConfig.Configuration);
            Assert.Null(await ServerClient.TryRelayAsync(["members", "Greeter", "--solution", server.SolutionPath]));
        }
        finally
        {
            Environment.SetEnvironmentVariable("REFORGE_CONFIGURATION", configuration);
            Directory.SetCurrentDirectory(originalDirectory);
            Directory.Delete(sibling, recursive: true);
        }
    }

    [Fact]
    public async Task EditedSourceFile_IsServedWithoutAFullReload()
    {
        await using var server = await StartMiniServerAsync();
        var lib = Path.Combine(Path.GetDirectoryName(server.SolutionPath)!, "Lib");

        var before = await server.RelayAsync("callers", "Greeter.Hello");
        Assert.Equal(0, before.ExitCode);
        Assert.DoesNotContain("Wave", before.Stdout, StringComparison.Ordinal);

        var mark = server.LogLineCount;
        HotServerProcess.WriteAtomically(Path.Combine(lib, "Caller.cs"),
            "namespace Mini;\n\npublic class Caller\n{\n    public void Run(Greeter g) => g.Hello();\n\n    public void Wave(Greeter g) => g.Hello();\n}\n");
        await server.WaitForLogAsync(mark, IsIncremental);

        var after = await server.RelayAsync("callers", "Greeter.Hello");
        Assert.Equal(0, after.ExitCode);
        Assert.Contains("Wave", after.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(server.LogSince(mark), IsFullReload);
        // The reload ran concurrently with nothing here, but its log line must never be relayed.
        Assert.DoesNotContain("Workspace", after.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddedAndDeletedSourceFiles_AreServedWithoutAFullReload()
    {
        await using var server = await StartMiniServerAsync();
        var lib = Path.Combine(Path.GetDirectoryName(server.SolutionPath)!, "Lib");
        var visitor = Path.Combine(lib, "Visits", "Visitor.cs");

        var mark = server.LogLineCount;
        Directory.CreateDirectory(Path.GetDirectoryName(visitor)!);
        HotServerProcess.WriteAtomically(visitor,
            "namespace Mini.Visits;\n\npublic class Visitor\n{\n    public void Knock(Mini.Greeter g) => g.Hello();\n}\n");
        await server.WaitForLogAsync(mark, IsIncremental);

        var added = await server.RelayAsync("callers", "Greeter.Hello");
        Assert.Equal(0, added.ExitCode);
        Assert.Contains("Visitor", added.Stdout, StringComparison.Ordinal);

        var markDelete = server.LogLineCount;
        File.Delete(visitor);
        await server.WaitForLogAsync(markDelete, IsIncremental);

        var deleted = await server.RelayAsync("callers", "Greeter.Hello");
        Assert.Equal(0, deleted.ExitCode);
        Assert.DoesNotContain("Visitor", deleted.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(server.LogSince(mark), IsFullReload);
    }

    [Fact]
    public async Task EditedProjectFile_TriggersAFullReload()
    {
        await using var server = await StartMiniServerAsync();
        var csproj = Path.Combine(Path.GetDirectoryName(server.SolutionPath)!, "Lib", "Lib.csproj");

        var mark = server.LogLineCount;
        HotServerProcess.WriteAtomically(csproj,
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n    <RootNamespace>Mini</RootNamespace>\n  </PropertyGroup>\n</Project>\n");
        await server.WaitForLogAsync(mark, IsFullReload);

        var after = await server.RelayAsync("members", "Greeter");
        Assert.Equal(0, after.ExitCode);
        Assert.Contains("Hello", after.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InitiallyMissingProject_AllowsReloadUntilAnotherProjectGoesMissing()
    {
        var source = CreateMiniSolution();
        try
        {
            var manifest = Path.Combine(source, "Mini.slnx");
            File.WriteAllText(manifest,
                """<Solution><Project Path="Lib/Lib.csproj" /><Project Path="Extra/Extra.csproj" /></Solution>""");
            await using var server = await HotServerProcess.StartAsync(source, "Mini.slnx");
            var root = Path.GetDirectoryName(server.SolutionPath)!;
            var lib = Path.Combine(root, "Lib", "Lib.csproj");
            var extra = Path.Combine(root, "Extra", "Extra.csproj");
            var project = File.ReadAllText(lib);

            var initial = await server.RelayAsync("members", "Greeter");
            Assert.True(initial.ExitCode == 0, initial.Stderr);
            Assert.Contains("Hello", initial.Stdout, StringComparison.Ordinal);

            var mark = server.LogLineCount;
            HotServerProcess.WriteAtomically(lib, project + "\n");
            await server.WaitForLogAsync(mark, IsFullReload);
            var afterReload = await server.RelayAsync("members", "Greeter");
            Assert.True(afterReload.ExitCode == 0, afterReload.Stderr);
            Assert.Contains("Hello", afterReload.Stdout, StringComparison.Ordinal);

            File.Delete(lib);
            Directory.CreateDirectory(Path.GetDirectoryName(extra)!);
            HotServerProcess.WriteAtomically(extra, project);
            var failed = await server.RelayAsync("members", "Greeter");
            Assert.Equal(1, failed.ExitCode);
            Assert.Contains("Workspace reload failed", failed.Stderr, StringComparison.Ordinal);
            Assert.Contains("Lib.csproj", failed.Stderr, StringComparison.Ordinal);

            HotServerProcess.WriteAtomically(lib, project);
            var recovered = await server.RelayAsync("members", "Greeter");
            Assert.True(recovered.ExitCode == 0, recovered.Stderr);
            Assert.Contains("Hello", recovered.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(source, recursive: true);
        }
    }

    [Fact]
    public async Task SameFolderServers_DiscoverAndStopEachSolutionAndConfigurationIndependently()
    {
        var source = CreateMiniSolution();
        var originalConfiguration = Environment.GetEnvironmentVariable("REFORGE_CONFIGURATION");
        try
        {
            File.Copy(Path.Combine(source, "Mini.slnx"), Path.Combine(source, "Other.slnx"));
            Environment.SetEnvironmentVariable("REFORGE_CONFIGURATION", "Debug");
            await using var first = await HotServerProcess.StartInDirectoryAsync(source, "Mini.slnx");
            await using var sibling = await HotServerProcess.StartInDirectoryAsync(source, "Other.slnx");
            Environment.SetEnvironmentVariable("REFORGE_CONFIGURATION", "Release");
            await using var otherConfiguration = await HotServerProcess.StartInDirectoryAsync(source, "Mini.slnx");

            Assert.Equal(3, new[] { first.Port, sibling.Port, otherConfiguration.Port }.Distinct().Count());
            Assert.Equal(otherConfiguration.Port, ServerClient.FindServerEndpoint(["--solution", first.SolutionPath])?.Port);
            Assert.Null(ServerClient.FindServerEndpoint(["--solution", sibling.SolutionPath]));
            Assert.Equal(0, (await otherConfiguration.RelayAsync("members", "Greeter")).ExitCode);

            Environment.SetEnvironmentVariable("REFORGE_CONFIGURATION", "Debug");
            Assert.Equal(first.Port, ServerClient.FindServerEndpoint(["--solution", first.SolutionPath])?.Port);
            Assert.Equal(sibling.Port, ServerClient.FindServerEndpoint(["--solution", sibling.SolutionPath])?.Port);

            var duplicate = await RunCliAsync(source, "serve", "--solution", first.SolutionPath);
            Assert.NotEqual(0, duplicate.ExitCode);
            Assert.Contains("Could not reserve the hot server endpoint", duplicate.Stderr, StringComparison.Ordinal);
            Assert.Equal(0, (await first.RelayAsync("members", "Greeter")).ExitCode);

            // A stale endpoint can refer to a port which a different instance now owns.
            var staleSolution = Path.Combine(source, "Stale.slnx");
            File.Copy(first.SolutionPath, staleSolution);
            var staleIdentity = WorkspaceIdentity.Resolve(staleSolution);
            var stalePortFile = ServerClient.PortFilePath(staleIdentity);
            File.WriteAllText(stalePortFile, ServerClient.FormatPortFile(first.Port, staleIdentity, Guid.NewGuid()));
            var staleStop = await RunCliAsync(source, "stop", "--solution", staleSolution);
            Assert.Contains("Removed stale port file", staleStop.Stdout, StringComparison.Ordinal);
            Assert.False(File.Exists(stalePortFile));
            Assert.Equal(0, (await first.RelayAsync("members", "Greeter")).ExitCode);

            await StopAsync(first);
            Assert.Equal(0, (await sibling.RelayAsync("members", "Greeter")).ExitCode);
            await StopAsync(sibling);

            Environment.SetEnvironmentVariable("REFORGE_CONFIGURATION", "Release");
            Assert.Equal(0, (await otherConfiguration.RelayAsync("members", "Greeter")).ExitCode);
            await StopAsync(otherConfiguration);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REFORGE_CONFIGURATION", originalConfiguration);
            Directory.Delete(source, recursive: true);
        }

        async Task StopAsync(HotServerProcess server)
        {
            var stopped = await RunCliAsync(source, "stop", "--solution", server.SolutionPath);
            Assert.True(stopped.ExitCode == 0, stopped.Stderr);
            Assert.Contains("Server stopped.", stopped.Stdout, StringComparison.Ordinal);
            Assert.False(File.Exists(server.PortFile));
            using var releasedLock = ServerClient.LockPortFile(server.PortFile);
            Assert.Equal(0, await server.WaitForExitAsync());
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(string directory, params string[] args)
    {
        using var process = Process.Start(HotServerProcess.CreateStartInfo(directory, args))!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            return (process.ExitCode, await stdout, await stderr);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    [Fact]
    public async Task StopSentinel_ShutsTheServerDown_AndRemovesThePortFile()
    {
        await using var server = await StartMiniServerAsync();
        Assert.True(File.Exists(server.PortFile));

        var response = ServerClient.ParseResponse(await server.SendRawAsync(ServerClient.ShutdownRequest + "\n"));

        Assert.NotNull(response);
        Assert.Equal(0, response!.Value.ExitCode);
        Assert.Contains("shutting down", response.Value.Stdout, StringComparison.Ordinal);
        Assert.Equal(0, await server.WaitForExitAsync());
        Assert.False(File.Exists(server.PortFile));
        Assert.DoesNotContain("Unhandled exception", server.Log, StringComparison.Ordinal);
    }
}
