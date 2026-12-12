using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reforge;

/// <summary>
/// What every method in the classified corpus does (read or write) and which exported symbols any
/// other production assembly names, resolved once per run from one pass over every production
/// document. Both the surface census and the <c>exportedReadMethod</c> /
/// <c>exportedWriteMethod</c> / <c>exportedUnusedExternally</c> rules read this, so the number a
/// census reports and the number a rule charges are the same number.
/// </summary>
/// <remarks>
/// <para><b>Write</b> is decided per method, behaviourally, and the verdict follows calls. A method
/// is a write when its own body commits persistent state, when it mutates its type's own state
/// (assigns a field or property, or calls a mutating method such as <c>Add</c> on one), when it is
/// command-shaped (returns no data; see <see cref="ImplementationComplexity.IsMutation"/>) and is not
/// a pure guard that only throws, or when any method it calls (transitively, private helpers and
/// calls through an interface included) commits persistent state. The last clause is what keeps the
/// verdict rename-proof and <i>return-type-proof</i>: making <c>Task UpdateAsync()</c> return
/// <c>Task&lt;bool&gt;</c> does not turn it into a read while it still reaches <c>SaveChanges</c>
/// through the repository it calls. Only definitive commits propagate; the state and shape signals
/// apply to a method's own body and never travel, so a read that calls a <c>void</c> helper stays a
/// read.</para>
/// <para>An interface method has no body, so it is a write when any implementation in the corpus
/// is a write. With no implementation in the corpus the verdict falls back to the declaration's
/// shape, which is the most that can be known. Private methods are indexed only so a commit
/// travels through them; they are never surface.</para>
/// <para><b>Used externally</b> means some production document in a different assembly binds a
/// simple name to the symbol. Test projects are not walked; reflection, convention DI and
/// serialization are invisible, as they are to every static analysis.</para>
/// </remarks>
public sealed class MethodBehaviourMap
{
    private readonly Dictionary<string, bool> _writes;
    private readonly HashSet<string> _usedMethods;
    private readonly HashSet<string> _usedTypes;

    internal MethodBehaviourMap(Dictionary<string, bool> writes, HashSet<string> usedMethods,
        HashSet<string> usedTypes, List<SectionEdge> edges)
    {
        _writes = writes;
        _usedMethods = usedMethods;
        _usedTypes = usedTypes;
        Edges = edges;
    }

    public static readonly MethodBehaviourMap Empty =
        new(new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal), new());

    /// <summary>Cross-section reference edges with counts, from the same walk.</summary>
    public List<SectionEdge> Edges { get; }

    /// <summary>True when the method is a write; a method outside the corpus is decided on its shape alone.</summary>
    public bool IsWrite(IMethodSymbol method) =>
        _writes.TryGetValue(Key(method), out var w) ? w : ImplementationComplexity.IsMutation(method, null);

    public bool IsUsedExternally(IMethodSymbol method) => _usedMethods.Contains(Key(method));
    public bool IsUsedExternally(INamedTypeSymbol type) => _usedTypes.Contains(Key(type));

    /// <summary>Declaring assembly + display string: the one key that survives a symbol being seen from another compilation.</summary>
    internal static string Key(ISymbol symbol)
    {
        var s = symbol is IMethodSymbol m
            ? (m.PartialDefinitionPart ?? m.ReducedFrom ?? m).OriginalDefinition
            : symbol.OriginalDefinition;
        return $"{s.ContainingAssembly?.Name}|{s.ToDisplayString()}";
    }
}

public static class MethodBehaviourAnalyzer
{
    public static async Task<MethodBehaviourMap> AnalyzeAsync(
        Solution solution, IReadOnlyList<ClassifiedType> classified, CancellationToken ct)
    {
        var analysis = new Analysis(solution, ct);
        foreach (var c in classified)
        {
            ct.ThrowIfCancellationRequested();
            await analysis.InventoryAsync(c);
        }
        await analysis.WalkAsync();
        return analysis.ToMap(classified);
    }

    /// <summary>What the three passes of <see cref="AnalyzeAsync"/> build up, and each pass over it.</summary>
    private sealed class Analysis(Solution solution, CancellationToken ct)
    {
        private readonly Dictionary<string, string> _typeSection = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _methodSection = new(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> _ownWrite = new(StringComparer.Ordinal);
        private readonly HashSet<string> _commits = new(StringComparer.Ordinal);
        private readonly List<(string Key, IMethodSymbol Method, INamedTypeSymbol Interface)> _interfaceMethods = new();
        private readonly HashSet<string> _typeNames = new(StringComparer.Ordinal);
        private readonly HashSet<string> _methodNames = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _sectionByAssembly = new(StringComparer.Ordinal);
        private readonly Dictionary<SyntaxTree, SemanticModel?> _models = new();

        private readonly HashSet<string> _usedTypes = new(StringComparer.Ordinal);
        private readonly HashSet<string> _usedMethods = new(StringComparer.Ordinal);
        private readonly Dictionary<(string From, string To), int> _edges = new();
        private readonly Dictionary<string, HashSet<string>> _calls = new(StringComparer.Ordinal);

        /// <summary>
        /// Pass 1 — inventory. A corpus type and every ordinary method on it, with the method's own
        /// verdict (shape, own-state mutation and in-body commits) as the seed for propagation.
        /// </summary>
        public async Task InventoryAsync(ClassifiedType c)
        {
            _sectionByAssembly[c.Type.ContainingAssembly?.Name ?? ""] = c.Group;
            _typeSection[MethodBehaviourMap.Key(c.Type)] = c.Group;
            _typeNames.Add(c.Type.Name);

            foreach (var m in SourceMethods(c.Type))
            {
                var key = MethodBehaviourMap.Key(m);
                _methodSection[key] = c.Group;
                _methodNames.Add(m.Name);

                if (c.Type.TypeKind == TypeKind.Interface || m.IsAbstract)
                {
                    _interfaceMethods.Add((key, m, c.Type));
                    _ownWrite[key] = ImplementationComplexity.IsMutation(m, null);
                    continue;
                }

                _ownWrite[key] = await OwnWriteAsync(m, c.Type, key);
            }
        }

        /// <summary>
        /// A method's verdict on its own body: it mutates its type's state, or it is command-shaped
        /// and not a pure guard. A commit in the body is recorded for propagation.
        /// </summary>
        private async Task<bool> OwnWriteAsync(IMethodSymbol m, INamedTypeSymbol owner, string key)
        {
            var syntax = SectionMetricsAnalyzer.MethodSyntax(m, ct, handwrittenOnly: true);
            var body = (SyntaxNode?)syntax?.Body ?? syntax?.ExpressionBody?.Expression;
            if (ImplementationComplexity.CommitsPersistentWrite(body)) _commits.Add(key);
            var model = body is null ? null : await ModelOfAsync(body.SyntaxTree);
            return model is not null && MutatesOwnState(body!, owner, model)
                || ImplementationComplexity.IsMutation(m, syntax) && !(model is not null && IsPureGuard(syntax!, model));
        }

        private async Task<SemanticModel?> ModelOfAsync(SyntaxTree tree)
        {
            if (!_models.TryGetValue(tree, out var model))
                _models[tree] = model = solution.GetDocument(tree) is { } doc ? await doc.GetSemanticModelAsync(ct) : null;
            return model;
        }

        /// <summary>
        /// Pass 2 — one walk: external use of corpus symbols, cross-section edges, and the calls
        /// between corpus methods that the commit verdict propagates along.
        /// </summary>
        public async Task WalkAsync()
        {
            await foreach (var doc in SolutionWalker.ProductionDocumentsAsync(solution, ct))
            {
                // A consumer with no classified type of its own (a host that is only top-level
                // statements, say) still names other assemblies' symbols, and those uses count. It
                // has no section, so it contributes no edge.
                _sectionByAssembly.TryGetValue(doc.Project.AssemblyName, out var fromSection);
                foreach (var name in GeneratedCode.HandwrittenNodes(doc.Root, doc.Model.Compilation).OfType<SimpleNameSyntax>())
                    RecordName(name, doc, fromSection);
            }
        }

        private void RecordName(SimpleNameSyntax name, SolutionDocument doc, string? fromSection)
        {
            var text = name.Identifier.ValueText;
            if (!_typeNames.Contains(text) && !_methodNames.Contains(text)) return;

            var info = doc.Model.GetSymbolInfo(name, ct);
            var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
            if (symbol?.ContainingAssembly?.Name is not { } declaringAssembly) return;

            bool external = declaringAssembly != doc.Project.AssemblyName;
            var (toSection, calleeKey) = Use(symbol, external);
            if (toSection is null) return;

            if (external && fromSection is not null
                && !string.Equals(toSection, fromSection, StringComparison.OrdinalIgnoreCase))
            {
                var edge = (fromSection, toSection);
                _edges[edge] = _edges.TryGetValue(edge, out var n) ? n + 1 : 1;
            }

            if (calleeKey is not null) RecordCall(name, doc.Model, calleeKey);
        }

        /// <summary>
        /// The corpus section a symbol belongs to, and its key when it is a corpus method; null when
        /// it is outside the corpus. A member belongs to its owner's section. What it names is marked
        /// used when the reference comes from another assembly.
        /// </summary>
        private (string? Section, string? Callee) Use(ISymbol symbol, bool external) => symbol switch
        {
            INamedTypeSymbol t => (UseType(t, external), null),
            IMethodSymbol m => UseMethod(m, external),
            IPropertySymbol or IFieldSymbol or IEventSymbol when symbol.ContainingType is { } owner => (UseType(owner, external), null),
            _ => (null, null)
        };

        private string? UseType(INamedTypeSymbol type, bool external)
        {
            var key = MethodBehaviourMap.Key(type);
            if (!_typeSection.TryGetValue(key, out var section)) return null;
            if (external) _usedTypes.Add(key);
            return section;
        }

        private (string? Section, string? Callee) UseMethod(IMethodSymbol method, bool external)
        {
            var key = MethodBehaviourMap.Key(method);
            string? callee = null;
            if (_methodSection.TryGetValue(key, out var section))
            {
                callee = key;
                if (external) _usedMethods.Add(key);
            }
            var ownerSection = (method.ReducedFrom ?? method).OriginalDefinition.ContainingType is { } owner
                ? UseType(owner, external) : null;
            return (section ?? ownerSection, callee);
        }

        /// <summary>A call from inside a corpus method body: an edge the commit verdict travels along.</summary>
        private void RecordCall(SimpleNameSyntax name, SemanticModel model, string calleeKey)
        {
            if (EnclosingMethod(name, model, ct) is not { } caller) return;
            var callerKey = MethodBehaviourMap.Key(caller);
            if (!_ownWrite.ContainsKey(callerKey) || callerKey == calleeKey) return;
            if (!_calls.TryGetValue(callerKey, out var set)) _calls[callerKey] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(calleeKey);
        }

        /// <summary>
        /// Pass 3 — the verdicts: a method is a write on its own body or when it reaches a commit. An
        /// interface or abstract method is a write when any implementation in the corpus is; with
        /// none, it keeps the shape verdict seeded in pass 1.
        /// </summary>
        public MethodBehaviourMap ToMap(IReadOnlyList<ClassifiedType> classified)
        {
            var classes = classified.Where(c => c.Type.TypeKind is TypeKind.Class or TypeKind.Struct).ToList();
            var implementations = _interfaceMethods.ToDictionary(
                i => i.Key, i => Implementations(i.Method, i.Interface, classes).ToList(), StringComparer.Ordinal);
            var reachesCommit = ReachesCommit(implementations);

            var writes = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var (key, own) in _ownWrite)
                writes[key] = own || reachesCommit.Contains(key);
            foreach (var (key, impls) in implementations)
                if (impls.Count > 0) writes[key] = impls.Any(i => writes.GetValueOrDefault(i));

            var edges = _edges
                .Select(kv => new SectionEdge(kv.Key.From, kv.Key.To, kv.Value))
                .OrderBy(e => e.From, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.To, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new MethodBehaviourMap(writes, _usedMethods, _usedTypes, edges);
        }

        /// <summary>
        /// Commits propagated along calls to a fixpoint. An interface or abstract method reaches a
        /// commit when any implementation does, decided inside the loop, so a commit travels through
        /// an interface call as it does through a direct one.
        /// </summary>
        private HashSet<string> ReachesCommit(Dictionary<string, List<string>> implementations)
        {
            var reaches = new HashSet<string>(_commits, StringComparer.Ordinal);
            bool changed = true;
            while (changed)
                changed = Spread(_calls, reaches) | Spread(implementations, reaches); // | so both spread every round
            return reaches;
        }

        /// <summary>Adds each key one of whose targets reaches a commit; true when it added any.</summary>
        private static bool Spread<T>(Dictionary<string, T> targetsByKey, HashSet<string> reaches) where T : IEnumerable<string>
        {
            bool changed = false;
            foreach (var (key, targets) in targetsByKey)
            {
                if (reaches.Contains(key) || !targets.Any(reaches.Contains)) continue;
                reaches.Add(key);
                changed = true;
            }
            return changed;
        }
    }

    /// <summary>Ordinary, non-private, non-synthesized methods: the population both the census and the rules count.</summary>
    public static IEnumerable<IMethodSymbol> CorpusMethods(INamedTypeSymbol type)
        => SourceMethods(type).Where(m => m.MethodKind == MethodKind.Ordinary && m.DeclaredAccessibility != Accessibility.Private);

    /// <summary>Written methods, including private helpers and explicit implementations, supply write evidence.</summary>
    internal static IEnumerable<IMethodSymbol> SourceMethods(INamedTypeSymbol type)
        => type.GetMembers().OfType<IMethodSymbol>()
            .Where(m => m.MethodKind is MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation
                && m.AssociatedSymbol is null && !m.IsImplicitlyDeclared && !GeneratedCode.IsGenerated(m));

    internal static IEnumerable<IMethodSymbol> ImplementedInterfaceMethods(INamedTypeSymbol type, IMethodSymbol method)
        => type.AllInterfaces.SelectMany(i => i.GetMembers()).OfType<IMethodSymbol>()
            .Where(im => SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(im), method)
                && !GeneratedCode.IsGenerated(im.OriginalDefinition));

    /// <summary>The keys of the corpus methods that implement or override <paramref name="method"/>.</summary>
    private static IEnumerable<string> Implementations(IMethodSymbol method, INamedTypeSymbol owner, List<ClassifiedType> classes)
    {
        foreach (var cls in classes)
        {
            IMethodSymbol? impl;
            if (owner.TypeKind == TypeKind.Interface)
            {
                foreach (var iface in cls.Type.AllInterfaces)
                {
                    if (!SymbolEqualityComparer.Default.Equals(iface.OriginalDefinition, owner.OriginalDefinition)) continue;
                    foreach (var candidate in iface.GetMembers(method.Name).OfType<IMethodSymbol>())
                        if (SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, method.OriginalDefinition)
                            && cls.Type.FindImplementationForInterfaceMember(candidate) is IMethodSymbol body
                            && !GeneratedCode.IsGenerated(body))
                            yield return MethodBehaviourMap.Key(body);
                }
                continue;
            }
            else
            {
                // Abstract method on a class: an override in a derived corpus class decides it.
                if (!DerivesFrom(cls.Type, owner)) continue;
                impl = cls.Type.GetMembers(method.Name).OfType<IMethodSymbol>()
                    .FirstOrDefault(o => o.OverriddenMethod is { } b && SymbolEqualityComparer.Default.Equals(b.OriginalDefinition, method.OriginalDefinition));
            }
            if (impl is not null && !GeneratedCode.IsGenerated(impl)) yield return MethodBehaviourMap.Key(impl);
        }
    }

    internal static bool IsMutatingCollectionCallName(string name) => MutatingCalls.Contains(name);

    private static readonly HashSet<string> MutatingCalls = new(StringComparer.Ordinal)
    {
        "Add", "AddRange", "Insert", "InsertRange", "Remove", "RemoveAt", "RemoveAll", "RemoveRange", "RemoveWhere",
        "Clear", "Push", "Pop", "Enqueue", "Dequeue", "TryAdd", "TryRemove", "TryDequeue", "TryPop", "TryUpdate",
        "AddOrUpdate", "GetOrAdd", "Sort", "Reverse", "UnionWith", "IntersectWith", "ExceptWith", "SymmetricExceptWith",
    };

    /// <summary>
    /// Whether a body changes state its instance holds: assigns, increments or passes by
    /// <c>ref</c>/<c>out</c> an instance field or property of <paramref name="owner"/> on <c>this</c>
    /// (or anything reached through one), or calls a mutating method (<c>Add</c>, <c>Remove</c>,
    /// <c>Clear</c>, …) on one. <c>??=</c> and <c>EnsureInitialized</c> are lazy initialization and an object or <c>with</c>
    /// initializer sets up a new object, so neither counts; nor does a static field, which in practice
    /// is a cache.
    /// </summary>
    internal static bool MutatesOwnState(SyntaxNode body, INamedTypeSymbol owner, SemanticModel model)
    {
        foreach (var node in body.DescendantNodesAndSelf())
        {
            var target = node switch
            {
                AssignmentExpressionSyntax a when !a.IsKind(SyntaxKind.CoalesceAssignmentExpression)
                    && a.Parent is not InitializerExpressionSyntax => a.Left,
                PrefixUnaryExpressionSyntax u when u.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression => u.Operand,
                PostfixUnaryExpressionSyntax u when u.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression => u.Operand,
                ArgumentSyntax { RefKindKeyword.RawKind: (int)SyntaxKind.RefKeyword or (int)SyntaxKind.OutKeyword } arg
                    when !IsLazyInitialization(arg) => arg.Expression,
                InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma } inv
                    when MutatingCalls.Contains(ma.Name.Identifier.Text) && IsMutatingInstanceCall(inv, ma, model) => ma.Expression,
                _ => null
            };
            if (target is not null && ReachesOwnState(target, owner, model)) return true;
        }
        return false;
    }

    /// <summary>
    /// Filters out pure methods that share a name with <see cref="MutatingCalls"/> — e.g.
    /// <c>Enumerable.Reverse()</c>, <c>ImmutableList&lt;T&gt;.Add(...)</c>, <c>string.Insert</c>, or
    /// <c>DateTime.Add</c> — so reads on instance fields are not misclassified as mutations.
    /// </summary>
    private static bool IsMutatingInstanceCall(
        InvocationExpressionSyntax invocation, MemberAccessExpressionSyntax memberAccess, SemanticModel model)
    {
        var method = model.GetSymbolInfo(invocation).Symbol as IMethodSymbol
            ?? model.GetSymbolInfo(memberAccess).Symbol as IMethodSymbol;
        if (method is null) return true;

        var containing = method.ContainingType;
        if (containing is null) return true;

        if (containing.SpecialType is SpecialType.System_String or SpecialType.System_DateTime or SpecialType.System_Decimal)
            return false;

        var ns = containing.ContainingNamespace?.ToDisplayString();
        if (ns == "System.Linq")
            return false;

        if (ns == "System.Collections.Immutable" && containing.Name != "Builder")
            return false;

        if (ns == "System" && containing.Name is "DateTimeOffset" or "TimeSpan" or "DateOnly" or "TimeOnly" or "String")
            return false;

        return true;
    }

    /// <summary><c>LazyInitializer.EnsureInitialized(ref _field, …)</c>: the <c>??=</c> of thread-safe code.</summary>
    private static bool IsLazyInitialization(ArgumentSyntax arg)
        => arg.Parent?.Parent is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "EnsureInitialized" } };

    /// <summary>
    /// Whether an expression is rooted in an instance field or property of <paramref name="owner"/>
    /// read off <c>this</c>, explicitly or not: <c>_items</c>, <c>this.Count</c>, <c>_order.Lines[0]</c>.
    /// The same member read off another instance (<c>other.Count</c>) is that instance's state.
    /// </summary>
    private static bool ReachesOwnState(ExpressionSyntax expression, INamedTypeSymbol owner, SemanticModel model)
    {
        for (var e = expression; ;)
        {
            switch (e)
            {
                case IdentifierNameSyntax id:
                    return IsOwnInstanceMember(model.GetSymbolInfo(id).Symbol, owner);
                case MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } ma:
                    return IsOwnInstanceMember(model.GetSymbolInfo(ma).Symbol, owner);
                case MemberAccessExpressionSyntax ma:
                    e = ma.Expression;
                    break;
                case ElementAccessExpressionSyntax ea:
                    e = ea.Expression;
                    break;
                case ParenthesizedExpressionSyntax p:
                    e = p.Expression;
                    break;
                default:
                    return false;
            }
        }
    }

    private static bool IsOwnInstanceMember(ISymbol? symbol, INamedTypeSymbol owner)
        => symbol is IFieldSymbol { IsConst: false, IsStatic: false } or IPropertySymbol { IsIndexer: false, IsStatic: false }
           && SymbolEqualityComparer.Default.Equals(symbol.ContainingType.OriginalDefinition, owner.OriginalDefinition);

    /// <summary>
    /// A body that only checks and throws: at least one guard clause (<c>if (…) throw …;</c>), throw
    /// statement or <c>ThrowIf…</c> helper call, beside nothing but local declarations, calling no
    /// method the solution declares. It returns nothing because it has nothing to return, not
    /// because it changes anything, so the command shape does not make it a write. Throwing is not
    /// writing. An empty body checks nothing and is not a guard.
    /// </summary>
    internal static bool IsPureGuard(BaseMethodDeclarationSyntax syntax, SemanticModel model)
    {
        static bool Throws(StatementSyntax s) => s is ThrowStatementSyntax
            || s is BlockSyntax { Statements: [ThrowStatementSyntax] };
        static bool ThrowHelper(ExpressionSyntax e) => e is InvocationExpressionSyntax inv
            && (inv.Expression switch { MemberAccessExpressionSyntax ma => ma.Name.Identifier.Text, IdentifierNameSyntax id => id.Identifier.Text, _ => "" })
                .StartsWith("ThrowIf", StringComparison.Ordinal);
        static bool GuardStatement(StatementSyntax s) => s switch
        {
            ThrowStatementSyntax or LocalDeclarationStatementSyntax or ReturnStatementSyntax { Expression: null } => true,
            IfStatementSyntax { Else: null } ifs => Throws(ifs.Statement),
            ExpressionStatementSyntax es => ThrowHelper(es.Expression),
            _ => false
        };

        SyntaxNode? body = syntax.Body;
        bool shape = syntax.Body is { } block
            ? block.Statements.All(GuardStatement) && block.Statements.Any(st => st is not (LocalDeclarationStatementSyntax or ReturnStatementSyntax))
            : syntax.ExpressionBody?.Expression is { } arrow && (arrow is ThrowExpressionSyntax || ThrowHelper(arrow));
        if (!shape) return false;
        body ??= syntax.ExpressionBody!;
        if (body.DescendantNodes().Any(n => n is AssignmentExpressionSyntax
            || n is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PreIncrementExpression or (int)SyntaxKind.PreDecrementExpression }
            || n is PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PostIncrementExpression or (int)SyntaxKind.PostDecrementExpression }))
            return false;

        foreach (var inv in body.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (inv.Expression is MemberAccessExpressionSyntax ma
                && MutatingCalls.Contains(ma.Name.Identifier.Text)
                && IsMutatingInstanceCall(inv, ma, model))
                return false;
            if (model.GetSymbolInfo(inv).Symbol is IMethodSymbol m)
            {
                if ((m.ReducedFrom ?? m).Locations.Any(l => l.IsInSource)) return false;
                if (m.ReturnsVoid && !ThrowHelper(inv)) return false;
            }
        }
        return true;
    }

    private static IMethodSymbol? EnclosingMethod(SyntaxNode node, SemanticModel model, CancellationToken ct)
    {
        for (var n = node.Parent; n is not null; n = n.Parent)
        {
            if (n is BaseMethodDeclarationSyntax decl)
                return model.GetDeclaredSymbol(decl, ct) as IMethodSymbol;
            if (n is TypeDeclarationSyntax) return null;
        }
        return null;
    }

    private static bool DerivesFrom(INamedTypeSymbol type, INamedTypeSymbol baseType)
    {
        for (var t = type.BaseType; t is not null; t = t.BaseType)
            if (SymbolEqualityComparer.Default.Equals(t.OriginalDefinition, baseType.OriginalDefinition)) return true;
        return false;
    }
}
