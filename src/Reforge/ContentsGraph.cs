using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reforge;

/// <summary>
/// Who reaches each census declaration, solution-wide: the input to the depth and sharing factors.
/// </summary>
/// <remarks>
/// <para>An edge is any reference from one member's code to a declaration, invoked or handed on as a
/// method group, and a call through an interface or a virtual member reaches every implementation
/// and override in the corpus. Without that, routing a call through a new interface would read as
/// removing it, and the factors would reward extracting interfaces for nothing.</para>
/// <para>Nothing here reads accessibility. An entry point is a declaration nothing in the corpus
/// reaches (called from a test, the framework, or another solution), so widening a helper never
/// changes its depth or its reach.</para>
/// </remarks>
internal sealed class ContentsGraph
{
    /// <summary>Reach stops counting here: the factor grows with its log, and the walk stays bounded.</summary>
    public const int ReachCap = 1000;

    private readonly Dictionary<string, HashSet<string>> _callers;
    private readonly Dictionary<string, int> _depth;
    private readonly HashSet<string> _usedOutsideType;
    private readonly HashSet<string> _overridden;

    private ContentsGraph(Dictionary<string, HashSet<string>> callers, Dictionary<string, int> depth,
        HashSet<string> usedOutsideType, HashSet<string> overridden)
    {
        _callers = callers;
        _depth = depth;
        _usedOutsideType = usedOutsideType;
        _overridden = overridden;
    }

    public static ContentsGraph Empty { get; } = new(new(StringComparer.Ordinal), new(StringComparer.Ordinal),
        new(StringComparer.Ordinal), new(StringComparer.Ordinal));

    /// <summary>Whether a corpus declaration overrides this member.</summary>
    public bool IsOverridden(ISymbol s) => _overridden.Contains(Key(s));

    /// <summary>
    /// Whether code outside the declaration's own type (and the types nested in it) names it directly:
    /// the one use that needs more than private visibility.
    /// </summary>
    public bool UsedOutsideType(ISymbol s) => _usedOutsideType.Contains(Key(s));

    /// <summary>Members that reference the declaration directly.</summary>
    public int Callers(ISymbol s) => _callers.TryGetValue(Key(s), out var c) ? c.Count : 0;

    /// <summary>
    /// Shortest distance from a declaration nothing reaches. 0 for an entry point; 1 for one that sits
    /// only on cycles no entry point reaches, since something does call it.
    /// </summary>
    public int Depth(ISymbol s) => _depth.TryGetValue(Key(s), out var d) ? d : 0;

    /// <summary>
    /// Distinct members that reach the declaration through any chain of references, up to
    /// <see cref="ReachCap"/>. Transitive so that a forwarding wrapper in front of shared code adds
    /// to its reach instead of hiding it.
    /// </summary>
    public int Reach(ISymbol s)
    {
        var start = Key(s);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(start);
        while (queue.Count > 0 && seen.Count < ReachCap)
        {
            if (!_callers.TryGetValue(queue.Dequeue(), out var cs)) continue;
            // On a cycle the walk comes back to the declaration itself, which does not reach itself.
            foreach (var c in cs)
                if (c != start && seen.Add(c)) queue.Enqueue(c);
        }
        return Math.Min(seen.Count, ReachCap);
    }

    public static async Task<ContentsGraph> BuildAsync(Solution solution,
        IEnumerable<ContentsUnit> units, HashSet<string> analyzedAssemblies, CancellationToken ct)
    {
        var nodes = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var dispatch = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var types = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var overridden = new HashSet<string>(StringComparer.Ordinal);
        foreach (var u in units)
        {
            if (Overridden(u.Symbol) is { } baseMember) overridden.Add(Key(baseMember));
            nodes.Add(Key(u.Symbol));
            names.Add(u.Symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } ? u.Symbol.ContainingType.Name : u.Symbol.Name);
            types.Add(u.Symbol.ContainingType);
            for (var o = Overridden(u.Symbol); o is not null; o = Overridden(o))
                AddDispatch(dispatch, names, o, u.Symbol);
        }
        foreach (var t in types)
        {
            if (t.TypeKind == TypeKind.Interface) continue;
            foreach (var member in t.AllInterfaces.SelectMany(i => i.GetMembers()))
                if (t.FindImplementationForInterfaceMember(member) is { } impl && nodes.Contains(Key(impl)))
                    AddDispatch(dispatch, names, member, impl);
        }

        var filter = new NameFilter(names);
        var callers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var callees = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var usedOutsideType = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in solution.Projects)
        {
            ct.ThrowIfCancellationRequested();
            if (project.AssemblyName is null || !analyzedAssemblies.Contains(project.AssemblyName)) continue;
            var compilation = await project.GetCompilationAsync(ct);
            if (compilation is null) continue;
            foreach (var tree in compilation.SyntaxTrees)
            {
                if (GeneratedCode.IsGenerated(tree)) continue;
                var model = compilation.GetSemanticModel(tree);
                foreach (var node in GeneratedCode.HandwrittenNodes(await tree.GetRootAsync(ct), compilation))
                {
                    string? from = null;
                    foreach (var referenced in Referenced(node, model, filter, ct))
                    {
                        if (IsDiscardedPureCall(node, referenced, model, ct)) continue;
                        from ??= Enclosing(node, model, ct);
                        if (from is null) break;
                        var to = Key(referenced);
                        if (nodes.Contains(to))
                        {
                            Link(callers, callees, from, to);
                            if (!usedOutsideType.Contains(to) && !InsideOwnType(node, referenced, model, ct))
                                usedOutsideType.Add(to);
                        }
                        // base.M() is bound statically to the base declaration, not dispatched.
                        if (!IsBaseAccess(node) && dispatch.TryGetValue(to, out var impls))
                            foreach (var impl in impls) Link(callers, callees, from, impl);
                    }
                }
            }
        }

        return new ContentsGraph(callers, Depths(nodes, callers, callees), usedOutsideType, overridden);
    }

    /// <summary>
    /// Breadth-first from every member nothing reaches. A caller that is not itself a census
    /// declaration (a field initializer, say) has no callers recorded, so it starts at 0 too.
    /// </summary>
    private static Dictionary<string, int> Depths(HashSet<string> nodes,
        Dictionary<string, HashSet<string>> callers, Dictionary<string, HashSet<string>> callees)
    {
        var depth = new Dictionary<string, int>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        foreach (var k in nodes.Concat(callees.Keys))
            if (!callers.ContainsKey(k) && depth.TryAdd(k, 0)) queue.Enqueue(k);
        while (queue.Count > 0)
        {
            var k = queue.Dequeue();
            if (!callees.TryGetValue(k, out var next)) continue;
            foreach (var n in next)
                if (depth.TryAdd(n, depth[k] + 1)) queue.Enqueue(n);
        }
        foreach (var k in nodes) depth.TryAdd(k, 1);
        return depth;
    }

    private static void Link(Dictionary<string, HashSet<string>> callers,
        Dictionary<string, HashSet<string>> callees, string from, string to)
    {
        if (from == to) return;
        if (!callers.TryGetValue(to, out var cs)) callers[to] = cs = new HashSet<string>(StringComparer.Ordinal);
        cs.Add(from);
        if (!callees.TryGetValue(from, out var es)) callees[from] = es = new HashSet<string>(StringComparer.Ordinal);
        es.Add(to);
    }

    private static void AddDispatch(Dictionary<string, HashSet<string>> dispatch, HashSet<string> names,
        ISymbol declared, ISymbol implementation)
    {
        var key = Key(declared);
        if (!dispatch.TryGetValue(key, out var set)) dispatch[key] = set = new HashSet<string>(StringComparer.Ordinal);
        set.Add(Key(implementation));
        names.Add(declared.Name);
    }

    private static ISymbol? Overridden(ISymbol s) => s switch
    {
        IMethodSymbol m => m.OverriddenMethod,
        IPropertySymbol p => p.OverriddenProperty,
        IEventSymbol e => e.OverriddenEvent,
        _ => null
    };

    /// <summary>
    /// Which syntax can name a census declaration. Names are pre-filtered, so most of the corpus's
    /// identifiers never reach the semantic model; operator, conversion and indexer usages have no
    /// name and are only bound when the corpus declares one of that kind.
    /// </summary>
    private sealed class NameFilter(HashSet<string> names)
    {
        public HashSet<string> Names { get; } = names;
        public bool Operators { get; } = names.Any(n => n.StartsWith("op_", StringComparison.Ordinal)
            && n is not (WellKnownMemberNames.ImplicitConversionName or WellKnownMemberNames.ExplicitConversionName));
        public bool Conversions { get; } = names.Contains(WellKnownMemberNames.ImplicitConversionName)
            || names.Contains(WellKnownMemberNames.ExplicitConversionName);
        public bool Indexers { get; } = names.Contains(WellKnownMemberNames.Indexer);
    }

    /// <summary>
    /// The members a node refers to, when the node can name a census declaration: a simple name, an
    /// object creation (its constructor), a <c>base(...)</c>/<c>this(...)</c> initializer, an
    /// operator, an element access (an indexer), or a user-defined conversion, explicit or implicit.
    /// </summary>
    private static IEnumerable<ISymbol> Referenced(SyntaxNode node, SemanticModel model, NameFilter filter, CancellationToken ct)
    {
        bool bind = node switch
        {
            SimpleNameSyntax name => filter.Names.Contains(name.Identifier.ValueText),
            ObjectCreationExpressionSyntax { Type: var type } => filter.Names.Contains(RightmostName(type)),
            ImplicitObjectCreationExpressionSyntax or ConstructorInitializerSyntax => true,
            BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax
                or AssignmentExpressionSyntax => filter.Operators,
            CastExpressionSyntax => filter.Conversions,
            ElementAccessExpressionSyntax or ElementBindingExpressionSyntax => filter.Indexers,
            _ => false
        };
        if (bind)
        {
            var symbol = model.GetSymbolInfo(node, ct).Symbol switch
            {
                IMethodSymbol m => m.ReducedFrom ?? m,
                ISymbol s and (IPropertySymbol or IFieldSymbol or IEventSymbol) => s,
                _ => null
            };
            if (symbol is not null) yield return symbol;
        }
        if (filter.Conversions && node is ExpressionSyntax expr
            && model.GetConversion(expr, ct) is { IsUserDefined: true, MethodSymbol: { } conversion })
            yield return conversion;
    }

    /// <summary>
    /// A call whose value is thrown away (a bare statement, <c>_ = ...</c>, or a local nothing reads) to a method that only
    /// computes that value. It does nothing, so it reaches nothing: without this, one dead call buys
    /// a helper the reuse waiver. A discarded call is kept when the method is a write, returns its
    /// own receiver (fluent), or has a statement, assignment or increment that could act on
    /// anything, since then it may be made for what it does rather than what it returns.
    /// </summary>
    private static bool IsDiscardedPureCall(SyntaxNode node, ISymbol referenced, SemanticModel model, CancellationToken ct)
    {
        if (referenced is not IMethodSymbol m || node is not SimpleNameSyntax) return false;
        SyntaxNode callee = node.Parent is MemberAccessExpressionSyntax ma && ma.Name == node ? ma : node;
        if (callee.Parent is not InvocationExpressionSyntax inv || inv.Expression != callee) return false;
        bool discarded = inv.Parent switch
        {
            ExpressionStatementSyntax => true,
            AssignmentExpressionSyntax { Left: var left } a when a.Right == inv
                => model.GetSymbolInfo(left, ct).Symbol switch
                {
                    IDiscardSymbol => true,
                    ILocalSymbol local => IsNeverRead(local, a, model),
                    _ => false
                },
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator }
                => model.GetDeclaredSymbol(declarator, ct) is ILocalSymbol local && IsNeverRead(local, declarator, model),
            _ => false
        };
        if (!discarded) return false;
        var receiver = m.IsExtensionMethod && m.Parameters.Length > 0 ? m.Parameters[0].Type : m.ContainingType;
        if (SymbolEqualityComparer.Default.Equals(m.ReturnType.OriginalDefinition, receiver.OriginalDefinition)) return false;
        var syntax = m.DeclaringSyntaxReferences.Select(r => r.GetSyntax(ct)).OfType<BaseMethodDeclarationSyntax>().FirstOrDefault();
        if (syntax is null || ImplementationComplexity.IsMutation(m, syntax)) return false;
        return !syntax.DescendantNodes().Any(n => n is ExpressionStatementSyntax or AssignmentExpressionSyntax
            || n.IsKind(SyntaxKind.PreIncrementExpression) || n.IsKind(SyntaxKind.PreDecrementExpression)
            || n is PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PostIncrementExpression or (int)SyntaxKind.PostDecrementExpression });
    }

    /// <summary>Whether nothing in the member body around <paramref name="node"/> reads <paramref name="local"/>.</summary>
    private static bool IsNeverRead(ILocalSymbol local, SyntaxNode node, SemanticModel model)
    {
        var body = node.Ancestors().OfType<BlockSyntax>().LastOrDefault();
        if (body is null) return false;
        var flow = model.AnalyzeDataFlow(body);
        return flow is { Succeeded: true } && !flow.ReadInside.Contains(local, SymbolEqualityComparer.Default);
    }

    private static bool InsideOwnType(SyntaxNode node, ISymbol referenced, SemanticModel model, CancellationToken ct)
    {
        var owner = Key(referenced.ContainingType);
        var enclosing = model.GetEnclosingSymbol(node.SpanStart, ct);
        for (var t = enclosing as INamedTypeSymbol ?? enclosing?.ContainingType; t is not null; t = t.ContainingType)
            if (Key(t) == owner) return true;
        return false;
    }

    private static bool IsBaseAccess(SyntaxNode node)
        => node.Parent is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax } access && access.Name == node;

    private static string RightmostName(TypeSyntax type) => type switch
    {
        QualifiedNameSyntax q => q.Right.Identifier.ValueText,
        SimpleNameSyntax s => s.Identifier.ValueText,
        AliasQualifiedNameSyntax a => a.Name.Identifier.ValueText,
        _ => ""
    };

    /// <summary>
    /// The member whose code holds the node. Lambdas, local functions and accessors are stepped over:
    /// their references belong to the member they sit in, as their complexity does.
    /// </summary>
    private static string? Enclosing(SyntaxNode node, SemanticModel model, CancellationToken ct)
    {
        for (var n = node.Parent; n is not null; n = n.Parent)
        {
            switch (n)
            {
                case BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax:
                case VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax }:
                    return model.GetDeclaredSymbol(n, ct) is { } s ? Key(s) : null;
                case GlobalStatementSyntax:
                    // Top-level statements are the program's entry point, a member with no name.
                    return $"{model.Compilation.AssemblyName}|<top-level statements>";
                case BaseTypeDeclarationSyntax:
                    return null;
            }
        }
        return null;
    }

    private static string Key(ISymbol s) => CallPathComplexity.Key(s.OriginalDefinition);
}
