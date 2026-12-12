using System.CommandLine;
using Microsoft.CodeAnalysis;

namespace Reforge.Commands;

public static class DbSetUsageCommand
{
    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption, Option<int?> limitOption)
    {
        var symbolArg = new Argument<string>("class") { Description = "The class to analyze for DbSet accesses" };
        var command = new Command("dbset-usage", "Find which DbSet properties a service accesses through its DbContext field") { symbolArg };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var format = parseResult.GetValue(formatOption);
            var symbolQuery = parseResult.GetValue(symbolArg)!;
            var limit = parseResult.GetValue(limitOption);

            return await SymbolCommandRunner.RunAsync("dbset-usage", parseResult.GetValue(solutionOption), symbolQuery, format,
                async (solution, symbol, solutionDir) =>
                {
                    if (symbol is not INamedTypeSymbol typeSymbol)
                    {
                        OutputFormatter.WriteMessage("dbset-usage",
                            $"'{symbolQuery}' is not a type (it is a {symbol.Kind}).", format);
                        return 0;
                    }

                    var accesses = await DbContextAnalyzer.FindDbSetAccessesAsync(typeSymbol, solution, cancellationToken);

                    var entries = accesses.Select(a =>
                    {
                        var lineSpan = a.Location.GetLineSpan();
                        var filePath = LocationHelper.NormalizePath(lineSpan.Path, solutionDir);
                        var line = lineSpan.StartLinePosition.Line + 1;
                        var column = lineSpan.StartLinePosition.Character + 1;
                        return new ResultEntry(filePath, line, column, a.SourceLine, typeSymbol.Name);
                    }).ToList();

                    int? totalBeforeLimit = null;
                    if (limit.HasValue && entries.Count > limit.Value)
                    {
                        totalBeforeLimit = entries.Count;
                        entries = entries.Take(limit.Value).ToList();
                    }

                    OutputFormatter.WriteResults(
                        "dbset-usage",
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
