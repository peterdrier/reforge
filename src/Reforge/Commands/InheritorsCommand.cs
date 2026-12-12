using System.CommandLine;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;

namespace Reforge.Commands;

public static class InheritorsCommand
{
    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption, Option<int?> limitOption)
    {
        var symbolArg = new Argument<string>("type") { Description = "The base type or interface to find inheritors of" };
        var command = new Command("inheritors", "Find all types that derive from a base type or implement an interface") { symbolArg };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var format = parseResult.GetValue(formatOption);
            var symbolQuery = parseResult.GetValue(symbolArg)!;
            var limit = parseResult.GetValue(limitOption);

            return await SymbolCommandRunner.RunAsync("inheritors", parseResult.GetValue(solutionOption), symbolQuery, format,
                async (solution, symbol, solutionDir) =>
                {
                    if (symbol is not INamedTypeSymbol typeSymbol)
                    {
                        OutputFormatter.WriteMessage("inheritors",
                            $"'{symbolQuery}' is not a type (it is a {symbol.Kind}).", format);
                        return 0;
                    }

                    // Use the appropriate SymbolFinder API based on whether this is an interface or class
                    List<INamedTypeSymbol> derivedTypes;
                    if (typeSymbol.TypeKind == TypeKind.Interface)
                    {
                        var implementations = await SymbolFinder.FindImplementationsAsync(
                            typeSymbol, solution, cancellationToken: cancellationToken);
                        derivedTypes = implementations.OfType<INamedTypeSymbol>().ToList();
                    }
                    else
                    {
                        var derived = await SymbolFinder.FindDerivedClassesAsync(
                            typeSymbol, solution, cancellationToken: cancellationToken);
                        derivedTypes = derived.ToList();
                    }

                    // Build result entries from the declaration locations of each derived type
                    var entries = new List<ResultEntry>();
                    foreach (var derived in derivedTypes)
                    {
                        var location = derived.Locations.FirstOrDefault(l => l.IsInSource);
                        if (location is not null)
                        {
                            entries.Add(LocationHelper.ToResultEntry(location, derived, solutionDir));
                        }
                    }

                    int? totalBeforeLimit = null;
                    if (limit.HasValue && entries.Count > limit.Value)
                    {
                        totalBeforeLimit = entries.Count;
                        entries = entries.Take(limit.Value).ToList();
                    }

                    OutputFormatter.WriteResults(
                        "inheritors",
                        typeSymbol.ToDisplayString(),
                        entries,
                        format,
                        entry => entry,
                        totalBeforeLimit);

                    return totalBeforeLimit ?? entries.Count;
                });
        });

        return command;
    }
}
