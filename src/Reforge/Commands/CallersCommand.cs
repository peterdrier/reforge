using System.CommandLine;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;

namespace Reforge.Commands;

public static class CallersCommand
{
    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption, Option<int?> limitOption)
    {
        var methodArg = new Argument<string>("method") { Description = "The method to find callers of" };
        var command = new Command("callers", "Find all callers of a method") { methodArg };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var format = parseResult.GetValue(formatOption);
            var symbolQuery = parseResult.GetValue(methodArg)!;
            var limit = parseResult.GetValue(limitOption);

            return await SymbolCommandRunner.RunAsync("callers", parseResult.GetValue(solutionOption), symbolQuery, format,
                async (solution, symbol, solutionDir) =>
                {
                    if (symbol is not IMethodSymbol methodSymbol)
                    {
                        OutputFormatter.WriteMessage("callers",
                            $"Symbol '{symbolQuery}' is not a method (it is a {symbol.Kind}).", format);
                        return 0;
                    }

                    var callers = await SymbolFinder.FindCallersAsync(methodSymbol, solution, cancellationToken);
                    var callerLocations = callers
                        .SelectMany(c => c.Locations.Select(loc => (c.CallingSymbol, Location: loc)))
                        .ToList();

                    int? totalBeforeLimit = null;
                    if (limit.HasValue && callerLocations.Count > limit.Value)
                    {
                        totalBeforeLimit = callerLocations.Count;
                        callerLocations = callerLocations.Take(limit.Value).ToList();
                    }

                    OutputFormatter.WriteResults(
                        "callers",
                        methodSymbol.ToDisplayString(),
                        callerLocations,
                        format,
                        entry => LocationHelper.ToResultEntry(entry.Location, entry.CallingSymbol, solutionDir),
                        totalBeforeLimit);

                    return totalBeforeLimit ?? callerLocations.Count;
                });
        });

        return command;
    }
}
