using System.CommandLine;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reforge;

/// <summary>
/// The Model Context Protocol over stdio: newline-delimited JSON-RPC 2.0. Every relay-eligible
/// command in <see cref="CommandRegistry"/> is a tool named <c>reforge_&lt;command&gt;</c>, and its
/// input schema is read off that command's own arguments and options — the same
/// <see cref="Command"/> objects <c>tools/call</c> parses with — so the tool list cannot drift from
/// the CLI.
/// </summary>
/// <remarks>
/// <para>Requests are handled one at a time, in arrival order: the hot server's sequential rule,
/// for the same reason (Roslyn workspaces are not thread-safe for mutation).</para>
/// <para>Only <c>tools/call</c> waits for the workspace. <c>initialize</c> and <c>tools/list</c>
/// answer from the command definitions alone, so a client's handshake never waits on MSBuild —
/// clients time out a server that is slow to initialize.</para>
/// <para>Nothing but frames may reach the transport. A command writes its results with
/// <c>Console.Out</c>, so both console streams are captured around every invocation; the host is
/// responsible for keeping <c>Console.Out</c> off the transport the rest of the time.</para>
/// </remarks>
internal sealed class McpServer
{
    /// <summary>Versions answered as asked. Any other request gets <see cref="FallbackProtocolVersion"/>.</summary>
    private static readonly string[] SupportedProtocolVersions = ["2025-06-18", "2025-03-26", "2024-11-05"];

    private const string FallbackProtocolVersion = "2025-03-26";
    private const string ToolPrefix = "reforge_";

    private const int ParseError = -32700;
    private const int InvalidRequest = -32600;
    private const int MethodNotFound = -32601;
    private const int InvalidParams = -32602;
    private const int InternalError = -32603;

    // Results are full of '<', '>' and '&' (generics, LINQ); the default encoder would escape each.
    private static readonly JsonSerializerOptions FrameOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // A response file (`@path`) is a CLI convenience; from a tool argument it would read any file.
    private static readonly ParserConfiguration ParserConfig = new() { ResponseFileTokenReplacer = null };

    private readonly TextWriter _output;
    private readonly Task _workspaceReady;
    private readonly Func<CancellationToken, Task<HotWorkspace.Lease>>? _acquireWorkspace;
    private readonly RootCommand _root;
    private readonly Dictionary<string, Tool> _tools;

    /// <summary>A tool and how each of its input properties maps back onto the command line.</summary>
    private sealed record Tool(string Name, JsonObject Definition, Dictionary<string, Symbol> Parameters, Command Command);

    /// <param name="output">The transport. Receives one JSON-RPC frame per line and nothing else.</param>
    /// <param name="workspaceReady">
    /// Completes once the initial workspace opens. <c>tools/call</c> awaits it;
    /// if it faults, each call reports the failure as a tool error.
    /// </param>
    /// <param name="acquireWorkspace">Refreshes and holds the workspace during each command.</param>
    internal McpServer(TextWriter output, Task workspaceReady,
        Func<CancellationToken, Task<HotWorkspace.Lease>>? acquireWorkspace = null)
    {
        _output = output;
        _workspaceReady = workspaceReady;
        _acquireWorkspace = acquireWorkspace;
        _root = BuildRoot(out _tools);
    }

    /// <summary>Reads frames until <paramref name="input"/> ends, answering each request in turn.</summary>
    internal async Task RunAsync(TextReader input, CancellationToken ct)
    {
        while (await input.ReadLineAsync(ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            var response = await HandleAsync(line, ct);
            if (response is null) continue;

            await _output.WriteLineAsync(response.ToJsonString(FrameOptions));
            await _output.FlushAsync(ct);
        }
    }

    /// <summary>The response to one frame, or null when it must not be answered (a notification).</summary>
    private async Task<JsonObject?> HandleAsync(string line, CancellationToken ct)
    {
        JsonNode? message;
        try
        {
            message = JsonNode.Parse(line);
        }
        catch (JsonException ex)
        {
            return Error(null, ParseError, $"Parse error: {ex.Message}");
        }

        if (message is not JsonObject request
            || request["method"] is not JsonValue methodValue
            || methodValue.GetValueKind() != JsonValueKind.String)
        {
            // A response to a request this server never sends: nothing to answer.
            if (message is JsonObject reply && (reply.ContainsKey("result") || reply.ContainsKey("error")))
                return null;
            return Error((message as JsonObject)?["id"]?.DeepClone(), InvalidRequest, "Invalid Request: expected a JSON-RPC 2.0 request object.");
        }

        // Notifications (`notifications/initialized`, `notifications/cancelled`, …) carry no id and
        // get no response.
        if (!request.ContainsKey("id"))
            return null;

        var id = request["id"]?.DeepClone();
        var method = methodValue.GetValue<string>();
        var parameters = request["params"] as JsonObject;
        try
        {
            return method switch
            {
                "initialize" => Result(id, Initialize(parameters)),
                "ping" => Result(id, new JsonObject()),
                "tools/list" => Result(id, new JsonObject
                {
                    ["tools"] = new JsonArray(_tools.Values.Select(t => (JsonNode)t.Definition.DeepClone()).ToArray())
                }),
                "tools/call" => await CallToolAsync(id, parameters, ct),
                _ => Error(id, MethodNotFound, $"Method not found: {method}")
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Console.Error.WriteLine($"{method} failed: {ex}");
            return Error(id, InternalError, ex.Message);
        }
    }

    private static JsonObject Initialize(JsonObject? parameters)
    {
        var requested = parameters?["protocolVersion"] is JsonValue v && v.GetValueKind() == JsonValueKind.String
            ? v.GetValue<string>()
            : null;
        var version = requested is not null && SupportedProtocolVersions.Contains(requested) ? requested : FallbackProtocolVersion;

        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
            ["serverInfo"] = new JsonObject { ["name"] = "reforge", ["version"] = ServerVersion() }
        };
    }

    private static string ServerVersion()
    {
        var version = typeof(McpServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var metadata = version.IndexOf('+');
        return metadata < 0 ? version : version[..metadata];
    }

    private async Task<JsonObject> CallToolAsync(JsonNode? id, JsonObject? parameters, CancellationToken ct)
    {
        if (parameters?["name"] is not JsonValue nameValue || nameValue.GetValueKind() != JsonValueKind.String)
            return Error(id, InvalidParams, "tools/call needs a string 'name'.");

        var name = nameValue.GetValue<string>();
        if (!_tools.TryGetValue(name, out var tool))
            return Error(id, InvalidParams, $"Unknown tool: {name}. Call tools/list for the available tools.");

        var arguments = parameters["arguments"];
        if (arguments is not null and not JsonObject)
            return Error(id, InvalidParams, "'arguments' must be an object.");

        var (args, problem) = ToArgs(tool, arguments as JsonObject);
        if (problem is not null)
            return Error(id, InvalidParams, problem);

        try
        {
            await _workspaceReady;
        }
        catch (Exception ex)
        {
            return Result(id, ToolResult(isError: true, $"Workspace failed to load: {ex.Message}"));
        }

        HotWorkspace.Lease? lease;
        try
        {
            lease = _acquireWorkspace is null ? null : await _acquireWorkspace(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return Result(id, ToolResult(isError: true, ex.Message));
        }

        using (lease)
        using (lease is null ? null : WorkspaceHelper.UseSnapshot(lease.Snapshot))
            return Result(id, await InvokeAsync(args, ct));
    }

    /// <summary>
    /// The command line a tool call stands for: the command, its positional arguments in declared
    /// order, then each supplied option as <c>--name value</c>. Null values are treated as omitted.
    /// </summary>
    private static (string[] Args, string? Problem) ToArgs(Tool tool, JsonObject? arguments)
    {
        var supplied = new Dictionary<Symbol, List<string>>();
        foreach (var (key, node) in arguments ?? new JsonObject())
        {
            if (!tool.Parameters.TryGetValue(key, out var symbol))
                return ([], $"Unknown argument '{key}' for {tool.Name}. Expected one of: {string.Join(", ", tool.Parameters.Keys)}.");
            if (node is null) continue;

            var values = new List<string>();
            IEnumerable<JsonNode?> items = node is JsonArray array ? array : new[] { node };
            foreach (var item in items)
            {
                if (item is not JsonValue value)
                    return ([], $"Argument '{key}' must be a string, number, boolean, or an array of them.");
                values.Add(value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString());
            }
            supplied[symbol] = values;
        }

        var args = new List<string> { tool.Command.Name };
        foreach (var argument in tool.Command.Arguments)
            if (supplied.TryGetValue(argument, out var values))
                args.AddRange(values);

        foreach (var (symbol, values) in supplied)
        {
            if (symbol is not Option option) continue;
            foreach (var value in values)
            {
                args.Add(option.Name);
                args.Add(value);
            }
        }

        return (args.ToArray(), null);
    }

    /// <summary>
    /// Runs one command line against the hot solution with both console streams captured. Parse
    /// errors are answered without invoking, so a bad call returns the error and not the help text.
    /// </summary>
    private async Task<JsonObject> InvokeAsync(string[] args, CancellationToken ct)
    {
        var parseResult = _root.Parse(args, ParserConfig);
        if (parseResult.Errors.Count > 0)
            return ToolResult(isError: true, string.Join(Environment.NewLine, parseResult.Errors.Select(e => e.Message)));

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        Console.SetOut(stdout);
        Console.SetError(stderr);
        int exitCode;
        try
        {
            exitCode = await parseResult.InvokeAsync(
                new InvocationConfiguration { Output = stdout, Error = stderr, ProcessTerminationTimeout = null }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            stderr.WriteLine($"error: {ex.Message}");
            exitCode = 1;
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
        }

        var content = new JsonArray();
        if (stdout.GetStringBuilder().Length > 0) content.Add(TextContent(stdout.ToString()));
        if (stderr.GetStringBuilder().Length > 0) content.Add(TextContent(stderr.ToString()));
        if (content.Count == 0) content.Add(TextContent(exitCode == 0 ? "" : $"exit code {exitCode}"));
        return new JsonObject { ["content"] = content, ["isError"] = exitCode != 0 };
    }

    private static JsonObject ToolResult(bool isError, string text) =>
        new() { ["content"] = new JsonArray(TextContent(text)), ["isError"] = isError };

    private static JsonObject TextContent(string text) => new() { ["type"] = "text", ["text"] = text };

    private static JsonObject Result(JsonNode? id, JsonObject result) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    private static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    // ---------------- Tool definitions, derived from the commands ----------------

    /// <summary>
    /// The root every tool call parses against, holding the relay-eligible commands. The root's own
    /// <c>--solution</c> is not offered to tools — this server owns the solution — and
    /// <c>--format</c> defaults to JSON here, since an MCP client is a program.
    /// </summary>
    private static RootCommand BuildRoot(out Dictionary<string, Tool> tools)
    {
        var solution = new Option<string?>("--solution") { Recursive = true };
        var format = new Option<OutputFormat>("--format")
        {
            Description = "Output format",
            DefaultValueFactory = _ => OutputFormat.Json,
            Recursive = true
        };
        var limit = new Option<int?>("--limit") { Description = "Maximum number of results to return" };

        var root = new RootCommand("reforge") { solution, format };
        tools = new Dictionary<string, Tool>(StringComparer.Ordinal);
        foreach (var command in CommandRegistry.CreateAll(new CommandOptions(solution, format, limit), relayEligibleOnly: true))
        {
            root.Add(command);
            var tool = BuildTool(command, [format]);
            tools.Add(tool.Name, tool);
        }
        return root;
    }

    internal static string ToolName(string commandName) => ToolPrefix + commandName.Replace('-', '_');

    private static Tool BuildTool(Command command, Option[] rootOptions)
    {
        var parameters = new Dictionary<string, Symbol>(StringComparer.Ordinal);
        var properties = new JsonObject();
        var required = new JsonArray();

        void Add(string name, Symbol symbol, Type valueType, bool isRequired, object? defaultValue)
        {
            // Throws on a name an argument and an option share, which a test over every tool catches.
            parameters.Add(name, symbol);
            var schema = Schema(valueType);
            if (!string.IsNullOrWhiteSpace(symbol.Description)) schema["description"] = symbol.Description;
            if (DefaultNode(defaultValue) is { } node) schema["default"] = node;
            properties[name] = schema;
            if (isRequired) required.Add(name);
        }

        foreach (var argument in command.Arguments.Where(a => !a.Hidden))
            Add(argument.Name, argument, argument.ValueType,
                argument.Arity.MinimumNumberOfValues > 0 && !argument.HasDefaultValue,
                argument.HasDefaultValue ? argument.GetDefaultValue() : null);

        foreach (var option in command.Options.Concat(rootOptions).Where(o => !o.Hidden))
            Add(option.Name.TrimStart('-').Replace('-', '_'), option, option.ValueType, option.Required,
                option.HasDefaultValue ? option.GetDefaultValue() : null);

        var inputSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["additionalProperties"] = false
        };
        if (required.Count > 0) inputSchema["required"] = required;

        var name = ToolName(command.Name);
        var definition = new JsonObject
        {
            ["name"] = name,
            ["description"] = command.Description,
            ["inputSchema"] = inputSchema
        };
        return new Tool(name, definition, parameters, command);
    }

    private static JsonObject Schema(Type valueType)
    {
        var type = Nullable.GetUnderlyingType(valueType) ?? valueType;
        if (type == typeof(bool)) return new JsonObject { ["type"] = "boolean" };
        if (type == typeof(int) || type == typeof(long)) return new JsonObject { ["type"] = "integer" };
        if (type.IsEnum)
            return new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray(Enum.GetNames(type).Select(n => (JsonNode)n.ToLowerInvariant()).ToArray())
            };
        if (type != typeof(string) && typeof(IEnumerable<string>).IsAssignableFrom(type))
            return new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } };
        return new JsonObject { ["type"] = "string" };
    }

    private static JsonNode? DefaultNode(object? value) => value switch
    {
        bool b => b,
        int i => i,
        long l => l,
        string s => s,
        Enum e => e.ToString().ToLowerInvariant(),
        _ => null
    };
}
