using System.CommandLine;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;

namespace Reforge.Commands;

public static class ReferencesCommand
{
    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption, Option<int?> limitOption)
    {
        var symbolArg = new Argument<string>("symbol") { Description = "The symbol to find references for" };
        var command = new Command("references", "Find all references to a symbol, solution-wide") { symbolArg };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var format = parseResult.GetValue(formatOption);
            var symbolQuery = parseResult.GetValue(symbolArg)!;
            var limit = parseResult.GetValue(limitOption);

            return await SymbolCommandRunner.RunAsync("references", parseResult.GetValue(solutionOption), symbolQuery, format,
                async (solution, symbol, solutionDir) =>
                {
                    var refs = await SymbolFinder.FindReferencesAsync(symbol, solution, cancellationToken);
                    var locations = refs.SelectMany(r => r.Locations).ToList();

                    int? totalBeforeLimit = null;
                    if (limit.HasValue && locations.Count > limit.Value)
                    {
                        totalBeforeLimit = locations.Count;
                        locations = locations.Take(limit.Value).ToList();
                    }

                    OutputFormatter.WriteResults(
                        "references",
                        symbol.ToDisplayString(),
                        locations,
                        format,
                        loc => LocationHelper.ToResultEntry(loc, solutionDir),
                        totalBeforeLimit);

                    return totalBeforeLimit ?? locations.Count;
                });
        });

        return command;
    }
}
