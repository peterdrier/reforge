using System.CommandLine;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Rename;

namespace Reforge.Commands;

/// <summary>
/// <c>rename</c> — renames a symbol at its declarations and every reference, solution-wide, through
/// Roslyn's <see cref="Renamer"/>: interface dispatch, overrides, <c>nameof()</c> and attribute
/// arguments included. Strings, comments and file names are left alone.
/// </summary>
public static class RenameCommand
{
    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption)
    {
        var symbolArg = new Argument<string>("symbol") { Description = "The symbol to rename" };
        var newNameArg = new Argument<string>("new-name") { Description = "The new name, a C# identifier" };
        var applyOption = TransformRunner.ApplyOption();
        var command = new Command("rename",
            "Rename a symbol and every reference to it, solution-wide. Prints the diff; --apply writes it once it compiles.")
        {
            symbolArg, newNameArg, applyOption
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var format = parseResult.GetValue(formatOption);
            var query = parseResult.GetValue(symbolArg)!;
            var newName = parseResult.GetValue(newNameArg)!;
            if (InvalidName(newName) is { } why)
                return TransformRunner.Refuse("rename", why, format);

            return await TransformRunner.RunAsync("rename", parseResult.GetValue(solutionOption), $"{query} {newName}",
                format, parseResult.GetValue(applyOption), (solution, token) => PlanAsync(solution, query, newName, token), ct);
        });

        return command;
    }

    /// <summary>Why <paramref name="name"/> cannot name a C# symbol, or null if it can.</summary>
    internal static string? InvalidName(string name)
    {
        if (!SyntaxFacts.IsValidIdentifier(name))
            return $"'{name}' is not a valid C# identifier.";
        if (SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None)
            return $"'{name}' is a C# keyword.";
        return null;
    }

    internal static async Task<TransformResult> PlanAsync(Solution solution, string query, string newName, CancellationToken ct)
    {
        if (InvalidName(newName) is { } why)
            return new TransformRefusal(why);

        return await TransformRunner.ResolveThenAsync(solution, query, async symbol =>
        {
            if (!symbol.Locations.Any(l => l.IsInSource))
                return new TransformRefusal($"'{symbol.ToDisplayString()}' is declared outside this solution.");
            if (symbol.Name == newName)
                return new TransformRefusal($"'{symbol.ToDisplayString()}' is already named '{newName}'.");
            if (TransformRunner.RazorViewBlocker(solution, symbol) is { } viewBlocker)
                return new TransformRefusal(viewBlocker);
            if (symbol is IMethodSymbol { MethodKind: MethodKind.Ordinary } or IPropertySymbol
                && symbol.DeclaredAccessibility != Accessibility.Private
                && await TransformRunner.DynamicCallBlockerAsync(solution, [symbol], $"rename '{symbol.ToDisplayString()}'", ct) is { } dynamicBlocker)
                return new TransformRefusal(dynamicBlocker);

            var options = new SymbolRenameOptions(RenameOverloads: false, RenameInStrings: false, RenameInComments: false, RenameFile: false);
            return new TransformPlan(await Renamer.RenameSymbolAsync(solution, symbol, options, newName, ct));
        });
    }
}
