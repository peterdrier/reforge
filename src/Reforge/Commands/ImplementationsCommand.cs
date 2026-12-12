using System.CommandLine;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;

namespace Reforge.Commands;

public static class ImplementationsCommand
{
    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption, Option<int?> limitOption)
    {
        var interfaceArg = new Argument<string>("interface") { Description = "The interface or abstract class to find implementations of" };
        var command = new Command("implementations", "Find all types implementing an interface or abstract class") { interfaceArg };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var format = parseResult.GetValue(formatOption);
            var symbolQuery = parseResult.GetValue(interfaceArg)!;
            var limit = parseResult.GetValue(limitOption);

            return await SymbolCommandRunner.RunAsync("implementations", parseResult.GetValue(solutionOption), symbolQuery, format,
                async (solution, symbol, solutionDir) =>
                {
                    if (symbol is not INamedTypeSymbol typeSymbol)
                    {
                        OutputFormatter.WriteMessage("implementations",
                            $"Symbol '{symbolQuery}' is not a type (it is a {symbol.Kind}).", format);
                        return 0;
                    }

                    var implementations = await SymbolResolver.FindRelatedTypesAsync(solution, typeSymbol, symbolQuery,
                        view => SymbolFinder.FindImplementationsAsync(view, solution, cancellationToken: cancellationToken));

                    // Each implementation is an ISymbol — get its primary declaration location
                    var implList = implementations
                        .Where(impl => impl.Locations.Length > 0 && impl.Locations[0].IsInSource)
                        .ToList();

                    int? totalBeforeLimit = null;
                    if (limit.HasValue && implList.Count > limit.Value)
                    {
                        totalBeforeLimit = implList.Count;
                        implList = implList.Take(limit.Value).ToList();
                    }

                    OutputFormatter.WriteResults(
                        "implementations",
                        typeSymbol.ToDisplayString(),
                        implList,
                        format,
                        impl => LocationHelper.ToResultEntry(impl.Locations[0], impl, solutionDir),
                        totalBeforeLimit);

                    return totalBeforeLimit ?? implList.Count;
                });
        });

        return command;
    }
}
