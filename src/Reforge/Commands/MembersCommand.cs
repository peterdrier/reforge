using System.CommandLine;
using Microsoft.CodeAnalysis;

namespace Reforge.Commands;

public static class MembersCommand
{
    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption, Option<int?> limitOption)
    {
        var typeArg = new Argument<string>("type") { Description = "The type to list members of" };
        var command = new Command("members", "List members of a type with types, visibility, and modifiers") { typeArg };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var format = parseResult.GetValue(formatOption);
            var symbolQuery = parseResult.GetValue(typeArg)!;
            var limit = parseResult.GetValue(limitOption);

            return await SymbolCommandRunner.RunAsync("members", parseResult.GetValue(solutionOption), symbolQuery, format,
                (_, symbol, solutionDir) =>
                {
                    if (symbol is not INamedTypeSymbol typeSymbol)
                    {
                        OutputFormatter.WriteMessage("members",
                            $"Symbol '{symbolQuery}' is not a type (it is a {symbol.Kind}).", format);
                        return Task.FromResult(0);
                    }

                    var members = typeSymbol.GetMembers()
                        .Where(m => !m.IsImplicitlyDeclared
                                 && !(m is IMethodSymbol ms && ms.AssociatedSymbol is not null))
                        .Where(m => m.Locations.Length > 0 && m.Locations[0].IsInSource)
                        .ToList();

                    int? totalBeforeLimit = null;
                    if (limit.HasValue && members.Count > limit.Value)
                    {
                        totalBeforeLimit = members.Count;
                        members = members.Take(limit.Value).ToList();
                    }

                    OutputFormatter.WriteResults(
                        "members",
                        typeSymbol.ToDisplayString(),
                        members,
                        format,
                        member =>
                        {
                            var location = member.Locations[0];
                            var lineSpan = location.GetLineSpan();
                            var filePath = LocationHelper.NormalizePath(lineSpan.Path, solutionDir);
                            var line = lineSpan.StartLinePosition.Line + 1;
                            var column = lineSpan.StartLinePosition.Character + 1;
                            var signature = FormatMemberSignature(member);

                            return new ResultEntry(filePath, line, column, signature, typeSymbol.Name);
                        },
                        totalBeforeLimit);

                    return Task.FromResult(totalBeforeLimit ?? members.Count);
                },
                prefer: s => s is INamedTypeSymbol);
        });

        return command;
    }

    private static string FormatMemberSignature(ISymbol member)
    {
        var accessibility = member.DeclaredAccessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Private => "private",
            Accessibility.Protected => "protected",
            Accessibility.Internal => "internal",
            Accessibility.ProtectedOrInternal => "protected internal",
            Accessibility.ProtectedAndInternal => "private protected",
            _ => ""
        };

        var modifiers = new List<string>();
        if (!string.IsNullOrEmpty(accessibility))
            modifiers.Add(accessibility);
        if (member.IsStatic)
            modifiers.Add("static");
        if (member.IsAbstract)
            modifiers.Add("abstract");
        if (member.IsVirtual)
            modifiers.Add("virtual");
        if (member.IsOverride)
            modifiers.Add("override");
        if (member.IsSealed && member.IsOverride) // sealed only meaningful with override
            modifiers.Insert(modifiers.IndexOf("override"), "sealed");

        var display = member.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

        // If the display already starts with the accessibility, use it as-is
        if (!string.IsNullOrEmpty(accessibility) && display.StartsWith(accessibility))
            return display;

        // Prepend modifiers to the minimally qualified display
        var prefix = string.Join(" ", modifiers);
        return string.IsNullOrEmpty(prefix) ? display : $"{prefix} {display}";
    }
}
