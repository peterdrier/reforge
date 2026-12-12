using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reforge;

internal static class TransformBindings
{
    /// <summary>Pairs existing documents in affected projects, including their downstream compilations.</summary>
    internal static IEnumerable<(Document Before, Document After)> AffectedDocuments(Solution before, Solution after)
    {
        var graph = before.GetProjectDependencyGraph();
        var projects = after.GetChanges(before).GetProjectChanges().Select(c => c.ProjectId).ToArray();
        foreach (var id in projects.Concat(projects.SelectMany(id => graph.GetProjectsThatTransitivelyDependOnThisProject(id))).Distinct())
            foreach (var document in before.GetProject(id)!.Documents)
                if (after.GetDocument(document.Id) is { } updated)
                    yield return (document, updated);
    }

    private static readonly SymbolDisplayFormat BoundSymbolFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .WithMemberOptions(SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeParameters)
        .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeModifiers);

    /// <summary>A binding key that survives recompilation and distinguishes overloads and constructed methods.</summary>
    internal static string Key(ISymbol symbol)
    {
        var definition = symbol is IMethodSymbol { ReducedFrom: { } reduced } ? reduced : symbol;
        return $"{definition.ContainingAssembly?.Identity}|{definition.OriginalDefinition.GetDocumentationCommentId()}|" +
            symbol.ToDisplayString(BoundSymbolFormat);
    }

    /// <summary>Identifies a source constructor even if the transform changed its parameter types.</summary>
    internal static string? ConstructorDeclarationKey(ISymbol symbol)
    {
        if (symbol is not IMethodSymbol { MethodKind: MethodKind.Constructor } method ||
            method.DeclaringSyntaxReferences is not [{ } reference])
            return null;

        var declaration = reference.GetSyntax().FirstAncestorOrSelf<ConstructorDeclarationSyntax>();
        var slot = declaration?.Parent is TypeDeclarationSyntax type ? type.Members.IndexOf(declaration) : -1;
        return $"{Key(method.ContainingType)}|{reference.SyntaxTree.FilePath}|{slot}";
    }

    internal static string Where(Document document, SyntaxNode node) =>
        $"{document.Name}:{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";
}
