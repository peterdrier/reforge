using Microsoft.CodeAnalysis;

namespace Reforge;

// Pass 6: implementation shape, the counterweight to surface: the structural dispatcher/flags
// smells. Class size is SurfaceScoreEngine.Size.cs; the per-declaration contents census is
// SurfaceScoreEngine.Contents.cs.
// Every point here lands on the internal axis, never the surface one.
public sealed partial class SurfaceScoreEngine
{
    /// <summary>
    /// Scores the implementation hiding behind the surface: the structural action-dispatcher /
    /// flags smells. Mode-parameter and flags
    /// penalties apply only to methods that observably mutate state; the structural dispatcher
    /// applies to reads too, and a read-shape consolidation whose arms share a base query does not
    /// fire it.
    /// </summary>
    private async Task ScoreImplementationComplexityAsync(List<ClassifiedType> classified, ScoreReport report,
        Solution solution, CancellationToken ct, HashSet<string> analyzedAssemblies, MethodBehaviourMap behaviour)
    {
        var countW = _config.Weight("methodCount");
        var complexityW = _config.Weight("methodComplexity");
        var dispW = _config.Weight("actionDispatcher");
        var mmpW = _config.Weight("mutationModeParameter");
        var flagsW = _config.Weight("flagsControlFlow");
        if (dispW == 0 && mmpW == 0 && flagsW == 0) return;

        // For interface propagation: where does each classified type live, and what file.
        var interfaces = classified.Where(c => c.Type.TypeKind == TypeKind.Interface)
            .ToDictionary(c => SolutionClassifier.TypeKey(c.Type), StringComparer.Ordinal);

        foreach (var c in classified)
        {
            if (c.Type.TypeKind is not (TypeKind.Class or TypeKind.Struct)) continue;
            // Pure data carriers (DTOs) have no implementation to score.
            if (c.Tags.Contains("dto") && LooksLikeDataCarrier(c.Type, analyzedAssemblies)) continue;
            foreach (var m in MethodBehaviourAnalyzer.SourceMethods(c.Type))
            {
                var syntax = SectionMetricsAnalyzer.MethodSyntax(m, ct, handwrittenOnly: true);
                if (syntax is null) continue;

                // Locate on the declaration that scored. For a partial method the symbol's own
                // location is the defining part, which may be the generated half.
                var (file, line) = LocateDeclaration(syntax, c);

                // Dispatcher / flags are surface-level smells — only public-ish methods.
                bool surfaceMethod = m.DeclaredAccessibility
                    is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal;
                bool explicitImplementation = m.MethodKind == MethodKind.ExplicitInterfaceImplementation;
                if (!surfaceMethod && !explicitImplementation) continue;
                if (IsAllowedDispatcherMethod(c.Type, m)) continue;
                if (HasAllowedShapeParam(m)) continue;

                // A read is exempt from the mode and flags rules: a selector steering a projection
                // is fine. It is not exempt from the structural rule: a read whose arms are
                // operations of their own is separate getters behind one door.
                bool mutation = behaviour.IsWrite(m);
                if (solution.GetDocument(syntax.SyntaxTree) is not { } doc) continue;
                var model = await doc.GetSemanticModelAsync(ct);
                if (model is null) continue;
                var d = ImplementationComplexity.AnalyzeDispatcher(m, syntax, model);
                if (!mutation && !d.Fires) continue;
                var name = m.ExplicitInterfaceImplementations.FirstOrDefault()?.Name ?? m.Name;
                bool genericVerb = ImplementationComplexity.IsGenericVerb(name);
                bool stateEngine = ImplementationComplexity.LooksLikeStateEngine(m, syntax, model);
                bool structuralFired = false;
                // [Flags] enums are excluded: flagsControlFlow owns that smell, and a flags argument
                // is a set of independent toggles, not a selector between operations.
                var modeParams = ImplementationComplexity.ModeSelectors(m, syntax, model);

                if (d.Fires && !stateEngine && dispW != 0)
                {
                    // actionDispatcher: operations folded behind one selector. Each arm past the
                    // first pays what the method it replaces would pay on the surface, and each
                    // arm written in place pays the flat charge its own method would, less the
                    // nesting it carries only for sitting in the branch. So inline and delegated
                    // arms cost the same, and collapsing never costs less than keeping the methods
                    // at any width. The surcharges price the fold itself.
                    bool typedSelector = modeParams.Count > 0;
                    bool appSvc = c.Tags.Contains("applicationService");
                    int surcharge = 20
                        + (typedSelector ? 8 : 0)   // an action/mode enum: the fold is in the signature
                        + (genericVerb ? 8 : 0)     // Apply/Handle/Process/…: the name hides which operation
                        + (appSvc ? 10 : 0);        // on an application service: the fold is the app's API
                    int pts = (surcharge + (d.ArmCount - 1) * SurfacePrice(c, m, behaviour)) * dispW
                        + d.InlineArms * countW - d.NestingRelief * complexityW;
                    var selector = typedSelector ? $" on {string.Join("/", modeParams)}" : "";
                    var kind = mutation ? "dispatch" : "read dispatch";
                    var detail = $"{name} ({d.ArmCount}-arm {kind}{selector}; each arm is an operation of its own)";
                    if (surfaceMethod) AddEntry(report, c.Group, "actionDispatcher", pts, m, file, line, detail);
                    // A structural dispatcher declared on an interface is a contractual smell, not
                    // just an implementation one — bill the interface method too.
                    PropagateDispatcherToInterfaces(report, c.Type, m, "actionDispatcher", pts, detail, interfaces);
                    structuralFired = true;
                }

                // mutationModeParameter: a mutation carrying an action/mode enum selector that
                // folds distinct operations behind one signature, even when the body is small and
                // doesn't delegate (so it isn't caught structurally above). State engines are exempt.
                if (!mutation) continue;
                // An enum the write branches on selects between behaviours whatever it is named.
                var modes = modeParams.Union(ImplementationComplexity.BranchedOnEnums(m, syntax), StringComparer.Ordinal).ToList();
                if (!structuralFired && !stateEngine && modes.Count > 0 && mmpW != 0)
                {
                    // One selector costs what a flag steering the same write does, so trading a
                    // bool for a three-value enum is not a way out of either charge.
                    int basePts = _config.BooleanParameterWritePoints + 5 * (modes.Count - 1) + (genericVerb ? 10 : 0);
                    int pts = basePts * mmpW;
                    var detail = $"{name} ({string.Join("/", modes)} mode/action param)";
                    if (surfaceMethod) AddEntry(report, c.Group, "mutationModeParameter", pts, m, file, line, detail);
                    PropagateDispatcherToInterfaces(report, c.Type, m, "mutationModeParameter", pts, detail, interfaces);
                }

                if (flagsW != 0)
                {
                    int flagTests = ImplementationComplexity.FlagsTestCount(m, syntax);
                    if (flagTests > 0)
                    {
                        // Each flag tested is a bool steering this write under another spelling,
                        // so it costs what that bool would: packing flags and unpacking them are
                        // the same design and price the same.
                        int basePts = _config.BooleanParameterWritePoints * flagTests;
                        var detail = $"{name} ({flagTests} flag tests)";
                        if (surfaceMethod)
                            AddEntry(report, c.Group, "flagsControlFlow", basePts * flagsW, m, file, line, detail);
                        else
                            PropagateDispatcherToInterfaces(report, c.Type, m, "flagsControlFlow", basePts * flagsW, detail, interfaces);
                    }
                }
            }
        }
    }

    /// <summary>
    /// What a method pays on the surface axis for being published, routed as
    /// <see cref="ScoreDurableSurface"/> routes it: the price of each operation a selector folds in.
    /// </summary>
    private int SurfacePrice(ClassifiedType c, IMethodSymbol m, MethodBehaviourMap behaviour)
    {
        if (!c.IsExported || m.DeclaredAccessibility != Accessibility.Public) return 0;
        if (c.Tags.Contains("repositoryInterface")) return _config.Weight("repositoryInterfaceMethod");
        if (c.Tags.Contains("repositoryImplementation")) return _config.Weight("repositoryImplementationMethod");
        if (c.Tags.Contains("controller")) return _config.Weight("controllerAction");
        if (c.Tags.Contains("backgroundJob")) return 0;
        return _config.Weight(behaviour.IsWrite(m) ? "exportedWriteMethod" : "exportedReadMethod")
            + (behaviour.IsUsedExternally(m) ? 0 : UnusedExternallyWeight);
    }

    /// <summary>
    /// When a dispatcher/mode smell fires on an implementation method, also attribute it to the
    /// interface method(s) it implements — the durable public surface is the interface, and an
    /// agent reading the report needs to see that <c>IShiftSignupService.ApplySignupActionAsync</c>
    /// is the generic dispatcher, not just the concrete class.
    /// </summary>
    private void PropagateDispatcherToInterfaces(ScoreReport report, INamedTypeSymbol implType,
        IMethodSymbol implMethod, string rule, int points, string detail,
        Dictionary<string, ClassifiedType> interfaces)
    {
        foreach (var implemented in MethodBehaviourAnalyzer.ImplementedInterfaceMethods(implType, implMethod))
        {
            var im = implemented.OriginalDefinition;
            if (!interfaces.TryGetValue(SolutionClassifier.TypeKey(im.ContainingType), out var info)) continue;
            var (file, line) = LocateMember(GeneratedCode.HandwrittenLocation(im), info);
            AddEntry(report, info.Group, rule, points, im, file, line, detail);
        }
    }

    private (string File, int Line) LocateDeclaration(SyntaxNode declaration, ClassifiedType fallback)
    {
        var identifier = declaration switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax tds => tds.Identifier.GetLocation(),
            Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax mds => mds.Identifier.GetLocation(),
            _ => declaration.GetLocation()
        };
        return LocateMember(identifier, fallback);
    }

    private bool IsAllowedDispatcherMethod(INamedTypeSymbol type, IMethodSymbol m)
    {
        if (_config.AllowedDispatcherMethods.Count == 0) return false;
        var qualified = $"{type.Name}.{m.Name}";
        foreach (var pat in _config.AllowedDispatcherMethods)
            if (GlobMatcher.MatchesName(qualified, pat) || GlobMatcher.MatchesName(m.Name, pat))
                return true;
        return false;
    }

    private bool HasAllowedShapeParam(IMethodSymbol m)
    {
        if (_config.AllowedShapeTypes.Count == 0) return false;
        foreach (var p in m.Parameters)
            foreach (var pat in _config.AllowedShapeTypes)
                if (GlobMatcher.MatchesName(p.Type.Name, pat))
                    return true;
        return false;
    }
}
