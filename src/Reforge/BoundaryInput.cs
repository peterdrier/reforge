using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reforge;

/// <summary>
/// Roslyn analysis of "boundary input" types — the parameter/command/request objects that
/// sit on a public service boundary. A parameter-object refactor can dodge
/// <c>methodParameterOverflow</c> by moving a long argument list into one of these, yet the
/// object still carries the same durable surface across the boundary even when its state is
/// hidden behind <c>internal</c>/<c>private</c> accessors. These helpers discover the real
/// carried state via the symbol model (widest constructor, fields/properties of any
/// accessibility, record positional members) so the scoring rules can charge for it.
/// </summary>
public static class BoundaryInput
{
    private static readonly string[] Suffixes = { "Input", "Request", "Command", "Options", "Parameters", "Args" };

    public static bool IsBoundaryName(string name)
        => Suffixes.Any(s => name.EndsWith(s, StringComparison.Ordinal));

    /// <summary>Parameter count of the widest non-trivial instance constructor.</summary>
    public static int WidestCtorParamCount(INamedTypeSymbol type)
        => type.InstanceConstructors.Select(c => c.Parameters.Length).DefaultIfEmpty(0).Max();

    /// <summary>
    /// The number of distinct data members the type carries. Uses the larger of the widest
    /// constructor's parameter count and the count of instance fields/properties (record
    /// positional members included), so a type that hides its state behind internal getters
    /// still reports its true breadth.
    /// </summary>
    public static int DataMemberCount(INamedTypeSymbol type)
    {
        int ctorMax = WidestCtorParamCount(type);
        int props = type.GetMembers().OfType<IPropertySymbol>()
            .Count(p => !p.IsStatic && !p.IsIndexer && !p.IsImplicitlyDeclared);
        int fields = type.GetMembers().OfType<IFieldSymbol>()
            .Count(f => !f.IsStatic && !f.IsConst && f.AssociatedSymbol is null && !f.IsImplicitlyDeclared);
        return Math.Max(ctorMax, props + fields);
    }

    /// <summary>Members whose value is publicly readable (public getter property or public field).</summary>
    public static int PublicReadableCount(INamedTypeSymbol type)
    {
        int props = type.GetMembers().OfType<IPropertySymbol>().Count(p =>
            !p.IsStatic && !p.IsIndexer
            && p.DeclaredAccessibility == Accessibility.Public
            && p.GetMethod is not null
            && p.GetMethod.DeclaredAccessibility == Accessibility.Public);
        int fields = type.GetMembers().OfType<IFieldSymbol>().Count(f =>
            !f.IsStatic && !f.IsConst && f.AssociatedSymbol is null && !f.IsImplicitlyDeclared
            && f.DeclaredAccessibility == Accessibility.Public);
        return props + fields;
    }

    /// <summary>
    /// True if the type has any user-defined public instance method that is real behavior: a
    /// validation that throws, a domain transition, a call out to anything the solution declares.
    /// Compiler-synthesized record members (Equals/GetHashCode/ToString/Deconstruct/Clone/PrintMembers)
    /// are implicitly declared and don't count; a hand-written <c>Validate()</c> does. A check or
    /// formatter over the bag's own values (<c>IsValid() =&gt; Id &gt; 0</c>), or an empty method, adds
    /// no state, no collaborator and no effect, so the type is still the same bag of values. So
    /// does a guard nothing calls: a <c>Validate()</c> that only checks and throws is an invariant
    /// once production code invokes it (<paramref name="isCalled"/>) and decoration until then.
    /// </summary>
    public static bool HasBehavior(INamedTypeSymbol type, Func<IMethodSymbol, bool> isCalled)
    {
        foreach (var m in type.GetMembers().OfType<IMethodSymbol>())
        {
            if (m.MethodKind != MethodKind.Ordinary) continue;
            if (m.IsStatic || m.IsImplicitlyDeclared) continue;
            if (m.DeclaredAccessibility != Accessibility.Public) continue;
            // ToString, Equals and GetHashCode are every object's: overriding one gives a bag no behaviour.
            if (OverridesObjectMember(m)) continue;
            if (IsInert(m, type, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default))) continue;
            if (IsGuardOnly(m) && !isCalled(m)) continue;
            return true;
        }
        return false;
    }

    /// <summary>Whether the method's whole body is guard clauses (see <see cref="MethodBehaviourAnalyzer.IsPureGuard"/>).</summary>
    private static bool IsGuardOnly(IMethodSymbol m)
    {
        if (m.DeclaringSyntaxReferences is not [var reference] || reference.GetSyntax() is not MethodDeclarationSyntax syntax) return false;
        if ((m.ContainingAssembly as ISourceAssemblySymbol)?.Compilation is not { } compilation
            || !compilation.ContainsSyntaxTree(syntax.SyntaxTree))
            return false;
        return MethodBehaviourAnalyzer.IsPureGuard(syntax, compilation.GetSemanticModel(syntax.SyntaxTree));
    }

    /// <summary>Namespaces whose value-returning methods compute rather than act.</summary>
    private static readonly HashSet<string> PureNamespaces = new(StringComparer.Ordinal)
    {
        "System", "System.Linq", "System.Collections.Generic", "System.Collections.Immutable",
        "System.Globalization", "System.Text", "System.Text.RegularExpressions",
    };

    private static readonly HashSet<string> EffectfulSystemTypes = new(StringComparer.Ordinal)
    {
        "Console", "Environment", "GC", "Random", "Activator", "AppDomain",
    };

    /// <summary>
    /// Whether <paramref name="m"/> does nothing a bag cannot: an empty body, or a value computed from
    /// the type's own members and the arguments, throwing nothing, writing nothing but locals, and
    /// calling only value-returning framework methods or other inert members of the type.
    /// </summary>
    private static bool IsInert(IMethodSymbol m, INamedTypeSymbol owner, HashSet<IMethodSymbol> visiting)
    {
        if (!visiting.Add(m)) return true;
        if (m.IsAsync || m.DeclaringSyntaxReferences is not [var reference]) return false;
        var syntax = reference.GetSyntax();
        if (m.ReturnsVoid) return syntax is MethodDeclarationSyntax { Body.Statements.Count: 0 };
        SyntaxNode? body = syntax switch
        {
            MethodDeclarationSyntax method => (SyntaxNode?)method.Body ?? method.ExpressionBody,
            AccessorDeclarationSyntax accessor => (SyntaxNode?)accessor.Body ?? accessor.ExpressionBody,
            ArrowExpressionClauseSyntax arrow => arrow,
            PropertyDeclarationSyntax prop => prop.ExpressionBody,
            _ => null
        };
        if (body is null) return false;
        if ((m.ContainingAssembly as ISourceAssemblySymbol)?.Compilation is not { } compilation
            || !compilation.ContainsSyntaxTree(syntax.SyntaxTree))
            return false;
        var model = compilation.GetSemanticModel(syntax.SyntaxTree);
        if (MethodBehaviourAnalyzer.MutatesOwnState(body, owner, model)) return false;

        foreach (var node in body.DescendantNodes())
        {
            switch (node)
            {
                case ThrowStatementSyntax or ThrowExpressionSyntax or AwaitExpressionSyntax:
                    return false;
                case AssignmentExpressionSyntax a when model.GetSymbolInfo(a.Left).Symbol is not ILocalSymbol:
                    return false;
                case PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PreIncrementExpression or (int)SyntaxKind.PreDecrementExpression } pre
                    when model.GetSymbolInfo(pre.Operand).Symbol is not ILocalSymbol:
                    return false;
                case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PostIncrementExpression or (int)SyntaxKind.PostDecrementExpression } post
                    when model.GetSymbolInfo(post.Operand).Symbol is not ILocalSymbol:
                    return false;
                case InvocationExpressionSyntax inv when !IsInertCall(model.GetSymbolInfo(inv).Symbol as IMethodSymbol, owner, visiting):
                    return false;
                case BaseObjectCreationExpressionSyntax oc when !IsInertCall(model.GetSymbolInfo(oc).Symbol as IMethodSymbol, owner, visiting):
                    return false;
                case IdentifierNameSyntax id when id.Parent is not MemberAccessExpressionSyntax { Name: var n } || n != id:
                    if (model.GetSymbolInfo(id).Symbol is IPropertySymbol { GetMethod: { IsImplicitlyDeclared: false } getter }
                        && !IsInertCall(getter, owner, visiting))
                        return false;
                    break;
                case MemberAccessExpressionSyntax ma:
                    if (model.GetSymbolInfo(ma).Symbol is IPropertySymbol { GetMethod: { IsImplicitlyDeclared: false } getter2 }
                        && !IsInertCall(getter2, owner, visiting))
                        return false;
                    break;
            }
        }
        return true;
    }

    private static bool IsInertCall(IMethodSymbol? target, INamedTypeSymbol owner, HashSet<IMethodSymbol> visiting)
    {
        if (target is null) return false;
        target = target.ReducedFrom ?? target;
        if (SymbolEqualityComparer.Default.Equals(target.ContainingType?.OriginalDefinition, owner.OriginalDefinition))
            return IsInert(target.OriginalDefinition, owner, visiting);
        if (target.Locations.Any(l => l.IsInSource)
            || (target.MethodKind != MethodKind.Constructor && target.ReturnsVoid))
            return false;
        var ns = target.ContainingNamespace?.ToDisplayString();
        if (ns is null || !PureNamespaces.Contains(ns)) return false;
        if (ns == "System" && EffectfulSystemTypes.Contains(target.ContainingType?.Name ?? "")) return false;
        if (ns is "System.Collections.Generic" or "System.Collections.Concurrent" or "System.Collections"
            && target.MethodKind != MethodKind.Constructor
            && MethodBehaviourAnalyzer.IsMutatingCollectionCallName(target.Name))
            return false;
        return true;
    }

    private static bool OverridesObjectMember(IMethodSymbol m)
    {
        var root = m;
        while (root.OverriddenMethod is { } overridden) root = overridden;
        return root.ContainingType.SpecialType == SpecialType.System_Object;
    }

    /// <summary>
    /// True when the widest constructor is a pure assignment bag: it only copies parameters
    /// into members, with no branching, throws, or guard/validation calls. A record's
    /// synthesized primary constructor (no explicit body) counts as pure. A constructor that
    /// validates invariants is NOT a pure bag — that's meaningful behavior, so the type is
    /// treated as legitimate.
    /// </summary>
    public static bool CtorIsDirectAssignment(INamedTypeSymbol type, CancellationToken ct)
    {
        var ctor = type.InstanceConstructors
            .Where(c => c.Parameters.Length > 0)
            .OrderByDescending(c => c.Parameters.Length)
            .FirstOrDefault();
        if (ctor is null) return false;

        var sref = ctor.DeclaringSyntaxReferences.FirstOrDefault();
        if (sref is null) return true; // synthesized (record positional ctor) — pure data
        if (sref.GetSyntax(ct) is not ConstructorDeclarationSyntax cds) return true;

        var body = (SyntaxNode?)cds.Body ?? cds.ExpressionBody;
        if (body is null) return true;

        foreach (var n in body.DescendantNodes())
        {
            if (n is IfStatementSyntax or SwitchStatementSyntax or SwitchExpressionSyntax
                or ThrowStatementSyntax or ThrowExpressionSyntax
                or ForStatementSyntax or ForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax
                or ConditionalExpressionSyntax)
                return false;
            // Guard/validation invocations (ThrowIfNull, Validate, Require…) signal invariants.
            if (n is InvocationExpressionSyntax inv)
            {
                var name = inv.Expression switch
                {
                    MemberAccessExpressionSyntax ma => ma.Name.Identifier.Text,
                    IdentifierNameSyntax id => id.Identifier.Text,
                    _ => null
                };
                if (name is not null &&
                    (name.Contains("Throw", StringComparison.Ordinal)
                     || name.Contains("Validate", StringComparison.Ordinal)
                     || name.Contains("Require", StringComparison.Ordinal)
                     || name.Contains("Ensure", StringComparison.Ordinal)))
                    return false;
            }
        }
        return true;
    }
}
