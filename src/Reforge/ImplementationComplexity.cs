using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reforge;

/// <summary>
/// Which scoring axis a rule belongs to. The surface axis (durable public surface,
/// dependency use, return shape) and the implementation-shape axis (implementation
/// cost of what hides behind that surface) are kept as <b>separate scalars</b> on
/// purpose. They are never summed into a single number that a refactoring loop is
/// allowed to optimize — that would let the loop trade surface for complexity and
/// still "improve" the net. The combined total is informational only; the real
/// signal is the per-axis Pareto comparison in <see cref="SurfaceScoreBaseline"/>.
/// </summary>
public static class SurfaceScoreRuleGroups
{
    public static readonly IReadOnlySet<string> ImplementationShape = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "methodComplexity",
        "methodCount",
        "actionDispatcher",
        "mutationModeParameter",
        "flagsControlFlow",
        "sectionSize",
        "classSize"
    };

    public static bool IsImplementationShape(string rule) => ImplementationShape.Contains(rule);
}

/// <summary>
/// A cognitive-complexity reading: the total, and how much of it sits inside a nested function
/// declared at the member's own top level (with that function's line, or 0 when there is none).
/// </summary>
public readonly record struct CognitiveScore(int Score, int NestedScore, int NestedLine)
{
    /// <summary>
    /// Whether the nested function holds most of the score, i.e. whether pointing a reader at the
    /// member's signature would point them away from the code. A strict majority, so a member with
    /// its complexity spread across several lambdas still reports against the member.
    /// </summary>
    public bool NestedDominates => NestedLine > 0 && NestedScore * 2 > Score;
}

/// <summary>
/// Syntax-level implementation-complexity analysis. All methods are pure functions
/// over Roslyn syntax/symbol input — no workspace state — so they're directly unit
/// testable. The engine calls these once per method/class and turns the raw counts
/// into points via the configured weights.
/// </summary>
public static class ImplementationComplexity
{
    // ---------------- Size signals ----------------

    /// <summary>Non-blank source lines spanned by a syntax node (method declaration, class declaration, …).</summary>
    public static int NonBlankLines(SyntaxNode node)
    {
        var text = node.GetText();
        int n = 0;
        foreach (var line in text.Lines)
        {
            var s = line.ToString();
            if (!string.IsNullOrWhiteSpace(s)) n++;
        }
        return n;
    }

    // ---------------- Cognitive complexity (SonarSource) ----------------

    /// <summary>
    /// SonarSource Cognitive Complexity over a method body. Folds nesting into branch
    /// cost (a branch N levels deep costs 1+N), treats <c>else</c>/<c>else if</c> as a
    /// flat +1 with no nesting penalty, and leaves a single early-return guard cheap
    /// (just +1, no nesting). One metric replaces separate branch-count and
    /// nesting-depth knobs and gives an established baseline that's harder to game.
    /// </summary>
    public static int Cognitive(BaseMethodDeclarationSyntax method) => CognitiveDetail(method).Score;

    /// <summary>
    /// <see cref="Cognitive"/> plus where the score actually sits: <see cref="CognitiveScore.NestedScore"/>
    /// is the share accrued inside the heaviest nested function declared at the member's own top
    /// level, and <see cref="CognitiveScore.NestedLine"/> is that function's line.
    /// </summary>
    /// <remarks>
    /// Reported because a member whose entire body is a delegate — an action handler, a
    /// <c>SetAction</c> callback, a registration lambda — carries all of its complexity in a node
    /// with no name and no declaration line of its own, and naming the enclosing method sends a
    /// reader to a signature the code is not in.
    /// </remarks>
    public static CognitiveScore CognitiveDetail(BaseMethodDeclarationSyntax method)
        => method.Body is { } block ? CognitiveOf(block)
            : method.ExpressionBody is { } arrow ? CognitiveOf(arrow)
            : new CognitiveScore(0, 0, 0);

    /// <summary>
    /// Cognitive complexity of one piece of code walked from its own root: a block body, an arrow
    /// body, or an initializer expression. What a method, an accessor and a delegate-valued field
    /// have in common, so all three are measured the same way.
    /// </summary>
    internal static CognitiveScore CognitiveOf(SyntaxNode code)
    {
        var w = new CognitiveWalker();
        switch (code)
        {
            case BlockSyntax block: w.VisitChildren(block, 0); break;
            case ArrowExpressionClauseSyntax arrow: w.Visit(arrow.Expression, 0); break;
            default: w.Visit(code, 0); break;
        }
        return new CognitiveScore(w.Score, w.TopNestedScore, w.TopNestedLine);
    }

    /// <summary>
    /// Cognitive complexity of <paramref name="code"/> walked as if it sat at <paramref name="nesting"/>,
    /// each node visited the way its parent visits it.
    /// </summary>
    internal static int CognitiveAt(IEnumerable<SyntaxNode> code, int nesting)
    {
        var w = new CognitiveWalker();
        foreach (var node in code) w.Visit(node, nesting);
        return w.Score;
    }

    private sealed class CognitiveWalker
    {
        public int Score;
        /// <summary>Points accrued inside the heaviest top-level nested function, and its line.</summary>
        public int TopNestedScore;
        public int TopNestedLine;
        /// <summary>
        /// Whether the walk is currently inside a nested function. Saved and restored around each
        /// one, so it reflects the path to the current node rather than how many have been seen.
        /// </summary>
        private bool _inNestedFunction;
        /// <summary>Logical operators already counted as part of an enclosing run, so none is counted twice.</summary>
        private readonly HashSet<SyntaxNode> _countedLogical = new();

        public void VisitChildren(SyntaxNode node, int nesting)
        {
            foreach (var child in node.ChildNodes())
                Visit(child, nesting);
        }

        public void Visit(SyntaxNode node, int nesting)
        {
            switch (node)
            {
                case IfStatementSyntax ifs:
                    VisitIf(ifs, nesting);
                    return;
                case ForStatementSyntax or ForEachStatementSyntax or ForEachVariableStatementSyntax
                     or WhileStatementSyntax or DoStatementSyntax:
                    Score += 1 + nesting;
                    CountLogical(GetLoopCondition(node));
                    VisitChildren(node, nesting + 1);
                    return;
                case SwitchStatementSyntax sw:
                    Score += 1 + nesting;
                    foreach (var section in sw.Sections)
                        foreach (var st in section.Statements)
                            Visit(st, nesting + 1);
                    return;
                case SwitchExpressionSyntax swe:
                    Score += 1 + nesting;
                    foreach (var arm in swe.Arms)
                        Visit(arm.Expression, nesting + 1);
                    return;
                case TryStatementSyntax t:
                    Visit(t.Block, nesting);
                    foreach (var c in t.Catches)
                    {
                        Score += 1 + nesting;
                        Visit(c.Block, nesting + 1);
                    }
                    if (t.Finally is { } f) Visit(f.Block, nesting);
                    return;
                case ConditionalExpressionSyntax cond:
                    Score += 1 + nesting;
                    CountLogical(cond.Condition);
                    Visit(cond.WhenTrue, nesting + 1);
                    Visit(cond.WhenFalse, nesting + 1);
                    return;
                case BinaryExpressionSyntax logical
                    when logical.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression
                         && !_countedLogical.Contains(logical):
                    // Wherever the expression sits: naming a condition as a local, returning it or
                    // passing it as an argument does not make its operators cheaper to read.
                    CountLogical(logical);
                    VisitChildren(node, nesting);
                    return;
                case InitializerExpressionSyntax init when TableArms(init) is { Count: >= 2 } arms:
                {
                    // A table of delegates is a switch written as data: the initializer is the
                    // branch and each delegate an arm, so each body sits one level in, as a switch
                    // arm's statements do. Otherwise moving the arms into lambdas would shed every
                    // nesting increment they carry.
                    Score += 1 + nesting;
                    bool wasInNested = _inNestedFunction;
                    foreach (var child in init.ChildNodes())
                    {
                        if (child is AssignmentExpressionSyntax { Left: ImplicitElementAccessSyntax } a) Visit(a.Left, nesting);
                        foreach (var n in TableElement(child))
                        {
                            if (!arms.Contains(n)) { Visit(n, nesting); continue; }
                            _inNestedFunction = true;
                            VisitChildren(n, nesting + 1);
                            _inNestedFunction = wasInNested;
                        }
                    }
                    return;
                }
                case ParenthesizedLambdaExpressionSyntax or SimpleLambdaExpressionSyntax
                     or AnonymousMethodExpressionSyntax or LocalFunctionStatementSyntax:
                {
                    // A nested function increases the structural nesting of its body only when it
                    // sits inside enclosing structure of its own. At the member's own top level
                    // there is no increment-bearing node between it and its member, so the level
                    // would be charged for the shape of an API rather than for anything a reader
                    // has to hold: `command.SetAction(async (parse, ct) => { ... })` puts an entire
                    // member body one level down for no structural reason, and every branch inside
                    // it then costs 1 more than the same code written as a method body.
                    //
                    // "At the member's own top level" needs both halves. `nesting == 0` alone is
                    // not enough once the exemption is granted: the exempt body is walked at 0, so
                    // a lambda declared INSIDE it would see 0 as well and take the exemption a
                    // second time — a LINQ lambda inside a SetAction callback would then score its
                    // branches at member depth, though it is genuinely two functions deep. Tracking
                    // "already inside a nested function" separately from the nesting value keeps
                    // the exemption to the outermost one, while still granting it to each of
                    // several sibling top-level lambdas.
                    bool wasInNested = _inNestedFunction;
                    int inner = (nesting == 0 && !wasInNested) ? 0 : nesting + 1;
                    int before = Score;
                    _inNestedFunction = true;
                    VisitChildren(node, inner);
                    _inNestedFunction = wasInNested;
                    // Attribution (issue #31 3a): remember the heaviest nested function at the
                    // member's own top level, so a caller can point at the code instead of at a
                    // signature the complexity is not in.
                    if (nesting == 0 && !wasInNested && Score - before > TopNestedScore)
                    {
                        TopNestedScore = Score - before;
                        TopNestedLine = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    }
                    return;
                }
            }
            VisitChildren(node, nesting);
        }

        private void VisitIf(IfStatementSyntax ifs, int nesting)
        {
            Score += 1 + nesting;
            CountLogical(ifs.Condition);
            VisitChildren(ifs.Statement, nesting + 1);
            VisitElse(ifs.Else, nesting);
        }

        private void VisitElse(ElseClauseSyntax? els, int nesting)
        {
            if (els is null) return;
            if (els.Statement is IfStatementSyntax elseIf)
            {
                Score += 1; // else-if: structural increment, no nesting penalty
                CountLogical(elseIf.Condition);
                VisitChildren(elseIf.Statement, nesting + 1);
                VisitElse(elseIf.Else, nesting);
            }
            else
            {
                Score += 1; // plain else
                VisitChildren(els.Statement, nesting + 1);
            }
        }

        private void CountLogical(SyntaxNode? condition)
        {
            if (condition is null) return;
            // +1 per maximal run of the same logical operator (&&/||). Switching operator
            // type starts a new run.
            SyntaxKind? prev = null;
            foreach (var bin in condition.DescendantNodesAndSelf().OfType<BinaryExpressionSyntax>())
            {
                var k = bin.Kind();
                if (k is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression)
                {
                    if (!_countedLogical.Add(bin)) continue;
                    if (prev != k) { Score += 1; prev = k; }
                }
            }
        }

        private static SyntaxNode? GetLoopCondition(SyntaxNode loop) => loop switch
        {
            ForStatementSyntax f => f.Condition,
            WhileStatementSyntax w => w.Condition,
            DoStatementSyntax d => d.Condition,
            _ => null
        };
    }

    /// <summary>
    /// The delegates in a collection, array or indexer initializer that are its elements' values:
    /// <c>{ a, b }</c>, <c>{ { key, a } }</c> and <c>{ [key] = a }</c>.
    /// </summary>
    private static HashSet<SyntaxNode> TableArms(InitializerExpressionSyntax init)
        => init.ChildNodes().SelectMany(TableElement).Where(n => n is AnonymousFunctionExpressionSyntax).ToHashSet();

    private static IEnumerable<SyntaxNode> TableElement(SyntaxNode element) => element switch
    {
        AssignmentExpressionSyntax { Left: ImplicitElementAccessSyntax } a => new[] { a.Right },
        InitializerExpressionSyntax { RawKind: (int)SyntaxKind.ComplexElementInitializerExpression } pair => pair.Expressions,
        _ => new[] { element }
    };

    // ---------------- Cyclomatic complexity ----------------

    /// <summary>
    /// McCabe cyclomatic complexity over a method body: one plus every independent branch
    /// (conditionals, loops, catch clauses, switch arms, and the short-circuiting operators).
    /// Flat where <see cref="Cognitive"/> is nesting-weighted, and the metric <c>snapshot</c>
    /// has always recorded — kept here so the history series and the per-section metrics are
    /// the same number computed once.
    /// </summary>
    public static int Cyclomatic(SyntaxNode methodBody)
    {
        int complexity = 1;
        foreach (var node in methodBody.DescendantNodes())
        {
            complexity += node switch
            {
                IfStatementSyntax => 1,
                ElseClauseSyntax { Statement: IfStatementSyntax } => 0,
                CaseSwitchLabelSyntax => 1,
                CasePatternSwitchLabelSyntax => 1,
                SwitchExpressionArmSyntax => 1,
                ConditionalExpressionSyntax => 1,
                ForStatementSyntax => 1,
                // CommonForEachStatementSyntax, not ForEachStatementSyntax: a deconstructing
                // `foreach (var (k, v) in xs)` parses as ForEachVariableStatementSyntax, a sibling
                // rather than a subtype, and matching only the latter silently undercounts it. The
                // cognitive walker has always handled both.
                CommonForEachStatementSyntax => 1,
                WhileStatementSyntax => 1,
                DoStatementSyntax => 1,
                CatchClauseSyntax => 1,
                BinaryExpressionSyntax b when b.IsKind(SyntaxKind.LogicalAndExpression) => 1,
                BinaryExpressionSyntax b when b.IsKind(SyntaxKind.LogicalOrExpression) => 1,
                BinaryExpressionSyntax b when b.IsKind(SyntaxKind.CoalesceExpression) => 1,
                ConditionalAccessExpressionSyntax => 1,
                _ => 0
            };
        }
        return complexity;
    }

    /// <summary>
    /// <see cref="Cyclomatic(SyntaxNode)"/> over a declaration's body — block or expression-bodied.
    /// Returns 0 for a bodyless declaration (abstract, interface, partial definition): those carry
    /// no implementation, and folding a 1 in for each would drag every distribution toward 1.
    /// </summary>
    public static int Cyclomatic(BaseMethodDeclarationSyntax method)
    {
        SyntaxNode? body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
        return body is null ? 0 : Cyclomatic(body);
    }

    // ---------------- Behavioral read vs mutation ----------------

    private static readonly string[] QueryVerbs =
    {
        "Get", "Find", "Query", "List", "Search", "Read", "Load", "Fetch", "Count", "Exists", "Lookup", "Has"
    };

    /// <summary>
    /// True when the method observably mutates persistent state. Decided behaviorally,
    /// not by the parameter's type name: a body that calls SaveChanges / DbSet
    /// Add-Update-Remove, or a command-shaped method that returns no data, is a
    /// mutation; a query-verb method that returns data and writes nothing is a read.
    /// This is what makes the read-shape exemption rename-proof — calling a parameter
    /// <c>FooQuery</c> instead of <c>FooAction</c> changes nothing.
    /// </summary>
    public static bool IsMutation(IMethodSymbol method, BaseMethodDeclarationSyntax? syntax)
    {
        if (syntax is not null && CommitsPersistentWrite((SyntaxNode?)syntax.Body ?? syntax.ExpressionBody?.Expression))
            return true;

        bool returnsData = ReturnsData(method);
        var bare = StripAsync(method.Name);
        if (returnsData && QueryVerbs.Any(v => bare.StartsWith(v, StringComparison.Ordinal)))
            return false; // clearly a read
        if (!returnsData)
            return true; // command shape (void / non-generic Task) with no read signal
        return false; // returns data, no write calls -> treat as read
    }

    /// <summary>
    /// Whether a body contains a persistence-commit call — the one <b>definitive</b> write signal, as
    /// opposed to the command-shape heuristic, which catches mutations that do not commit in-body.
    /// Exposed separately because not every write-capable
    /// member is a <c>BaseMethodDeclarationSyntax</c>: a property getter's declaration is an
    /// <c>AccessorDeclarationSyntax</c> or an arrow clause on the property itself, and the shape
    /// heuristic is meaningless for an accessor anyway (a getter returns data by definition).
    /// </summary>
    public static bool CommitsPersistentWrite(SyntaxNode? body)
    {
        if (body is null) return false;
        foreach (var inv in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            var name = InvokedName(inv);
            if (name is not null && WriteVocabulary.IsImplementationComplexityWriteCall(name))
                return true;
        }
        return false;
    }

    public static bool IsRead(IMethodSymbol method, BaseMethodDeclarationSyntax? syntax)
        => !IsMutation(method, syntax);

    private static bool ReturnsData(IMethodSymbol m)
    {
        var t = m.ReturnType;
        if (t.SpecialType == SpecialType.System_Void) return false;
        if (t is INamedTypeSymbol n)
        {
            var od = n.OriginalDefinition.ToDisplayString();
            if (od is "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask") return false;
            if (od is "System.Threading.Tasks.Task<TResult>" or "System.Threading.Tasks.ValueTask<TResult>")
                return n.TypeArguments[0].SpecialType != SpecialType.System_Void;
        }
        return true;
    }

    private static string StripAsync(string name)
        => name.EndsWith("Async", StringComparison.Ordinal) && name.Length > 5
            ? name[..^5]
            : name;

    // ---------------- Selector dispatch (hidden operations) ----------------

    /// <summary>
    /// A selector branch's verdict. <see cref="ArmCount"/> is how many arms are operations of their
    /// own; <see cref="InlineArms"/> how many of those hold their work in place rather than calling
    /// a method of their own; <see cref="NestingRelief"/> how much cognitive complexity the arms
    /// carry only because they sit inside the branch (what they would shed as methods).
    /// </summary>
    public readonly record struct DispatcherAnalysis(bool Fires, int ArmCount, int InlineArms = 0, int NestingRelief = 0);

    private static readonly HashSet<string> DispatchParamNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "action", "mode", "operation", "command", "scope", "flags", "options", "kind", "type"
    };

    private static readonly string[] DispatchTypeSuffixes = { "Action", "Mode", "Operation", "Scope", "Flags", "Kind" };

    private sealed record Arm(IReadOnlyList<SyntaxNode> Code, int Nesting);

    /// <summary>
    /// Finds the operations a method hides behind a selector (see <see cref="SelectorSet"/>): a switch,
    /// switch expression or if/else chain on it, or a table of delegates indexed by it, whose
    /// delegates are the arms. The arms are judged by what they do, never by how they are written, so
    /// arms pasted inline, arms that call one private method each and arms held in a table read the same.
    /// <para>An arm is an operation of its own when it calls a solution method no other arm calls,
    /// touches state of the method's type that no other arm touches, or writes that state (or commits
    /// a persistent write). Arms that only project values the method computed before branching, or
    /// that differ only by LINQ or BCL calls, share their work and are not separate operations. An
    /// <c>if</c> on the selector whose body always leaves the method has the rest of the block as its
    /// other arm.</para>
    /// </summary>
    public static DispatcherAnalysis AnalyzeDispatcher(IMethodSymbol method, BaseMethodDeclarationSyntax syntax,
        SemanticModel model)
    {
        SyntaxNode? body = (SyntaxNode?)syntax.Body ?? syntax.ExpressionBody?.Expression;
        if (body is null) return default;

        var selectors = SelectorSet.Of(method, body, model);
        if (selectors.IsEmpty) return default;

        DispatcherAnalysis best = default;
        foreach (var sw in body.DescendantNodesAndSelf().OfType<SwitchStatementSyntax>())
        {
            if (!selectors.IsReferencedIn(sw.Expression)) continue;
            int n = NestingOf(sw, body) + 1;
            best = Better(best, Evaluate(sw.Sections.Select(s => new Arm(s.Statements.ToList<SyntaxNode>(), n)).ToList(), method, model));
        }

        foreach (var swe in body.DescendantNodesAndSelf().OfType<SwitchExpressionSyntax>())
        {
            if (!selectors.IsReferencedIn(swe.GoverningExpression)) continue;
            int n = NestingOf(swe, body) + 1;
            best = Better(best, Evaluate(swe.Arms.Select(a => new Arm(new[] { a.Expression }, n)).ToList(), method, model));
        }

        foreach (var ifs in body.DescendantNodesAndSelf().OfType<IfStatementSyntax>())
        {
            if (ifs.Parent is ElseClauseSyntax) continue; // only chain heads
            if (!selectors.IsReferencedIn(ifs.Condition)) continue;

            int n = NestingOf(ifs, body);
            var arms = new List<Arm>();
            IfStatementSyntax? cur = ifs;
            while (cur is not null)
            {
                if (!selectors.IsReferencedIn(cur.Condition)) break;
                arms.Add(new Arm(cur.Statement.ChildNodes().ToList(), n + 1));
                if (cur.Else?.Statement is IfStatementSyntax next) { cur = next; continue; }
                if (cur.Else is { } tail) arms.Add(new Arm(tail.Statement.ChildNodes().ToList(), n + 1));
                else if (Exits(cur.Statement) && ifs.Parent is BlockSyntax block)
                    arms.Add(new Arm(block.Statements.SkipWhile(s => s != ifs).Skip(1).ToList<SyntaxNode>(), n));
                cur = null;
            }
            best = Better(best, Evaluate(arms, method, model));
        }

        foreach (var access in body.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>())
        {
            if (!selectors.IsReferencedIn(access.ArgumentList)) continue;
            if (DelegateTable(access.Expression, body, model) is not { } table) continue;
            if (SemanticModelFor(table.Initializer.SyntaxTree, model.Compilation) is not { } tableModel) continue;
            var arms = TableArms(table.Initializer)
                .Select(a => new Arm(a.ChildNodes().ToList(), table.Nesting + 1))
                .ToList();
            best = Better(best, Evaluate(arms, method, tableModel));
        }

        return best;
    }

    /// <summary>
    /// Resolves a semantic model for <paramref name="tree"/> from <paramref name="compilation"/> or
    /// any source project reachable through its <see cref="CompilationReference"/> graph. Returns
    /// <c>null</c> if the tree does not belong to any reachable compilation.
    /// </summary>
    private static SemanticModel? SemanticModelFor(SyntaxTree tree, Compilation compilation)
    {
        if (compilation.ContainsSyntaxTree(tree))
            return compilation.GetSemanticModel(tree);

        var seen = new HashSet<Compilation> { compilation };
        var queue = new Queue<Compilation>();
        queue.Enqueue(compilation);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var reference in current.References)
            {
                if (reference is not CompilationReference cr || !seen.Add(cr.Compilation)) continue;
                if (cr.Compilation.ContainsSyntaxTree(tree))
                    return cr.Compilation.GetSemanticModel(tree);
                queue.Enqueue(cr.Compilation);
            }
        }
        return null;
    }

    /// <summary>
    /// The initializer of the table of delegates <paramref name="table"/> names — a field, property
    /// or local initialized with a collection, dictionary or array of lambdas — and the nesting its
    /// elements sit at: a table written in the method body is nested where it is written, one held
    /// by a member is a declaration of its own.
    /// </summary>
    private static (InitializerExpressionSyntax Initializer, int Nesting)? DelegateTable(
        ExpressionSyntax table, SyntaxNode body, SemanticModel model)
    {
        var symbol = model.GetSymbolInfo(table).Symbol;
        if (DelegateTableInitializer(symbol) is not { } init) return null;
        return (init, init.SyntaxTree == body.SyntaxTree && body.Span.Contains(init.Span) ? NestingOf(init, body) : 0);
    }

    private static bool IsDelegateTableSymbol(ISymbol? symbol) => DelegateTableInitializer(symbol) is not null;

    private static InitializerExpressionSyntax? DelegateTableInitializer(ISymbol? symbol)
    {
        if (symbol is not (IFieldSymbol or IPropertySymbol or ILocalSymbol)) return null;
        foreach (var r in symbol.DeclaringSyntaxReferences)
        {
            var value = r.GetSyntax() switch
            {
                VariableDeclaratorSyntax v => v.Initializer?.Value,
                PropertyDeclarationSyntax p => p.Initializer?.Value ?? p.ExpressionBody?.Expression,
                _ => null
            };
            var init = value switch
            {
                BaseObjectCreationExpressionSyntax oc => oc.Initializer,
                ArrayCreationExpressionSyntax ac => ac.Initializer,
                ImplicitArrayCreationExpressionSyntax iac => iac.Initializer,
                InitializerExpressionSyntax i => i,
                _ => null
            };
            if (init is not null && TableArms(init).Count >= 2) return init;
        }
        return null;
    }

    private static DispatcherAnalysis Better(DispatcherAnalysis a, DispatcherAnalysis b)
        => b.ArmCount > a.ArmCount ? b : a;

    private static DispatcherAnalysis Evaluate(List<Arm> arms, IMethodSymbol method, SemanticModel model)
    {
        if (arms.Count < 2) return default;
        var facts = arms.Select(a => ArmFacts.Of(a.Code, method.ContainingType, model)).ToList();
        var calls = new Dictionary<IMethodSymbol, int>(SymbolEqualityComparer.Default);
        var touches = new Dictionary<ISymbol, int>(SymbolEqualityComparer.Default);
        foreach (var f in facts)
        {
            foreach (var m in f.Calls) calls[m] = calls.GetValueOrDefault(m) + 1;
            foreach (var s in f.State) touches[s] = touches.GetValueOrDefault(s) + 1;
        }

        int own = 0, inline = 0, relief = 0;
        for (int i = 0; i < arms.Count; i++)
        {
            var f = facts[i];
            bool delegated = f.Calls.Any(m => calls[m] == 1);
            if (!delegated && !f.Writes && !f.State.Any(s => touches[s] == 1)) continue;
            own++;
            if (!delegated) inline++;
            relief += CognitiveAt(arms[i].Code, arms[i].Nesting) - CognitiveAt(arms[i].Code, 0);
        }
        return own >= 2 ? new DispatcherAnalysis(true, own, inline, relief) : default;
    }

    /// <summary>What one arm calls and which state of the method's own type it reads or writes.</summary>
    private sealed record ArmFacts(HashSet<IMethodSymbol> Calls, HashSet<ISymbol> State, bool Writes)
    {
        public static ArmFacts Of(IReadOnlyList<SyntaxNode> code, INamedTypeSymbol owner, SemanticModel model)
        {
            var calls = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            var state = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            bool writes = false;
            foreach (var node in code.SelectMany(c => c.DescendantNodesAndSelf()))
            {
                if (node is InvocationExpressionSyntax inv && SolutionMethod(inv, model) is { } m) calls.Add(m);
                if (node is not SimpleNameSyntax name || !IsOwnState(model.GetSymbolInfo(name).Symbol, owner, out var s)) continue;
                state.Add(s);
                writes |= IsWriteTarget(name);
            }
            writes |= code.Any(CommitsPersistentWrite);
            return new ArmFacts(calls, state, writes);
        }

        private static bool IsOwnState(ISymbol? symbol, INamedTypeSymbol owner, out ISymbol state)
        {
            state = symbol?.OriginalDefinition!;
            if (symbol is IFieldSymbol { IsConst: true }) return false;
            if (symbol is not (IFieldSymbol or IPropertySymbol or IEventSymbol)) return false;
            for (INamedTypeSymbol? t = owner.OriginalDefinition; t is not null; t = t.BaseType?.OriginalDefinition)
                if (SymbolEqualityComparer.Default.Equals(t, symbol.ContainingType.OriginalDefinition)) return true;
            return false;
        }

        private static bool IsWriteTarget(SimpleNameSyntax name)
        {
            SyntaxNode target = name.Parent is MemberAccessExpressionSyntax ma && ma.Name == name ? ma : name;
            return target.Parent switch
            {
                AssignmentExpressionSyntax a => a.Left == target,
                PrefixUnaryExpressionSyntax u => u.IsKind(SyntaxKind.PreIncrementExpression) || u.IsKind(SyntaxKind.PreDecrementExpression),
                PostfixUnaryExpressionSyntax => true,
                _ => false
            };
        }
    }

    /// <summary>
    /// The invoked method when the solution declares it in source. An override counts only when the
    /// method it overrides is the solution's too, so a ToString override does not make every
    /// ToString call one.
    /// </summary>
    private static IMethodSymbol? SolutionMethod(InvocationExpressionSyntax inv, SemanticModel model)
    {
        if (model.GetSymbolInfo(inv).Symbol is not IMethodSymbol m) return null;
        m = (m.ReducedFrom ?? m).OriginalDefinition;
        if (m.MethodKind is not (MethodKind.Ordinary or MethodKind.LocalFunction)) return null;
        var root = m;
        while (root.OverriddenMethod is { } o) root = o.OriginalDefinition;
        return root.Locations.Any(l => l.IsInSource) ? m : null;
    }

    /// <summary>Whether a statement always leaves the method: a return or throw, last in its block.</summary>
    private static bool Exits(StatementSyntax s) => s switch
    {
        ReturnStatementSyntax or ThrowStatementSyntax => true,
        BlockSyntax b => b.Statements.LastOrDefault() is { } last && Exits(last),
        _ => false
    };

    /// <summary>
    /// The nesting level the cognitive walk reaches <paramref name="node"/> at, counted the way
    /// <c>CognitiveWalker</c> counts it: if, else, loop, switch section and arm, catch and the
    /// branches of a conditional each add one, and a nested function adds one unless it is the
    /// outermost and sits at the member's own top level.
    /// </summary>
    private static int NestingOf(SyntaxNode node, SyntaxNode body)
    {
        var path = new List<SyntaxNode>();
        for (var n = node; n is not null && n != body; n = n.Parent) path.Add(n);
        path.Reverse();
        int nesting = 0;
        bool inNested = false;
        for (int i = 0; i + 1 < path.Count; i++)
        {
            var (a, c) = (path[i], path[i + 1]);
            switch (a)
            {
                case IfStatementSyntax ifs when c == ifs.Statement:
                case ElseClauseSyntax els when els.Statement is not IfStatementSyntax:
                case ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax
                    when c is StatementSyntax:
                case SwitchSectionSyntax or CatchClauseSyntax:
                case SwitchExpressionArmSyntax arm when c == arm.Expression:
                case ConditionalExpressionSyntax cond when c != cond.Condition:
                    nesting++;
                    break;
                case AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax:
                    if (nesting != 0 || inNested) nesting++;
                    inNested = true;
                    break;
            }
        }
        return nesting;
    }

    // ---------------- Flags-driven control flow ----------------

    /// <summary>
    /// Counts HasFlag calls and bitwise-AND tests against a <c>[Flags]</c> enum parameter.
    /// The caller suppresses the resulting penalty for read methods (behavioral gate); a
    /// flags enum steering a read projection is fine, steering a mutation is the smell.
    /// </summary>
    public static int FlagsTestCount(IMethodSymbol method, BaseMethodDeclarationSyntax syntax)
    {
        var flagParams = method.Parameters
            .Where(p => IsFlagsEnum(p.Type))
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);
        if (flagParams.Count == 0) return 0;

        SyntaxNode? body = (SyntaxNode?)syntax.Body ?? syntax.ExpressionBody?.Expression;
        if (body is null) return 0;

        int count = 0;
        foreach (var inv in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            if (inv.Expression is MemberAccessExpressionSyntax ma
                && ma.Name.Identifier.Text == "HasFlag"
                && ReferencesParam(ma.Expression, flagParams))
                count++;
        }
        foreach (var bin in body.DescendantNodesAndSelf().OfType<BinaryExpressionSyntax>())
        {
            if (bin.Kind() == SyntaxKind.BitwiseAndExpression && ReferencesParam(bin, flagParams))
                count++;
        }
        return count;
    }

    // ---------------- Shared helpers ----------------

    // Read/query "shape" enums steer projection, not mutation, so a write carrying one is not
    // charged as a mode parameter. A selector's arms are judged by what they do whatever its type is
    // called (see AnalyzeDispatcher). Note QueryFlags ends in "Flags" and SearchScope ends in "Scope", both of
    // which are dispatch suffixes, so this exclusion has to run first.
    private static readonly string[] ReadShapeSuffixes = { "ReadShape", "QueryFlags", "Filter", "SearchScope", "Query" };

    private static readonly string[] GenericVerbs = { "Apply", "Handle", "Process", "Execute", "Create", "Save" };

    public static bool IsReadShapeType(ITypeSymbol t)
    {
        var n = t.Name;
        return ReadShapeSuffixes.Any(s => n.EndsWith(s, StringComparison.Ordinal));
    }

    /// <summary>A value whose type or name reads like a selector: an enum, a bool (nullable or not), or named or typed like a mode.</summary>
    private static bool IsSelectorCandidate(ITypeSymbol type, string name)
    {
        type = Underlying(type);
        if (type.TypeKind == TypeKind.Enum || type.SpecialType == SpecialType.System_Boolean) return true;
        if (DispatchParamNames.Contains(name)) return true;
        return DispatchTypeSuffixes.Any(s => type.Name.EndsWith(s, StringComparison.Ordinal));
    }

    /// <summary><c>T</c> for <c>Nullable&lt;T&gt;</c>; otherwise the type itself.</summary>
    internal static ITypeSymbol Underlying(ITypeSymbol type)
        => type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } n ? n.TypeArguments[0] : type;

    /// <summary>An enum whose type or holder's name marks it as an action/mode selector (not a read shape or [Flags]).</summary>
    private static bool IsDispatchEnum(ITypeSymbol type, string name)
    {
        type = Underlying(type);
        return type.TypeKind == TypeKind.Enum
           && !IsReadShapeType(type)
           && !IsFlagsEnum(type)
           && (DispatchTypeSuffixes.Any(s => type.Name.EndsWith(s, StringComparison.Ordinal))
               || DispatchParamNames.Contains(name));
    }

    /// <summary>
    /// A type that carries a two-way choice: a bool, nullable or not, or an enum with exactly two
    /// members. Spelling <c>true</c>/<c>false</c> as <c>Send</c>/<c>Skip</c> names the choice; it is
    /// the same choice.
    /// </summary>
    public static bool IsFlagType(ITypeSymbol type)
    {
        type = Underlying(type);
        if (type.SpecialType == SpecialType.System_Boolean) return true;
        return type.TypeKind == TypeKind.Enum && !IsFlagsEnum(type)
            && type.GetMembers().OfType<IFieldSymbol>().Count(f => f.IsConst) == 2;
    }

    /// <summary>
    /// The parameters a body is steered by: named in a condition it branches on, or handed on to
    /// another member of the same type, which then does the branching. A parameter that is only
    /// stored, returned or passed to a collaborator is data.
    /// </summary>
    public static IReadOnlySet<string> SteeringParameters(IMethodSymbol m, BaseMethodDeclarationSyntax syntax, SemanticModel model)
    {
        var steering = new HashSet<string>(StringComparer.Ordinal);
        SyntaxNode? body = (SyntaxNode?)syntax.Body ?? syntax.ExpressionBody?.Expression;
        if (body is null) return steering;
        var parameters = m.Parameters.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        foreach (var id in BranchedOn(body).SelectMany(c => c.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()))
            if (parameters.Contains(id.Identifier.Text)) steering.Add(id.Identifier.Text);

        foreach (var inv in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            var handedOn = inv.ArgumentList.Arguments.Select(a => a.Expression).OfType<IdentifierNameSyntax>()
                .Where(id => parameters.Contains(id.Identifier.Text) && !steering.Contains(id.Identifier.Text)).ToList();
            if (handedOn.Count == 0) continue;
            if (model.GetSymbolInfo(inv).Symbol is IMethodSymbol callee
                && SymbolEqualityComparer.Default.Equals(callee.ContainingType?.OriginalDefinition, m.ContainingType.OriginalDefinition))
                foreach (var id in handedOn) steering.Add(id.Identifier.Text);
        }
        return steering;
    }

    /// <summary>
    /// The enum parameters of three or more members that the body branches on, by type name: mode
    /// selectors whatever they are called. A two-member enum is a flag (<see cref="IsFlagType"/>) and
    /// a <c>[Flags]</c> enum is <c>flagsControlFlow</c>'s.
    /// </summary>
    public static IReadOnlyList<string> BranchedOnEnums(IMethodSymbol m, BaseMethodDeclarationSyntax syntax)
    {
        SyntaxNode? body = (SyntaxNode?)syntax.Body ?? syntax.ExpressionBody?.Expression;
        if (body is null) return [];
        var branched = BranchedOn(body).SelectMany(c => c.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
            .Select(id => id.Identifier.Text).ToHashSet(StringComparer.Ordinal);
        return m.Parameters
            .Where(p => Underlying(p.Type) is { TypeKind: TypeKind.Enum } type && !IsFlagsEnum(type) && !IsFlagType(type) && branched.Contains(p.Name))
            .Select(p => Underlying(p.Type).Name).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The mode selectors a method takes, named for the report: an action/mode enum parameter; a
    /// string or integer parameter named like a mode that the body compares against literals (the
    /// same choice with its type taken away); and an action/mode enum read off a parameter object
    /// and branched on (the same choice moved into a request).
    /// </summary>
    public static IReadOnlyList<string> ModeSelectors(IMethodSymbol m, BaseMethodDeclarationSyntax syntax, SemanticModel model)
    {
        var selectors = new List<string>();
        SyntaxNode? body = (SyntaxNode?)syntax.Body ?? syntax.ExpressionBody?.Expression;
        foreach (var p in m.Parameters)
        {
            if (IsDispatchEnum(p.Type, p.Name))
                selectors.Add(Underlying(p.Type).Name);
            else if (body is not null && IsStringOrInteger(p.Type) && DispatchParamNames.Contains(p.Name) && ComparedToLiteral(body, p.Name))
                selectors.Add($"{p.Type.ToDisplayString()} {p.Name}");
        }
        if (body is null) return selectors;

        foreach (var ma in BranchedOn(body).SelectMany(e => e.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>()))
            if (ParameterMember(ma, m, model) is { } member && IsDispatchEnum(MemberType(member), member.Name))
                selectors.Add(Underlying(MemberType(member)).Name);
        return selectors.Distinct(StringComparer.Ordinal).ToList();
    }

    private static bool IsStringOrInteger(ITypeSymbol t)
        => t.SpecialType is SpecialType.System_String or SpecialType.System_Int32 or SpecialType.System_Int64
            or SpecialType.System_Int16 or SpecialType.System_Byte;

    private static ITypeSymbol MemberType(ISymbol member) => member is IFieldSymbol f ? f.Type : ((IPropertySymbol)member).Type;

    /// <summary>The expressions a body branches on: switch and switch-expression subjects, and if, loop and conditional conditions.</summary>
    private static IEnumerable<ExpressionSyntax> BranchedOn(SyntaxNode body)
        => body.DescendantNodesAndSelf().Select(n => n switch
        {
            SwitchStatementSyntax sw => sw.Expression,
            SwitchExpressionSyntax swe => swe.GoverningExpression,
            IfStatementSyntax ifs => ifs.Condition,
            WhileStatementSyntax w => w.Condition,
            ConditionalExpressionSyntax c => c.Condition,
            _ => null
        }).OfType<ExpressionSyntax>();

    /// <summary>
    /// Whether <paramref name="name"/> is switched on with literal cases, or compared to a literal
    /// with <c>==</c>, <c>!=</c>, <c>is</c> or <c>Equals</c>.
    /// </summary>
    private static bool ComparedToLiteral(SyntaxNode body, string name)
    {
        static bool IsName(ExpressionSyntax e, string name) => e is IdentifierNameSyntax id && id.Identifier.Text == name;
        static bool IsLiteral(SyntaxNode? e) => e is LiteralExpressionSyntax || e is ConstantPatternSyntax { Expression: LiteralExpressionSyntax };
        foreach (var node in body.DescendantNodesAndSelf())
        {
            switch (node)
            {
                case SwitchStatementSyntax sw when IsName(sw.Expression, name)
                    && sw.Sections.SelectMany(s => s.Labels).Any(l => l is CaseSwitchLabelSyntax { Value: LiteralExpressionSyntax }
                        || l is CasePatternSwitchLabelSyntax { Pattern: var pattern } && IsLiteral(pattern)):
                case SwitchExpressionSyntax swe when IsName(swe.GoverningExpression, name) && swe.Arms.Any(a => IsLiteral(a.Pattern)):
                case BinaryExpressionSyntax b when b.Kind() is SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression
                    && (IsName(b.Left, name) && IsLiteral(b.Right) || IsName(b.Right, name) && IsLiteral(b.Left)):
                case IsPatternExpressionSyntax ip when IsName(ip.Expression, name) && IsLiteral(ip.Pattern):
                    return true;
                case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "Equals" } ma } inv
                    when inv.ArgumentList.Arguments.Any(a => IsLiteral(a.Expression))
                         && (IsName(ma.Expression, name) || inv.ArgumentList.Arguments.Any(a => IsName(a.Expression, name))):
                    return true;
            }
        }
        return false;
    }

    /// <summary>The field or property <c>p.M</c> reads when <c>p</c> is a parameter of <paramref name="method"/>; otherwise null.</summary>
    private static ISymbol? ParameterMember(MemberAccessExpressionSyntax ma, IMethodSymbol method, SemanticModel model)
    {
        if (ma.Expression is not IdentifierNameSyntax receiver) return null;
        if (model.GetSymbolInfo(receiver).Symbol is not IParameterSymbol p
            || !SymbolEqualityComparer.Default.Equals(p.ContainingSymbol, method)) return null;
        return model.GetSymbolInfo(ma.Name).Symbol is IFieldSymbol or IPropertySymbol ? model.GetSymbolInfo(ma.Name).Symbol : null;
    }

    /// <summary>
    /// What a method can branch on as a selector: parameters whose type or name reads like one
    /// (<see cref="IsSelectorCandidate"/>), type parameters (a <c>typeof(T)</c> test picks an
    /// operation as surely as an enum does), members of a parameter that read like one
    /// (<c>request.Action</c>), and locals assigned directly from any of these. Copying the choice
    /// into a local or a request object does not make it any less a choice.
    /// </summary>
    private sealed class SelectorSet
    {
        private readonly HashSet<string> _names;
        private readonly HashSet<string> _paths;

        private SelectorSet(HashSet<string> names, HashSet<string> paths) => (_names, _paths) = (names, paths);

        public bool IsEmpty => _names.Count == 0 && _paths.Count == 0;

        public static SelectorSet Of(IMethodSymbol method, SyntaxNode body, SemanticModel model)
        {
            var names = method.Parameters.Where(p => IsSelectorCandidate(p.Type, p.Name)).Select(p => p.Name)
                .Concat(method.TypeParameters.Select(t => t.Name))
                .ToHashSet(StringComparer.Ordinal);
            var paths = body.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>()
                .Where(ma => ParameterMember(ma, method, model) is { } member && IsSelectorCandidate(MemberType(member), member.Name))
                .Select(Path)
                .ToHashSet(StringComparer.Ordinal);
            var set = new SelectorSet(names, paths);

            var copies = new List<(string Local, ExpressionSyntax Value)>();
            foreach (var n in body.DescendantNodesAndSelf())
            {
                if (n is VariableDeclaratorSyntax { Initializer.Value: var value } v)
                    copies.Add((v.Identifier.Text, value));
                else if (n is AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression, Left: IdentifierNameSyntax id } a
                         && model.GetSymbolInfo(id).Symbol is ILocalSymbol)
                    copies.Add((id.Identifier.Text, a.Right));
            }
            bool grew = true;
            while (grew)
            {
                grew = false;
                foreach (var (local, value) in copies)
                    if (!names.Contains(local) && set.IsSelector(value))
                        grew |= names.Add(local);
            }
            return set;
        }

        private static string Path(MemberAccessExpressionSyntax ma) => $"{((IdentifierNameSyntax)ma.Expression).Identifier.Text}.{ma.Name.Identifier.Text}";

        /// <summary>Whether an expression is a selector itself, give or take parentheses and casts.</summary>
        private bool IsSelector(ExpressionSyntax e)
        {
            while (e is ParenthesizedExpressionSyntax or CastExpressionSyntax)
                e = e is ParenthesizedExpressionSyntax p ? p.Expression : ((CastExpressionSyntax)e).Expression;
            return e switch
            {
                IdentifierNameSyntax id => _names.Contains(id.Identifier.Text),
                MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax } ma => _paths.Contains(Path(ma)),
                _ => false
            };
        }

        public bool IsReferencedIn(SyntaxNode node)
            => node.DescendantNodesAndSelf().Any(n => n switch
            {
                IdentifierNameSyntax id => _names.Contains(id.Identifier.Text),
                MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax } ma => _paths.Contains(Path(ma)),
                _ => false
            });

        /// <summary>
        /// Whether the node reads current state: a non-constant field or property of
        /// <paramref name="owner"/>, or a local loaded from one or from a call (<c>var current =
        /// LoadState(id)</c>). A local computed from the parameters alone is not state.
        /// </summary>
        public bool ReadsStateIn(SyntaxNode node, INamedTypeSymbol owner, SemanticModel model)
            => node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                .Where(id => !_names.Contains(id.Identifier.Text))
                .Any(id => model.GetSymbolInfo(id).Symbol switch
                {
                    ILocalSymbol local => local.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: var value }
                        && value.DescendantNodesAndSelf().Any(n => n is InvocationExpressionSyntax inv && !IsDelegateTableLookup(inv, model)
                            || n is IdentifierNameSyntax v && IsOwnState(model.GetSymbolInfo(v).Symbol, owner))),
                    var symbol => IsOwnState(symbol, owner),
                });

        private static bool IsDelegateTableLookup(InvocationExpressionSyntax inv, SemanticModel model)
            => inv.Expression is MemberAccessExpressionSyntax ma
               && IsDelegateTableSymbol(model.GetSymbolInfo(ma.Expression).Symbol);

        private static bool IsOwnState(ISymbol? symbol, INamedTypeSymbol owner)
            => symbol is IFieldSymbol { IsConst: false } or IPropertySymbol
               && !IsDelegateTableSymbol(symbol)
               && SymbolEqualityComparer.Default.Equals(symbol.ContainingType.OriginalDefinition, owner.OriginalDefinition);
    }

    /// <summary>Method name (less any Async suffix) begins with a generic, content-free verb.</summary>
    public static bool IsGenericVerb(string methodName)
    {
        var n = StripAsync(methodName);
        return GenericVerbs.Any(v => n.StartsWith(v, StringComparison.Ordinal));
    }

    /// <summary>
    /// Whether the body is a state-machine entry point rather than a thin action dispatcher: it
    /// checks the selector against the current state — both read in one condition or switch subject
    /// (<c>if (!CanTransition(current, action))</c>, <c>switch ((_state, action))</c>), or used
    /// together as a key into a transition table (<c>_next[(_state, action)]</c>). A transition engine
    /// legitimately routes several actions through one door, so it does not draw the dispatcher
    /// rules. Decided by structure, never by names: a field called <c>_lastTransition</c> that is only
    /// written proves nothing.
    /// </summary>
    public static bool LooksLikeStateEngine(IMethodSymbol method, BaseMethodDeclarationSyntax syntax, SemanticModel model)
    {
        SyntaxNode? body = (SyntaxNode?)syntax.Body ?? syntax.ExpressionBody?.Expression;
        if (body is null) return false;
        var selectors = SelectorSet.Of(method, body, model);
        if (selectors.IsEmpty) return false;
        // A table lookup's key is its argument lists, down a chain of indexers (Table[_state][action]);
        // the table itself is not state the selector is checked against.
        var lookups = body.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>()
            .Where(ea => ea.Parent is not ElementAccessExpressionSyntax { Expression: var e } || e != ea)
            .Select(ea =>
            {
                var keys = new List<SyntaxNode>();
                for (ExpressionSyntax cur = ea; cur is ElementAccessExpressionSyntax access; cur = access.Expression)
                    keys.Add(access.ArgumentList);
                return keys;
            });
        var checks = BranchedOn(body).Select(e => new List<SyntaxNode> { e }).Concat(lookups);
        return checks.Any(check => check.Any(selectors.IsReferencedIn)
            && check.Any(n => selectors.ReadsStateIn(n, method.ContainingType, model)));
    }

    public static bool IsFlagsEnum(ITypeSymbol t)
        => t.TypeKind == TypeKind.Enum
           && t.GetAttributes().Any(a => a.AttributeClass?.Name is "FlagsAttribute" or "Flags");

    private static bool ReferencesParam(SyntaxNode node, HashSet<string> paramNames)
        => node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
            .Any(id => paramNames.Contains(id.Identifier.Text));

    private static string? InvokedName(InvocationExpressionSyntax inv) => inv.Expression switch
    {
        MemberAccessExpressionSyntax ma => ma.Name.Identifier.Text,
        MemberBindingExpressionSyntax mb => mb.Name.Identifier.Text,
        GenericNameSyntax g => g.Identifier.Text,
        IdentifierNameSyntax id => id.Identifier.Text,
        _ => null
    };
}
