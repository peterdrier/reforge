using System.Text.Json;
using Microsoft.CodeAnalysis;

namespace Reforge.Tests;

[Collection("SampleSolution")]
public class SymbolCommandRunnerTests
{
    private const string UserService = "SampleSolution.Services.UserService";

    private readonly SampleSolutionFixture _fixture;

    public SymbolCommandRunnerTests(SampleSolutionFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Resolve_UniqueName_ReturnsSymbol()
    {
        var resolution = await SymbolResolution.ResolveOrExplainAsync(_fixture.Solution, UserService);

        var found = Assert.IsType<SymbolResolution.Found>(resolution);
        Assert.Equal(UserService, found.Symbol.ToDisplayString());
    }

    [Fact]
    public async Task Resolve_UnknownNameResemblingTypes_ExplainsWithSuggestions()
    {
        var resolution = await SymbolResolution.ResolveOrExplainAsync(_fixture.Solution, "UserServ");

        var notFound = Assert.IsType<SymbolResolution.NotFound>(resolution);
        Assert.Contains(UserService, notFound.Suggestions);
        Assert.Equal(
            $"Symbol 'UserServ' not found. Did you mean: {string.Join(", ", notFound.Suggestions)}",
            notFound.Message);
    }

    [Fact]
    public async Task Resolve_UnknownName_ExplainsWithoutSuggestions()
    {
        var resolution = await SymbolResolution.ResolveOrExplainAsync(_fixture.Solution, "Zzzz");

        var notFound = Assert.IsType<SymbolResolution.NotFound>(resolution);
        Assert.Empty(notFound.Suggestions);
        Assert.Equal("Symbol 'Zzzz' not found.", notFound.Message);
    }

    [Fact]
    public async Task Resolve_SeveralMatches_ListsCandidates()
    {
        var resolution = await SymbolResolution.ResolveOrExplainAsync(_fixture.Solution, "GetUserAsync");

        var ambiguous = Assert.IsType<SymbolResolution.Ambiguous>(resolution);
        Assert.True(ambiguous.Candidates.Count > 1);
        Assert.Equal(
            $"Ambiguous symbol 'GetUserAsync'. Candidates: {string.Join(", ", ambiguous.Candidates.Select(c => c.ToDisplayString()))}",
            ambiguous.Message);
    }

    [Fact]
    public async Task Resolve_PreferMatchingExactlyOneCandidate_ReturnsIt()
    {
        var resolution = await SymbolResolution.ResolveOrExplainAsync(
            _fixture.Solution, "GetUserAsync",
            s => s.ContainingType.ToDisplayString() == UserService);

        var found = Assert.IsType<SymbolResolution.Found>(resolution);
        Assert.Equal(UserService, found.Symbol.ContainingType.ToDisplayString());
    }

    [Fact]
    public async Task Resolve_PreferNotMatchingExactlyOne_StaysAmbiguousWithEveryCandidate()
    {
        var all = Assert.IsType<SymbolResolution.Ambiguous>(
            await SymbolResolution.ResolveOrExplainAsync(_fixture.Solution, "GetUserAsync"));

        var none = Assert.IsType<SymbolResolution.Ambiguous>(
            await SymbolResolution.ResolveOrExplainAsync(_fixture.Solution, "GetUserAsync", _ => false));
        var several = Assert.IsType<SymbolResolution.Ambiguous>(
            await SymbolResolution.ResolveOrExplainAsync(_fixture.Solution, "GetUserAsync", _ => true));

        Assert.Equal(all.Candidates.Count, none.Candidates.Count);
        Assert.Equal(all.Candidates.Count, several.Candidates.Count);
    }

    [Fact]
    public async Task Run_NotFound_WritesMessageAndSkipsBody()
    {
        var (output, calls) = await RunAsync("Zzzz", OutputFormat.Compact);

        Assert.Equal("Symbol 'Zzzz' not found." + Environment.NewLine, output);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Run_Ambiguous_WritesCommandAndMessageAsJson()
    {
        var (output, calls) = await RunAsync("GetUserAsync", OutputFormat.Json);

        using var json = JsonDocument.Parse(output);
        Assert.Equal("probe", json.RootElement.GetProperty("command").GetString());
        Assert.Equal("ambiguous", json.RootElement.GetProperty("status").GetString());
        Assert.All(json.RootElement.GetProperty("candidates").EnumerateArray(), c =>
        {
            Assert.False(string.IsNullOrEmpty(c.GetProperty("project").GetString()));
            Assert.True(c.GetProperty("line").GetInt32() > 0);
        });
        Assert.StartsWith("Ambiguous symbol 'GetUserAsync'. Candidates: ",
            json.RootElement.GetProperty("message").GetString());
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Run_Found_InvokesBodyOnceWithSymbolAndSolutionDirectory()
    {
        ISymbol? seen = null;
        string? seenDir = null;

        var (output, calls) = await RunAsync(UserService, OutputFormat.Compact, (symbol, dir) =>
        {
            seen = symbol;
            seenDir = dir;
        });

        Assert.Equal(1, calls);
        Assert.Equal(UserService, seen!.ToDisplayString());
        Assert.Equal(LocationHelper.GetSolutionDirectory(_fixture.Solution), seenDir);
        Assert.Empty(output);
    }

    private async Task<(string Output, int Calls)> RunAsync(
        string query, OutputFormat format, Action<ISymbol, string>? body = null)
    {
        var calls = 0;
        var original = Console.Out;
        using var writer = new StringWriter();
        WorkspaceHelper.HotSolution = _fixture.Solution;
        Console.SetOut(writer);
        try
        {
            var exit = await SymbolCommandRunner.RunAsync("probe", null, query, format, (_, symbol, dir) =>
            {
                calls++;
                body?.Invoke(symbol, dir);
                return Task.FromResult(0);
            });
            Assert.Equal(calls == 0 ? 1 : 0, exit);
        }
        finally
        {
            Console.SetOut(original);
            WorkspaceHelper.HotSolution = null;
        }

        return (writer.ToString(), calls);
    }
}
