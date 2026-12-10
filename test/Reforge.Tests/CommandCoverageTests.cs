using System.CommandLine;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Reforge.Tests;

/// <summary>
/// Compact output, JSON output and exit code of the commands that had no test of their own, run
/// through the registry as the CLI runs them.
/// </summary>
[Collection("SampleSolution")]
public class CommandCoverageTests
{
    private readonly SampleSolutionFixture _fixture;

    public CommandCoverageTests(SampleSolutionFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Usages_ReportsEachUseWithItsKind()
    {
        var compact = await CompactAsync("usages", "IUserService");
        Assert.Contains("usages of SampleSolution.Core.Interfaces.IUserService", compact, StringComparison.Ordinal);

        using var json = await JsonAsync("usages", "IUserService");
        var contexts = Contexts(json);
        Assert.Contains(contexts, c => c.StartsWith("[field]", StringComparison.Ordinal));
        Assert.Contains(contexts, c => c.StartsWith("[parameter]", StringComparison.Ordinal));
        Assert.Contains(contexts, c => c.StartsWith("[base type]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DbSetUsage_ReportsTheTablesAClassTouches()
    {
        var compact = await CompactAsync("dbset-usage", "UserService");
        Assert.Contains("dbset-usage of SampleSolution.Services.UserService", compact, StringComparison.Ordinal);

        using var json = await JsonAsync("dbset-usage", "UserService");
        var contexts = Contexts(json);
        Assert.Contains(contexts, c => c.Contains("_dbContext.Users", StringComparison.Ordinal));
        Assert.Contains(contexts, c => c.Contains("_dbContext.AuditLogs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OwnershipViolations_ReportsAccessFromOutsideTheOwner()
    {
        string[] args = ["ownership-violations", "--owner", "AuditLogService", "--tables", "Users"];

        var compact = await CompactAsync(args);
        Assert.Contains("ownership-violations of AuditLogService owning Users", compact, StringComparison.Ordinal);

        using var json = await JsonAsync(args);
        var owners = json.RootElement.GetProperty("results").EnumerateArray()
            .Select(r => r.GetProperty("containingSymbol").GetString()).ToHashSet();
        Assert.Contains("UserService", owners);
        Assert.DoesNotContain("AuditLogService", owners);
    }

    [Fact]
    public async Task ServiceMap_ListsEachDbContextConsumerWithItsTables()
    {
        var compact = await CompactAsync("service-map");
        Assert.Contains("services in service-map", compact, StringComparison.Ordinal);
        Assert.Contains("tables: ", compact, StringComparison.Ordinal);

        using var json = await JsonAsync("service-map");
        var services = json.RootElement.GetProperty("services").EnumerateArray().ToList();
        Assert.Equal(services.Count, json.RootElement.GetProperty("total").GetInt32());
        var userService = Assert.Single(services, s => s.GetProperty("name").GetString() == "UserService");
        Assert.Contains("Users", userService.GetProperty("tables").EnumerateArray().Select(t => t.GetString()));
    }

    [Fact]
    public async Task AuditAuth_ReportsUnprotectedActions()
    {
        var compact = await CompactAsync("audit-auth");
        Assert.Contains("audit-auth of issues", compact, StringComparison.Ordinal);

        using var json = await JsonAsync("audit-auth");
        var contexts = Contexts(json);
        Assert.Contains(contexts, c => c.Contains("UnsafePost", StringComparison.Ordinal) && c.EndsWith("missing [Authorize]", StringComparison.Ordinal));
        // Two findings on one method share a position and are both kept.
        Assert.Contains(contexts, c => c.Contains("UnsafePost", StringComparison.Ordinal) && c.EndsWith("missing [ValidateAntiForgeryToken]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AuditCache_ReportsSavesWithoutEviction()
    {
        var compact = await CompactAsync("audit-cache");
        Assert.Contains("audit-cache of issues", compact, StringComparison.Ordinal);

        using var json = await JsonAsync("audit-cache");
        Assert.Contains(Contexts(json), c => c.StartsWith("UpdateUserNameAsync ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AuditImmutable_ReportsMutationsOfProtectedTypes()
    {
        var compact = await CompactAsync("audit-immutable", "--types", "User");
        Assert.Contains("audit-immutable of User", compact, StringComparison.Ordinal);

        using var json = await JsonAsync("audit-immutable", "--types", "User");
        Assert.Contains(Contexts(json), c => c.Contains("user.Name = name;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AuditEf_ReportsEachPattern()
    {
        var compact = await CompactAsync("audit-ef");
        Assert.Contains("audit-ef of EF Core patterns", compact, StringComparison.Ordinal);

        using var json = await JsonAsync("audit-ef");
        var contexts = Contexts(json);
        Assert.Contains(contexts, c => c.Contains("HasDefaultValue(false) uses CLR default", StringComparison.Ordinal));
        Assert.Contains(contexts, c => c.Contains("HasConversion<string>() --", StringComparison.Ordinal));
        Assert.Contains(contexts, c => c.Contains("string interpolation in LINQ predicate", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cycles_ReportsTheSampleSolution()
    {
        var compact = await CompactAsync("cycles");
        Assert.Contains("reforge cycles", compact, StringComparison.Ordinal);

        using var json = await JsonAsync("cycles");
        Assert.Equal("cycles", json.RootElement.GetProperty("command").GetString());
        Assert.True(json.RootElement.GetProperty("totalFiles").GetInt32() > 0);
        Assert.Equal(json.RootElement.GetProperty("cycleCount").GetInt32(), json.RootElement.GetProperty("sccs").GetArrayLength());
    }

    [Fact]
    public async Task Cycles_DetectsTwoFilesThatDependOnEachOther()
    {
        using var workspace = new AdhocWorkspace();
        var root = Path.Combine(Path.GetTempPath(), "reforge-cycle");
        var project = ProjectId.CreateNewId();
        var documents = new[]
        {
            ("A.cs", "public class A { public B? Other; }"),
            ("B.cs", "public class B { public A? Other; }"),
            ("C.cs", "public class C { public A? Uses; }")
        }.Select(f => DocumentInfo.Create(DocumentId.CreateNewId(project), f.Item1,
            filePath: Path.Combine(root, f.Item1),
            loader: TextLoader.From(TextAndVersion.Create(SourceText.From(f.Item2), VersionStamp.Create()))));
        var solution = workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
            filePath: Path.Combine(root, "Cycle.slnx"),
            projects:
            [
                ProjectInfo.Create(project, VersionStamp.Create(), "Lib", "Lib", LanguageNames.CSharp,
                    compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                    documents: documents,
                    metadataReferences: [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)])
            ]));

        var compact = await RunAsync(solution, "cycles");
        Assert.Contains("1 non-trivial SCCs in 3 files", compact, StringComparison.Ordinal);

        using var json = JsonDocument.Parse(await RunAsync(solution, "cycles", "--format", "json"));
        var scc = Assert.Single(json.RootElement.GetProperty("sccs").EnumerateArray());
        Assert.Equal(["A.cs", "B.cs"], scc.GetProperty("files").EnumerateArray().Select(f => f.GetString()!).Order(StringComparer.Ordinal));
    }

    private Task<string> CompactAsync(params string[] args) => RunAsync(_fixture.Solution, args);

    private async Task<JsonDocument> JsonAsync(params string[] args)
    {
        var json = JsonDocument.Parse(await RunAsync(_fixture.Solution, [.. args, "--format", "json"]));
        Assert.Equal(args[0], json.RootElement.GetProperty("command").GetString());
        return json;
    }

    private static List<string> Contexts(JsonDocument json) =>
        json.RootElement.GetProperty("results").EnumerateArray()
            .Select(r => r.GetProperty("context").GetString()!).ToList();

    /// <summary>Runs one command against <paramref name="solution"/>, requiring exit code 0.</summary>
    private static async Task<string> RunAsync(Solution solution, params string[] args)
    {
        var options = new CommandOptions(
            new Option<string?>("--solution") { Recursive = true },
            new Option<OutputFormat>("--format") { DefaultValueFactory = _ => OutputFormat.Compact, Recursive = true },
            new Option<int?>("--limit"));
        var root = new RootCommand { options.Solution, options.Format };
        root.Add(CommandRegistry.Create(args[0], options));

        var output = new StringWriter();
        var originalOut = Console.Out;
        Console.SetOut(output);
        WorkspaceHelper.HotSolution = solution;
        try
        {
            var parse = root.Parse(args);
            Assert.Empty(parse.Errors);
            Assert.Equal(0, await parse.InvokeAsync());
        }
        finally
        {
            WorkspaceHelper.HotSolution = null;
            Console.SetOut(originalOut);
        }
        return output.ToString();
    }
}
