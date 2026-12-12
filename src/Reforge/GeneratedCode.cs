using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Reforge;

/// <summary>File-wide generator evidence and semantic declaration-level exclusions.</summary>
public static class GeneratedCode
{
    private static readonly ConditionalWeakTable<SyntaxTree, object> Verdicts = new();
    private static readonly ConditionalWeakTable<Compilation, ConditionalWeakTable<SyntaxTree, TextSpan[]>> Exclusions = new();

    /// <summary>
    /// File-wide evidence: a leading generator comment or a path under the build's obj directory.
    /// </summary>
    public static bool IsGenerated(SyntaxTree tree)
        => (bool)Verdicts.GetValue(tree, t => Decide(t));

    /// <summary>A symbol is generated when all its source declarations are generated.</summary>
    public static bool IsGenerated(ISymbol symbol)
    {
        var references = DeclarationReferences(symbol).ToList();
        return references.Count > 0 && references.All(r => IsGenerated(symbol, r.GetSyntax()));
    }

    internal static Location? HandwrittenLocation(ISymbol symbol)
    {
        foreach (var reference in DeclarationReferences(symbol))
        {
            var declaration = reference.GetSyntax();
            if (IsGenerated(symbol, declaration)) continue;
            return symbol.Locations.FirstOrDefault(l => l.SourceTree == reference.SyntaxTree
                && declaration.Span.Contains(l.SourceSpan)) ?? declaration.GetLocation();
        }
        return null;
    }

    private static IEnumerable<SyntaxReference> DeclarationReferences(ISymbol symbol) =>
        symbol.DeclaringSyntaxReferences
            .Concat(symbol is IMethodSymbol { PartialImplementationPart: { } impl } ? impl.DeclaringSyntaxReferences : []);

    internal static bool IsGenerated(ISymbol symbol, SyntaxNode declaration)
    {
        if (IsGenerated(declaration.SyntaxTree)) return true;
        if (HasMarker(symbol, declaration) || IsMigrationDeclaration(symbol, declaration)) return true;

        for (var owner = symbol.ContainingType; owner is not null; owner = owner.ContainingType)
            foreach (var reference in owner.DeclaringSyntaxReferences)
            {
                if (reference.SyntaxTree != declaration.SyntaxTree || !reference.Span.Contains(declaration.Span)) continue;
                var part = reference.GetSyntax();
                if (HasMarker(owner, part) || IsMigrationDeclaration(owner, part)) return true;
            }
        return false;
    }

    internal static IEnumerable<SyntaxNode> HandwrittenNodes(SyntaxNode root, Compilation compilation,
        Func<SyntaxNode, bool>? descendIntoChildren = null)
    {
        if (IsGenerated(root.SyntaxTree)) return [];
        var exclusions = ExcludedSpans(root.SyntaxTree, compilation);
        if (exclusions.Length == 0) return root.DescendantNodes(descendIntoChildren);
        if (IsExcluded(root.Span, exclusions)) return [];
        return root.DescendantNodes(n => !IsExcluded(n.Span, exclusions) && (descendIntoChildren?.Invoke(n) ?? true))
            .Where(n => !IsExcluded(n.Span, exclusions));
    }

    internal static string HandwrittenText(SyntaxTree tree, Compilation? compilation, TextSpan span, CancellationToken ct)
    {
        var text = tree.GetText(ct);
        if (compilation is null || !compilation.ContainsSyntaxTree(tree)) return text.ToString(span);
        var exclusions = ExcludedSpans(tree, compilation);
        int start = span.Start;
        StringBuilder? result = null;
        foreach (var excluded in exclusions)
        {
            if (excluded.End <= start) continue;
            if (excluded.Start >= span.End) break;
            result ??= new StringBuilder();
            if (excluded.Start > start)
                result.Append(text.ToString(TextSpan.FromBounds(start, excluded.Start)));
            // Preserve a separator when two handwritten pieces shared the same line.
            if (result.Length > 0 && !char.IsWhiteSpace(result[^1])) result.Append(' ');
            start = Math.Min(excluded.End, span.End);
        }
        if (result is null) return text.ToString(span);
        return result.Append(text.ToString(TextSpan.FromBounds(start, span.End))).ToString();
    }

    internal static bool IsHandwrittenDocument(SyntaxNode root, Compilation? compilation)
    {
        if (IsGenerated(root.SyntaxTree)) return false;
        if (compilation is null || ExcludedSpans(root.SyntaxTree, compilation).Length == 0) return true;
        return HandwrittenNodes(root, compilation).Any(node =>
            node is MemberDeclarationSyntax and not BaseNamespaceDeclarationSyntax);
    }

    private static TextSpan[] ExcludedSpans(SyntaxTree tree, Compilation compilation) =>
        Exclusions.GetValue(compilation, _ => new()).GetValue(tree, t => FindExcludedSpans(t, compilation));

    private static TextSpan[] FindExcludedSpans(SyntaxTree tree, Compilation compilation)
    {
        var root = tree.GetRoot();
        if (IsGenerated(tree)) return [root.FullSpan];
        SemanticModel? model = null;
        var result = new List<TextSpan>();
        foreach (var declaration in root.DescendantNodes().OfType<MemberDeclarationSyntax>())
        {
            if (result.Count > 0 && result[^1].Contains(declaration.Span)) continue;
            if (declaration.AttributeLists.Count == 0 && declaration is not TypeDeclarationSyntax { BaseList: not null }) continue;
            model ??= compilation.GetSemanticModel(tree);
            var declared = declaration is BaseFieldDeclarationSyntax { Declaration.Variables.Count: > 0 } field
                ? field.Declaration.Variables[0] : (SyntaxNode)declaration;
            var symbol = model.GetDeclaredSymbol(declared);
            if (symbol is not null && IsGenerated(symbol, declared))
                result.Add(declaration.FullSpan);
        }
        return result.ToArray();
    }

    private static bool IsExcluded(TextSpan span, TextSpan[] exclusions)
    {
        foreach (var exclusion in exclusions)
        {
            if (exclusion.Start > span.Start) return false;
            if (exclusion.Contains(span)) return true;
        }
        return false;
    }

    private static bool HasMarker(ISymbol symbol, SyntaxNode declaration)
    {
        var span = declaration is VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax field }
            ? field.Span : declaration.Span;
        return symbol.GetAttributes().Any(attr =>
            attr.ApplicationSyntaxReference is { } reference && reference.SyntaxTree == declaration.SyntaxTree
            && span.Contains(reference.Span)
            && attr.AttributeClass?.ToDisplayString() is "System.CodeDom.Compiler.GeneratedCodeAttribute"
                or "System.Runtime.CompilerServices.CompilerGeneratedAttribute"
                or "Microsoft.EntityFrameworkCore.Migrations.MigrationAttribute");
    }

    private static bool IsMigrationDeclaration(ISymbol symbol, SyntaxNode declaration)
    {
        // EF migrations and snapshots normally have a base list on their generated part.
        if (declaration is not TypeDeclarationSyntax { BaseList: { } bases } || symbol is not INamedTypeSymbol type)
            return false;
        for (var current = type.BaseType; current is not null; current = current.BaseType)
            if (current.OriginalDefinition.ToDisplayString() is "Microsoft.EntityFrameworkCore.Migrations.Migration"
                or "Microsoft.EntityFrameworkCore.Infrastructure.ModelSnapshot")
            {
                if (type.DeclaringSyntaxReferences.Length == 1) return true;
                if (type.ContainingAssembly is not ISourceAssemblySymbol { Compilation: var compilation }
                    || !compilation.ContainsSyntaxTree(declaration.SyntaxTree)) return false;
                var model = compilation.GetSemanticModel(declaration.SyntaxTree);
                return bases.Types.Any(b => SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(b.Type).Type, type.BaseType));
            }
        return false;
    }

    private static bool Decide(SyntaxTree tree)
    {
        if (IsBuildIntermediate(tree.FilePath)) return true;
        var root = tree.GetRoot();
        return root.GetLeadingTrivia().Any(IsAutoGeneratedComment);
    }

    private static bool IsAutoGeneratedComment(SyntaxTrivia trivia)
        => trivia.Kind() is SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia
           && (trivia.ToString().Contains("<auto-generated", StringComparison.OrdinalIgnoreCase)
               || trivia.ToString().Contains("<autogenerated", StringComparison.OrdinalIgnoreCase));

    private static bool IsBuildIntermediate(string? path)
        => !string.IsNullOrEmpty(path) && path.Replace('\\', '/').Contains("/obj/", StringComparison.OrdinalIgnoreCase);
}
