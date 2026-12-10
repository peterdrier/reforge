using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reforge;

// Pass 3 — signature shape: parameter overflow, boolean parameters, tuple returns and options
// bags. The shape of a published signature, not its body.
public sealed partial class SurfaceScoreEngine
{
    private async Task ScoreSignatureShape(List<ClassifiedType> classified, ScoreReport report,
        Solution solution, MethodBehaviourMap behaviour, CancellationToken ct)
    {
        var writeFlags = await WriteFlagsAsync(classified, solution, behaviour, ct);
        var overflowWeight = _config.Weight("methodParameterOverflow");
        var boolWeight = _config.Weight("booleanParameter");
        var tupleWeight = _config.Weight("tupleReturn");
        var optionsBagWeight = _config.Weight("optionsBag");

        foreach (var c in classified)
        {
            // These rules charge for the shape of a published signature (param count, bool flags,
            // tuple returns). An internal type publishes no signature.
            if (!c.IsExported) continue;
            // Only score shape for code-bearing types (skip pure DTOs).
            if (c.Tags.Contains("dto") && !c.Tags.Contains("applicationService")) continue;
            // A signature nobody wrote is nobody's to reshape (see ScoreDurableSurface).
            if (GeneratedCode.IsGenerated(c.Type)) continue;

            foreach (var member in c.Type.GetMembers())
            {
                if (member is not IMethodSymbol m) continue;
                if (m.MethodKind != MethodKind.Ordinary) continue;
                if (m.AssociatedSymbol is not null) continue;
                if (m.IsImplicitlyDeclared) continue;
                if (m.DeclaredAccessibility != Accessibility.Public) continue;
                if (GeneratedCode.IsGenerated(m)) continue;

                var loc = m.Locations.FirstOrDefault(l => l.IsInSource);
                var (file, line) = LocateMember(loc, c);

                // Param-count overflow (after 2).
                var parameterCount = EffectiveParameterCount(m, ct);
                if (parameterCount > 2 && overflowWeight > 0)
                {
                    var extra = parameterCount - 2;
                    AddEntry(report, c.Group, "methodParameterOverflow", extra * overflowWeight, m, file, line,
                        $"{m.Name}({parameterCount} params)");
                }

                // Flag parameters: a bool, nullable or not (bool? is the same flag with a third
                // state), or a two-value enum. One that steers a write is priced as the second
                // operation it hides.
                foreach (var p in m.Parameters)
                {
                    if (boolWeight <= 0 || !ImplementationComplexity.IsFlagType(p.Type)) continue;
                    bool steersWrite = writeFlags.Contains((MethodBehaviourMap.Key(m), p.Ordinal));
                    AddEntry(report, c.Group, "booleanParameter", steersWrite ? _config.BooleanParameterWritePoints : boolWeight,
                        m, file, line, steersWrite ? $"{m.Name}({p.Name}; steers a write)" : $"{m.Name}({p.Name})");
                }

                // Tuple return.
                if (tupleWeight > 0 && IsTupleType(UnwrapTaskLike(m.ReturnType)))
                    AddEntry(report, c.Group, "tupleReturn", tupleWeight, m, file, line, m.Name);

                // Options-bag: single param whose type carries many unrelated public properties.
                if (optionsBagWeight > 0 && m.Parameters.Length == 1 && IsOptionsBag(m.Parameters[0].Type))
                    AddEntry(report, c.Group, "optionsBag", optionsBagWeight, m, file, line, m.Name);
            }
        }

    }

    /// <summary>
    /// The flag parameters that steer a write, as (method, parameter position): on every corpus
    /// method that writes and is steered by one, and on each interface member such a method
    /// implements, since an interface method has no body to read it from.
    /// </summary>
    private static async Task<HashSet<(string Method, int Ordinal)>> WriteFlagsAsync(List<ClassifiedType> classified,
        Solution solution, MethodBehaviourMap behaviour, CancellationToken ct)
    {
        var flags = new HashSet<(string, int)>();
        foreach (var c in classified)
        {
            if (c.Type.TypeKind is not (TypeKind.Class or TypeKind.Struct)) continue;
            foreach (var m in c.Type.GetMembers().OfType<IMethodSymbol>())
            {
                if (m.MethodKind != MethodKind.Ordinary || m.IsImplicitlyDeclared) continue;
                if (!m.Parameters.Any(p => ImplementationComplexity.IsFlagType(p.Type)) || !behaviour.IsWrite(m)) continue;
                if (GetMethodSyntax(m, ct) is not { } syntax || solution.GetDocument(syntax.SyntaxTree) is not { } doc) continue;
                if (await doc.GetSemanticModelAsync(ct) is not { } model) continue;

                var steering = ImplementationComplexity.SteeringParameters(m, syntax, model);
                var ordinals = m.Parameters.Where(p => ImplementationComplexity.IsFlagType(p.Type) && steering.Contains(p.Name))
                    .Select(p => p.Ordinal).ToList();
                if (ordinals.Count == 0) continue;

                foreach (var ordinal in ordinals) flags.Add((MethodBehaviourMap.Key(m), ordinal));
                foreach (var im in c.Type.AllInterfaces.SelectMany(i => i.GetMembers()).OfType<IMethodSymbol>())
                    if (SymbolEqualityComparer.Default.Equals(c.Type.FindImplementationForInterfaceMember(im), m))
                        foreach (var ordinal in ordinals) flags.Add((MethodBehaviourMap.Key(im), ordinal));
            }
        }
        return flags;
    }

    private static ITypeSymbol UnwrapTaskLike(ITypeSymbol t)
    {
        if (t is INamedTypeSymbol n && n.IsGenericType)
        {
            var name = n.OriginalDefinition.ToDisplayString();
            if (name is "System.Threading.Tasks.Task<TResult>" or "System.Threading.Tasks.ValueTask<TResult>")
                return n.TypeArguments[0];
        }
        return t;
    }

    /// <summary>
    /// A value tuple, a <c>System.Tuple</c> or a <c>KeyValuePair</c>: an anonymous pairing of
    /// values whichever spelling carries it.
    /// </summary>
    private static bool IsTupleType(ITypeSymbol t)
    {
        if (t is not INamedTypeSymbol n) return false;
        if (n.IsTupleType) return true;
        var definition = n.OriginalDefinition;
        return definition.ContainingNamespace?.ToDisplayString() switch
        {
            "System" => definition.Name == "Tuple" && definition.Arity > 0,
            "System.Collections.Generic" => definition is { Name: "KeyValuePair", Arity: 2 },
            _ => false
        };
    }

    /// <summary>
    /// The declared parameters, with a trailing <c>params object[]</c> counted as the inputs the body
    /// reads out of it by position (<c>parts[0]</c>, <c>parts[1]</c>, …): an untyped bag carries
    /// those inputs without their types, so it is no shorter a list.
    /// </summary>
    private static int EffectiveParameterCount(IMethodSymbol m, CancellationToken ct)
    {
        if (m.Parameters.LastOrDefault() is not { IsParams: true, Type: IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Object } } bag)
            return m.Parameters.Length;
        var positions = new HashSet<object>();
        foreach (var r in m.DeclaringSyntaxReferences)
            foreach (var access in r.GetSyntax(ct).DescendantNodes().OfType<ElementAccessExpressionSyntax>())
                if (access.Expression is IdentifierNameSyntax id && id.Identifier.Text == bag.Name
                    && access.ArgumentList.Arguments is [{ Expression: LiteralExpressionSyntax index }])
                    positions.Add(index.Token.Value ?? index.Token.Text);
        return m.Parameters.Length - 1 + Math.Max(1, positions.Count);
    }

    private static bool IsOptionsBag(ITypeSymbol t)
    {
        if (t is not INamedTypeSymbol n) return false;
        if (n.SpecialType != SpecialType.None) return false;
        if (n.ContainingNamespace?.ToDisplayString().StartsWith("System", StringComparison.Ordinal) == true) return false;
        // Framework / third-party types (Roslyn ITypeSymbol, MediatR commands, etc.) shouldn't
        // count — only flag the user's own types.
        if (!n.Locations.Any(l => l.IsInSource)) return false;
        // Public fields carry a bag's values exactly as public properties do.
        var publicProps = n.GetMembers()
            .Count(m => m.DeclaredAccessibility == Accessibility.Public
                && m is IPropertySymbol || m is IFieldSymbol { DeclaredAccessibility: Accessibility.Public, IsStatic: false, IsConst: false, IsImplicitlyDeclared: false });
        return publicProps >= 4 && n.Name.EndsWith("Options", StringComparison.Ordinal)
            || publicProps >= 6;
    }
}
