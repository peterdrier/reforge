using System.Diagnostics;
using Microsoft.CodeAnalysis;

namespace Reforge;

/// <summary>The one symbol a query names, or why there is not exactly one.</summary>
internal abstract record SymbolResolution
{
    public sealed record Found(ISymbol Symbol) : SymbolResolution;

    public abstract record Failed(string Query) : SymbolResolution
    {
        public abstract string Message { get; }
    }

    public sealed record NotFound(string Query, IReadOnlyList<string> Suggestions) : Failed(Query)
    {
        public override string Message => Suggestions.Count > 0
            ? $"Symbol '{Query}' not found. Did you mean: {string.Join(", ", Suggestions)}"
            : $"Symbol '{Query}' not found.";
    }

    public sealed record Ambiguous(string Query, IReadOnlyList<ISymbol> Candidates) : Failed(Query)
    {
        public override string Message =>
            $"Ambiguous symbol '{Query}'. Candidates: {string.Join(", ", Candidates.Select(s => s.ToDisplayString()))}";
    }

    /// <summary>Resolves a query to one symbol. Writes nothing, so any caller can report the failure.</summary>
    /// <param name="prefer">
    /// Breaks an ambiguity when exactly one candidate satisfies it, e.g. a command that only takes types.
    /// </param>
    public static async Task<SymbolResolution> ResolveOrExplainAsync(
        Solution solution, string query, Func<ISymbol, bool>? prefer = null)
    {
        var symbols = await SymbolResolver.ResolveAsync(solution, query);
        if (symbols.Count == 0)
            return new NotFound(query, await SymbolResolver.SuggestAsync(solution, query));

        if (symbols.Count == 1)
            return new Found(symbols[0]);

        var preferred = prefer is null ? [] : symbols.Where(prefer).ToList();
        return preferred.Count == 1
            ? new Found(preferred[0])
            : new Ambiguous(query, symbols);
    }
}

internal static class SymbolCommandRunner
{
    /// <summary>
    /// Runs a command that starts from one symbol: opens the solution, resolves the query and logs
    /// telemetry. A failed resolution is written under <paramref name="command"/> and the body skipped.
    /// </summary>
    /// <param name="body">
    /// Receives the solution, the symbol and the solution directory; writes the command's output and
    /// returns the result count to log.
    /// </param>
    public static async Task RunAsync(
        string command,
        string? solutionPath,
        string query,
        OutputFormat format,
        Func<Solution, ISymbol, string, Task<int>> body,
        Func<ISymbol, bool>? prefer = null)
    {
        var sw = Stopwatch.StartNew();
        var (solution, handle) = await WorkspaceHelper.OpenSolutionAsync(solutionPath);
        using (handle)
        {
            var resolution = await SymbolResolution.ResolveOrExplainAsync(solution, query, prefer);
            var loggedQuery = query;
            var count = 0;

            switch (resolution)
            {
                case SymbolResolution.Found found:
                    count = await body(solution, found.Symbol, LocationHelper.GetSolutionDirectory(solution));
                    break;
                case SymbolResolution.Failed failed:
                    OutputFormatter.WriteMessage(command, failed.Message, format);
                    if (failed is SymbolResolution.Ambiguous ambiguous)
                        loggedQuery = $"{query} (ambiguous, {ambiguous.Candidates.Count} candidates)";
                    break;
            }

            sw.Stop();
            Telemetry.Log(command, loggedQuery, count, sw.ElapsedMilliseconds);
        }
    }
}
