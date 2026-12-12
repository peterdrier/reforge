using System.CommandLine;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reforge.Tests;

/// <summary>
/// <c>reforge mcp</c>: the JSON-RPC handshake, tool schemas derived from the registry's commands,
/// tool calls against the sample solution, and the framing guarantee — stdout carries frames and
/// nothing else. Most cases drive <see cref="McpServer"/> over in-memory streams; the last one runs
/// the real process over real stdio.
/// </summary>
[Collection("SampleSolution")]
public class McpServerTests
{
    private readonly SampleSolutionFixture _fixture;

    public McpServerTests(SampleSolutionFixture fixture) => _fixture = fixture;

    /// <summary>A workspace that never finishes loading. Anything that waits on it hangs the test.</summary>
    private static readonly Task NeverLoads = new TaskCompletionSource().Task;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private static string Request(int id, string method, JsonObject? parameters = null)
    {
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (parameters is not null) request["params"] = parameters;
        return request.ToJsonString();
    }

    private static string Call(int id, string tool, string argumentsJson = "{}") =>
        Request(id, "tools/call", new JsonObject { ["name"] = tool, ["arguments"] = JsonNode.Parse(argumentsJson) });

    private static string Initialize(int id, string protocolVersion) => Request(id, "initialize", new JsonObject
    {
        ["protocolVersion"] = protocolVersion,
        ["capabilities"] = new JsonObject(),
        ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" }
    });

    /// <summary>
    /// Runs the server to end of input and returns every frame it wrote. Fails if any line of the
    /// output is not a JSON-RPC 2.0 object — the framing guarantee every test gets for free.
    /// </summary>
    private static async Task<List<JsonObject>> ExchangeAsync(Task workspaceReady, params string[] frames)
    {
        var output = new StringWriter();
        var input = new StringReader(string.Join("\n", frames) + "\n");
        await new McpServer(output, workspaceReady).RunAsync(input, CancellationToken.None).WaitAsync(Timeout);
        return ParseFrames(output.ToString());
    }

    private static List<JsonObject> ParseFrames(string output) =>
        output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line =>
            {
                var frame = Assert.IsType<JsonObject>(JsonNode.Parse(line));
                Assert.Equal("2.0", (string?)frame["jsonrpc"]);
                return frame;
            })
            .ToList();

    private async Task<List<JsonObject>> ExchangeHotAsync(params string[] frames)
    {
        WorkspaceHelper.HotSolution = _fixture.Solution;
        try
        {
            return await ExchangeAsync(Task.CompletedTask, frames);
        }
        finally
        {
            WorkspaceHelper.HotSolution = null;
        }
    }

    private static Dictionary<string, JsonObject> ToolsByName(JsonObject toolsListResponse) =>
        toolsListResponse["result"]!["tools"]!.AsArray()
            .Select(t => t!.AsObject())
            .ToDictionary(t => (string)t["name"]!, StringComparer.Ordinal);

    private static async Task<Dictionary<string, JsonObject>> ListToolsAsync() =>
        ToolsByName(Assert.Single(await ExchangeAsync(NeverLoads, Request(1, "tools/list"))));

    private static string Text(JsonObject callResponse, int index = 0) =>
        (string)callResponse["result"]!["content"]![index]!["text"]!;

    private static bool IsError(JsonObject callResponse) => (bool)callResponse["result"]!["isError"]!;

    private static int ErrorCode(JsonObject response) => (int)response["error"]!["code"]!;

    // ---------------- Handshake ----------------

    /// <summary>
    /// The workspace here never loads, so this completing at all proves initialize, ping and
    /// tools/list never wait on MSBuild — clients give up on a server slow to initialize.
    /// </summary>
    [Fact]
    public async Task Handshake_AnswersEveryRequest_WithoutWaitingForTheWorkspace()
    {
        var frames = await ExchangeAsync(NeverLoads,
            Initialize(1, "2025-03-26"),
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            Request(2, "ping"),
            Request(3, "tools/list"));

        Assert.Equal([1, 2, 3], frames.Select(f => (int)f["id"]!));

        var init = frames[0]["result"]!;
        Assert.Equal("2025-03-26", (string?)init["protocolVersion"]);
        Assert.IsType<JsonObject>(init["capabilities"]?["tools"]);
        Assert.Equal("reforge", (string?)init["serverInfo"]?["name"]);
        Assert.False(string.IsNullOrEmpty((string?)init["serverInfo"]?["version"]));

        Assert.Empty(frames[1]["result"]!.AsObject());
        Assert.NotEmpty(frames[2]["result"]!["tools"]!.AsArray());
    }

    [Theory]
    [InlineData("2024-11-05", "2024-11-05")]
    [InlineData("2025-03-26", "2025-03-26")]
    [InlineData("2025-06-18", "2025-06-18")]
    [InlineData("1999-01-01", "2025-03-26")]
    public async Task Initialize_EchoesASupportedVersion_AndFallsBackOtherwise(string requested, string expected)
    {
        var response = Assert.Single(await ExchangeAsync(NeverLoads, Initialize(1, requested)));
        Assert.Equal(expected, (string?)response["result"]!["protocolVersion"]);
    }

    [Fact]
    public async Task Notifications_GetNoResponse()
    {
        var frames = await ExchangeAsync(NeverLoads,
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":7}}""");

        Assert.Empty(frames);
    }

    // ---------------- tools/list ----------------

    [Fact]
    public async Task ToolsList_OffersExactlyTheRelayEligibleCommands()
    {
        var tools = await ListToolsAsync();

        var expected = CommandRegistry.Specs.Where(s => s.RelayEligible).Select(s => McpServer.ToolName(s.Name));
        Assert.Equal(expected.Order(StringComparer.Ordinal), tools.Keys.Order(StringComparer.Ordinal));

        foreach (var name in new[] { "reforge_references", "reforge_surface_score", "reforge_audit_downstream", "reforge_misplaced" })
            Assert.Contains(name, tools.Keys);
        foreach (var name in new[] { "reforge_serve", "reforge_mcp", "reforge_skill", "reforge_stop" })
            Assert.DoesNotContain(name, tools.Keys);
    }

    /// <summary>
    /// Every tool's schema is read off its command: each argument and option appears with the JSON
    /// type its value type maps to, and whatever System.CommandLine requires is in <c>required</c>.
    /// </summary>
    [Fact]
    public async Task ToolsList_SchemasMirrorEachCommandsArgumentsAndOptions()
    {
        var tools = await ListToolsAsync();
        var options = new CommandOptions(
            new Option<string?>("--solution"), new Option<OutputFormat>("--format"), new Option<int?>("--limit"));

        foreach (var spec in CommandRegistry.Specs.Where(s => s.RelayEligible))
        {
            var command = CommandRegistry.Create(spec.Name, options);
            var tool = tools[McpServer.ToolName(spec.Name)];
            Assert.Equal(command.Description, (string?)tool["description"]);

            var schema = tool["inputSchema"]!.AsObject();
            Assert.Equal("object", (string?)schema["type"]);
            var properties = schema["properties"]!.AsObject();
            var required = schema["required"]?.AsArray().Select(r => (string)r!).ToList() ?? [];

            foreach (var name in required)
                Assert.True(properties.ContainsKey(name), $"{spec.Name}: required '{name}' has no property");

            foreach (var argument in command.Arguments)
            {
                Assert.Equal("string", (string?)properties[argument.Name]?["type"]);
                Assert.Equal(argument.Arity.MinimumNumberOfValues > 0, required.Contains(argument.Name));
            }

            foreach (var option in command.Options)
            {
                var name = option.Name.TrimStart('-').Replace('-', '_');
                var type = Nullable.GetUnderlyingType(option.ValueType) ?? option.ValueType;
                var expected = type == typeof(bool) ? "boolean"
                    : type == typeof(int) ? "integer"
                    : type == typeof(string[]) ? "array"
                    : "string";
                Assert.Equal(expected, (string?)properties[name]?["type"]);
                Assert.Equal(option.Required, required.Contains(name));
            }

            // The server owns the solution; format defaults to JSON; --limit is offered only by commands that accept it.
            Assert.False(properties.ContainsKey("solution"), spec.Name);
            Assert.Equal("json", (string?)properties["format"]?["default"]);
            Assert.Equal(["compact", "json", "markdown"], properties["format"]!["enum"]!.AsArray().Select(v => (string)v!));
            Assert.Equal(command.Options.Any(o => o.Name == "--limit"), properties.ContainsKey("limit"));
        }
    }

    [Fact]
    public async Task ToolsList_SpotChecks()
    {
        var tools = await ListToolsAsync();
        JsonObject Properties(string tool) => tools[tool]["inputSchema"]!["properties"]!.AsObject();
        List<string> Required(string tool) =>
            tools[tool]["inputSchema"]!["required"]?.AsArray().Select(r => (string)r!).ToList() ?? [];

        Assert.Equal(["symbol"], Required("reforge_references"));
        Assert.Equal(["owner", "tables"], Required("reforge_ownership_violations").Order(StringComparer.Ordinal));
        Assert.Empty(Required("reforge_surface_score"));

        var score = Properties("reforge_surface_score");
        Assert.Equal("boolean", (string?)score["all"]?["type"]);
        Assert.Equal("boolean", (string?)score["list_groups"]?["type"]);
        Assert.Equal("integer", (string?)score["top"]?["type"]);
        Assert.Equal(10, (int?)score["top"]?["default"]);

        Assert.Equal("array", (string?)Properties("reforge_misplaced")["verdict"]?["type"]);
        Assert.Equal(5, (int?)Properties("reforge_call_chain")["depth"]?["default"]);
    }

    // ---------------- tools/call ----------------

    [Theory]
    [InlineData("reforge_references", """{"symbol":"SampleSolution.Services.UserService"}""")]
    [InlineData("reforge_callers", """{"method":"IUserService.GetUserAsync"}""")]
    [InlineData("reforge_members", """{"type":"SampleSolution.Services.UserService"}""")]
    [InlineData("reforge_surface_score", "{}")]
    [InlineData("reforge_misplaced", "{}")]
    [InlineData("reforge_section_shape", "{}")]
    public async Task ToolsCall_RunsTheCommandOnTheHotSolution_AndDefaultsToJson(string tool, string arguments)
    {
        var response = Assert.Single(await ExchangeHotAsync(Call(1, tool, arguments)));

        Assert.False(IsError(response), Text(response));
        using var json = JsonDocument.Parse(Text(response));
        Assert.Equal(JsonValueKind.Object, json.RootElement.ValueKind);
    }

    [Fact]
    public async Task Members_ReportsUnknownAndAmbiguousTypesAsToolErrors()
    {
        var frames = await ExchangeHotAsync(
            Call(1, "reforge_members", """{"type":"NoSuchType"}"""),
            Call(2, "reforge_members", """{"type":"User"}"""),
            Call(3, "reforge_members", """{"type":"SampleSolution.Core.Models.User"}"""));

        Assert.True(IsError(frames[0]));
        using (var missing = JsonDocument.Parse(Text(frames[0])))
            Assert.Equal("notFound", missing.RootElement.GetProperty("status").GetString());

        Assert.True(IsError(frames[1]));
        using (var ambiguous = JsonDocument.Parse(Text(frames[1])))
        {
            Assert.Equal("ambiguous", ambiguous.RootElement.GetProperty("status").GetString());
            Assert.True(ambiguous.RootElement.GetProperty("candidates").GetArrayLength() >= 2);
        }

        Assert.False(IsError(frames[2]), Text(frames[2]));
        using var resolved = JsonDocument.Parse(Text(frames[2]));
        Assert.Equal("SampleSolution.Core.Models.User", resolved.RootElement.GetProperty("symbol").GetString());
        Assert.True(resolved.RootElement.GetProperty("total").GetInt32() > 0);
    }

    /// <summary>Integer, enum and boolean arguments all reach the command line as the command reads them.</summary>
    [Fact]
    public async Task ToolsCall_TranslatesTypedArgumentsIntoOptions()
    {
        var frames = await ExchangeHotAsync(
            Call(1, "reforge_references", """{"symbol":"SampleSolution.Core.Interfaces.IUserService","limit":1}"""),
            Call(2, "reforge_callers", """{"method":"IUserService.GetUserAsync","format":"compact"}"""),
            Call(3, "reforge_surface_score", """{"list_groups":true,"format":"compact"}"""));

        using (var limited = JsonDocument.Parse(Text(frames[0])))
            Assert.Equal(1, limited.RootElement.GetProperty("results").GetArrayLength());

        Assert.False(IsError(frames[1]));
        Assert.Contains("callers of SampleSolution.Core.Interfaces.IUserService.GetUserAsync", Text(frames[1]), StringComparison.Ordinal);

        Assert.False(IsError(frames[2]), Text(frames[2]));
        Assert.ThrowsAny<JsonException>(() => JsonDocument.Parse(Text(frames[2])));
    }

    [Fact]
    public async Task ToolsCall_MissingRequiredArgument_IsAToolError_NotHelpText()
    {
        var response = Assert.Single(await ExchangeHotAsync(Call(1, "reforge_references")));

        Assert.True(IsError(response));
        Assert.Contains("Required argument missing", Text(response), StringComparison.Ordinal);
        Assert.DoesNotContain("Usage:", Text(response), StringComparison.Ordinal);
    }

    /// <summary>
    /// A non-zero exit is a tool error carrying the command's stderr. This one also shows an array
    /// argument arriving as a repeated option: both values reach the command and both are refused.
    /// </summary>
    [Fact]
    public async Task ToolsCall_NonZeroExit_IsAToolError_WithTheCommandsStderr()
    {
        var response = Assert.Single(await ExchangeHotAsync(Call(1, "reforge_misplaced", """{"verdict":["bogus","nonsense"]}""")));

        Assert.True(IsError(response));
        Assert.Contains("unknown --verdict value(s): bogus, nonsense", Text(response), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("reforge_no_such_tool")]
    [InlineData("reforge_serve")]
    [InlineData("references")]
    public async Task ToolsCall_UnknownTool_IsInvalidParams(string tool)
    {
        var response = Assert.Single(await ExchangeAsync(NeverLoads, Call(1, tool)));

        Assert.Equal(-32602, ErrorCode(response));
        Assert.Contains(tool, (string?)response["error"]!["message"], StringComparison.Ordinal);
    }

    /// <summary><c>solution</c> in particular is refused: the server owns the solution.</summary>
    [Fact]
    public async Task ToolsCall_UnknownArgument_IsInvalidParams()
    {
        var response = Assert.Single(await ExchangeAsync(NeverLoads,
            Call(1, "reforge_references", """{"symbol":"UserService","solution":"Other.slnx"}""")));

        Assert.Equal(-32602, ErrorCode(response));
        Assert.Contains("'solution'", (string?)response["error"]!["message"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ToolsCall_WhenTheWorkspaceFailedToLoad_ReportsItAsAToolError()
    {
        var failed = Task.FromException(new InvalidOperationException("No .slnx or .sln file found"));

        var frames = await ExchangeAsync(failed,
            Initialize(1, "2025-03-26"),
            Call(2, "reforge_references", """{"symbol":"UserService"}"""));

        Assert.NotNull(frames[0]["result"]);
        Assert.True(IsError(frames[1]));
        Assert.Contains("Workspace failed to load: No .slnx or .sln file found", Text(frames[1]), StringComparison.Ordinal);
    }

    // ---------------- Protocol errors ----------------

    [Fact]
    public async Task MalformedJson_IsAParseError_AndTheLoopKeepsServing()
    {
        var frames = await ExchangeAsync(NeverLoads, "not json", "{\"jsonrpc\":", Request(3, "ping"));

        Assert.Equal(3, frames.Count);
        Assert.All(frames.Take(2), f =>
        {
            Assert.Equal(-32700, ErrorCode(f));
            Assert.Null(f["id"]);
        });
        Assert.Equal(3, (int)frames[2]["id"]!);
        Assert.NotNull(frames[2]["result"]);
    }

    [Fact]
    public async Task UnknownMethod_IsMethodNotFound_AndANonRequestIsInvalidRequest()
    {
        var frames = await ExchangeAsync(NeverLoads,
            Request(1, "resources/list"),
            """{"jsonrpc":"2.0","id":2,"method":42}""",
            "[]");

        Assert.Equal(-32601, ErrorCode(frames[0]));
        Assert.Equal(1, (int)frames[0]["id"]!);
        Assert.Equal(-32600, ErrorCode(frames[1]));
        Assert.Equal(2, (int)frames[1]["id"]!);
        Assert.Equal(-32600, ErrorCode(frames[2]));
    }

    // ---------------- Framing ----------------

    /// <summary>
    /// Commands write results to Console.Out and diagnostics to Console.Error. Both are captured into
    /// the tool result: nothing reaches the process's own streams, every output line is a frame, and
    /// the console is restored afterwards. <c>section-shape --section</c> with an unknown name is the
    /// command that writes a diagnostic to stderr beside a normal-looking stdout result.
    /// </summary>
    [Fact]
    public async Task CommandsWritingToBothConsoleStreams_NeverLeakOntoTheTransport()
    {
        var processOut = new StringWriter();
        var processErr = new StringWriter();
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        Console.SetOut(processOut);
        Console.SetError(processErr);
        List<JsonObject> frames;
        try
        {
            frames = await ExchangeHotAsync(
                Call(1, "reforge_section_shape", """{"section":"NoSuchSection"}"""),
                Call(2, "reforge_references", """{"symbol":"SampleSolution.Services.UserService","format":"compact"}"""),
                Request(3, "ping"));

            // Restored: a write now lands where the console pointed before the run.
            Console.Out.Write("out-after");
            Console.Error.Write("err-after");
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
        }

        Assert.Equal("out-after", processOut.ToString());
        Assert.Equal("err-after", processErr.ToString());
        Assert.Equal([1, 2, 3], frames.Select(f => (int)f["id"]!));

        var content = frames[0]["result"]!["content"]!.AsArray();
        Assert.Equal(2, content.Count);
        Assert.Contains("NoSuchSection", Text(frames[0], 1), StringComparison.Ordinal);

        Assert.Contains("references of SampleSolution.Services.UserService", Text(frames[1]), StringComparison.Ordinal);
    }

    /// <summary>
    /// The real process over real stdio: the handshake, a tool call once the workspace loads, a
    /// stdout that holds frames only, and a clean exit when the client closes stdin.
    /// </summary>
    [Fact]
    public async Task McpProcess_ServesOverStdio_AndExitsWhenStdinCloses()
    {
        var solutionPath = Path.Combine(
            SampleSolutionFixture.FindRepoRoot(AppContext.BaseDirectory), "test", "SampleSolution", "SampleSolution.slnx");
        var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { typeof(McpServer).Assembly.Location, "mcp", "--solution", solutionPath })
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            foreach (var frame in new[]
                     {
                         Initialize(1, "2025-03-26"),
                         """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
                         Request(2, "tools/list"),
                         Call(3, "reforge_callers", """{"method":"IUserService.GetUserAsync"}""")
                     })
                await process.StandardInput.WriteLineAsync(frame);
            process.StandardInput.Close();

            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }

        var log = await stderr;
        Assert.True(process.ExitCode == 0, $"exit {process.ExitCode}; stderr:\n{log}");

        var frames = ParseFrames(await stdout);
        Assert.Equal([1, 2, 3], frames.Select(f => (int)f["id"]!));
        Assert.Equal("reforge", (string?)frames[0]["result"]!["serverInfo"]?["name"]);
        Assert.Contains("reforge_callers", ToolsByName(frames[1]).Keys);
        Assert.False(IsError(frames[2]), Text(frames[2]));
        using (var json = JsonDocument.Parse(Text(frames[2])))
            Assert.True(json.RootElement.GetProperty("total").GetInt32() > 0);

        Assert.Contains("Workspace loaded", log, StringComparison.Ordinal);
        Assert.Contains("shutting down", log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FilteredWorkspace_KeepsScopeAcrossReloads_AndReportsFailedReloads()
    {
        var source = Directory.CreateTempSubdirectory("reforge-filter-").FullName;
        try
        {
            foreach (var name in new[] { "Alpha", "Beta" })
            {
                var dir = Directory.CreateDirectory(Path.Combine(source, name)).FullName;
                File.WriteAllText(Path.Combine(dir, name + ".csproj"),
                    """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
                File.WriteAllText(Path.Combine(dir, "Page.cs"),
                    $"namespace {name}; public class Page {{ public void For{name}() {{ }} }}");
            }

            var manifest = """
                Microsoft Visual Studio Solution File, Format Version 12.00
                Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "Alpha", "Alpha\Alpha.csproj", "{11111111-1111-1111-1111-111111111111}"
                EndProject
                Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "Beta", "Beta\Beta.csproj", "{22222222-2222-2222-2222-222222222222}"
                EndProject
                """;
            File.WriteAllText(Path.Combine(source, "Both.sln"), manifest);
            Directory.CreateDirectory(Path.Combine(source, "filters"));
            const string filter = """{"solution":{"path":"../Both.sln","projects":["Beta/Beta.csproj"]}}""";
            File.WriteAllText(Path.Combine(source, "filters", "Selection.slnf"), filter);

            await using var tcp = await HotServerProcess.StartAsync(source, Path.Combine("filters", "Selection.slnf"));
            var root = Path.GetDirectoryName(Path.GetDirectoryName(tcp.SolutionPath))!;
            var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                WorkingDirectory = root,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in new[] { typeof(McpServer).Assembly.Location, "mcp", "--solution", tcp.SolutionPath })
                psi.ArgumentList.Add(arg);

            using var mcp = Process.Start(psi)!;
            var stderr = mcp.StandardError.ReadToEndAsync();
            try
            {
                async Task<JsonObject> SendAsync(string request)
                {
                    await mcp.StandardInput.WriteLineAsync(request);
                    await mcp.StandardInput.FlushAsync();
                    var frame = await mcp.StandardOutput.ReadLineAsync().WaitAsync(Timeout);
                    Assert.NotNull(frame);
                    return Assert.IsType<JsonObject>(JsonNode.Parse(frame));
                }

                async Task AssertScopeAsync(int id, string expected)
                {
                    var (solution, handle) = await WorkspaceHelper.OpenSolutionAsync(tcp.SolutionPath);
                    using (handle)
                    {
                        Assert.Equal(expected, Assert.Single(solution.Projects).AssemblyName);
                        var health = BuildInspector.InspectLoad(solution);
                        Assert.Equal((0, 1, 1), (health.Failures, health.Loaded, health.Total));
                    }

                    var (exitCode, output, error) = await tcp.RelayAsync("surface-score", "--format", "json");
                    Assert.True(exitCode == 0, $"TCP exit {exitCode}: {error}");
                    AssertScore(output, expected);

                    var response = await SendAsync(Call(id, "reforge_surface_score", """{"format":"json"}"""));
                    Assert.False(IsError(response), Text(response));
                    AssertScore(Text(response), expected);
                }

                await AssertScopeAsync(1, "Beta");
                HotServerProcess.WriteAtomically(Path.Combine(root, "Beta", "Page.cs"),
                    "namespace Beta; public class Page { public void FreshAfterSave() { } }");
                var members = await SendAsync(Call(2, "reforge_members", """{"type":"Beta.Page"}"""));
                Assert.False(IsError(members), Text(members));
                Assert.Contains("FreshAfterSave", Text(members), StringComparison.Ordinal);
                Assert.DoesNotContain("ForBeta", Text(members), StringComparison.Ordinal);

                // Changing the parent triggers a full reload from the original filter.
                HotServerProcess.WriteAtomically(Path.Combine(root, "Both.sln"), manifest + "\n");
                await AssertScopeAsync(3, "Beta");
                HotServerProcess.WriteAtomically(tcp.SolutionPath, filter.Replace("Beta", "Alpha", StringComparison.Ordinal));
                await AssertScopeAsync(4, "Alpha");

                HotServerProcess.WriteAtomically(tcp.SolutionPath, "{ broken");
                var failed = await SendAsync(Call(5, "reforge_members", """{"type":"Alpha.Page"}"""));
                Assert.True(IsError(failed));
                Assert.Contains("Workspace reload failed", Text(failed), StringComparison.Ordinal);
                var tcpFailure = await tcp.RelayAsync("members", "Alpha.Page");
                Assert.Equal(1, tcpFailure.ExitCode);
                Assert.Contains("Workspace reload failed", tcpFailure.Stderr, StringComparison.Ordinal);

                HotServerProcess.WriteAtomically(tcp.SolutionPath, filter);
                await AssertScopeAsync(6, "Beta");
                mcp.StandardInput.Close();
                await mcp.WaitForExitAsync().WaitAsync(Timeout);
                Assert.True(mcp.ExitCode == 0, await stderr);
            }
            finally
            {
                if (!mcp.HasExited) mcp.Kill(entireProcessTree: true);
                await mcp.WaitForExitAsync().WaitAsync(Timeout);
            }
        }
        finally
        {
            Directory.Delete(source, recursive: true);
        }
    }

    private static void AssertScore(string output, string expected)
    {
        using var json = JsonDocument.Parse(output);
        var build = json.RootElement.GetProperty("build");
        Assert.False(build.GetProperty("degraded").GetBoolean());
        Assert.Equal(0, build.GetProperty("loadFailures").GetInt32());
        Assert.Equal(1, build.GetProperty("projectsLoaded").GetInt32());
        Assert.Equal(1, build.GetProperty("projectsTotal").GetInt32());
        var group = Assert.Single(json.RootElement.GetProperty("groups").EnumerateArray());
        Assert.Equal(expected, group.GetProperty("name").GetString());
    }
}
