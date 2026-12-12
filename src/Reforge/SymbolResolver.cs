using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace Reforge;

public static class SymbolResolver
{
    /// <summary>
    /// Resolves a symbol string against the solution's semantic model.
    /// Supports:
    ///   - Simple name: "User" (matches symbol.Name)
    ///   - Qualified name: "Core.Models.User" (matches namespace path)
    ///   - Member access: "UserService.GetUserAsync" (resolves type, then finds member)
    /// Returns all matches. Caller decides whether to error on ambiguity or use all.
    /// </summary>
    public static async Task<IReadOnlyList<ISymbol>> ResolveAsync(Solution solution, string symbolQuery)
    {
        if (string.IsNullOrWhiteSpace(symbolQuery))
            return [];

        var separator = symbolQuery.IndexOf("::", StringComparison.Ordinal);
        var project = separator > 0 && !symbolQuery.StartsWith("global::", StringComparison.Ordinal)
            ? symbolQuery[..separator] : null;
        if (project is not null) symbolQuery = symbolQuery[(separator + 2)..];
        var global = symbolQuery.StartsWith("global::", StringComparison.Ordinal);
        if (global) symbolQuery = symbolQuery["global::".Length..];

        var allSymbols = await InventoryAsync(solution);

        // Try member access first: "Type.Member"
        var dotIndex = symbolQuery.LastIndexOf('.');
        if (dotIndex > 0)
        {
            var typePart = symbolQuery[..dotIndex];
            var memberPart = symbolQuery[(dotIndex + 1)..];

            // Try as Type.Member
            var typeMatches = MatchSymbols(solution, allSymbols, typePart, project, global);
            var memberResults = new List<ISymbol>();
            foreach (var type in typeMatches.OfType<INamedTypeSymbol>())
            {
                memberResults.AddRange(
                    type.GetMembers(memberPart)
                        .Where(m => m.CanBeReferencedByName));
            }

            if (memberResults.Count > 0)
                return Deduplicate(solution, memberResults);
        }

        return Deduplicate(solution, MatchSymbols(solution, allSymbols, symbolQuery, project, global));
    }

    /// <summary>
    /// Suggests possible symbols when a query yields no results.
    /// Finds named types whose name contains the query as a substring (case-insensitive).
    /// Returns up to 10 fully qualified display names.
    /// </summary>
    public static async Task<IReadOnlyList<string>> SuggestAsync(Solution solution, string query)
    {
        var allSymbols = await InventoryAsync(solution);
        return allSymbols
            .OfType<INamedTypeSymbol>()
            .Where(s => s.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                      && s.Locations.Any(l => l.IsInSource))
            .Select(s => s.ToDisplayString())
            .Distinct()
            .Take(10)
            .ToList();
    }

    // A changed solution is a new key. The weak key lets old generations and their
    // compilations go once the last request using that snapshot has completed.
    private static readonly ConditionalWeakTable<Solution, Lazy<Task<List<ISymbol>>>> Inventories = new();

    internal static Task<List<ISymbol>> InventoryAsync(Solution solution)
    {
        static Lazy<Task<List<ISymbol>>> Create(Solution key) => new(() => CollectAllSymbolsAsync(key));
        var entry = Inventories.GetValue(solution, Create);
        if (entry.Value is not { IsFaulted: true } and not { IsCanceled: true }) return entry.Value;

        // A transient compilation failure must not poison the lifetime of a hot snapshot.
        lock (Inventories)
        {
            if (Inventories.TryGetValue(solution, out var current) && ReferenceEquals(current, entry))
                Inventories.Remove(solution);
            entry = Inventories.GetValue(solution, Create);
        }
        return entry.Value;
    }

    internal static string ProjectOf(Solution solution, ISymbol symbol)
    {
        var tree = symbol.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree;
        var project = tree is null ? null : solution.GetDocument(tree)?.Project;
        return project?.FilePath is { } path
            ? LocationHelper.NormalizePath(path, LocationHelper.GetSolutionDirectory(solution))
            : project?.Name ?? symbol.ContainingAssembly?.Name ?? "";
    }

    private static bool ProjectMatches(Solution solution, ISymbol symbol, string requested)
    {
        if (!symbol.Locations.Any(l => l.IsInSource))
            return symbol.ContainingAssembly?.Name.Equals(requested, StringComparison.Ordinal) == true;
        var project = ProjectOf(solution, symbol);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return project.Equals(requested.Replace('\\', '/'), comparison)
            || Path.GetFileNameWithoutExtension(project).Equals(requested, comparison)
            || symbol.ContainingAssembly?.Name.Equals(requested, StringComparison.Ordinal) == true;
    }

    private static async Task<List<ISymbol>> CollectAllSymbolsAsync(Solution solution)
    {
        var results = new List<ISymbol>();
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);

        foreach (var project in solution.Projects)
        {
            var compilation = await project.GetCompilationAsync();
            if (compilation is null)
                continue;

            CollectNamespaceMembers(compilation.GlobalNamespace, results, seen);
        }

        return results;
    }

    /// <summary>
    /// Recursively walks all types and nested namespaces, collecting named types.
    /// </summary>
    private static void CollectNamespaceMembers(
        INamespaceSymbol ns,
        List<ISymbol> results,
        HashSet<ISymbol> seen)
    {
        foreach (var member in ns.GetMembers())
        {
            switch (member)
            {
                case INamespaceSymbol childNs:
                    CollectNamespaceMembers(childNs, results, seen);
                    break;

                case INamedTypeSymbol type when seen.Add(type):
                    results.Add(type);
                    // Also collect members so Type.Member resolution works
                    foreach (var m in type.GetMembers())
                    {
                        if ((m.CanBeReferencedByName || IsExplicitImplementation(m)) && seen.Add(m))
                            results.Add(m);
                    }
                    break;
            }
        }
    }

    private static bool IsExplicitImplementation(ISymbol symbol) => symbol is
        IMethodSymbol { MethodKind: MethodKind.ExplicitInterfaceImplementation }
        or IPropertySymbol { ExplicitInterfaceImplementations.Length: > 0 }
        or IEventSymbol { ExplicitInterfaceImplementations.Length: > 0 };

    /// <summary>
    /// Matches collected symbols against a query string.
    /// If the query contains '.', tries qualified name matching.
    /// Otherwise matches by simple Name.
    /// </summary>
    private static List<ISymbol> MatchSymbols(Solution solution, List<ISymbol> allSymbols, string query, string? project, bool global)
    {
        bool InScope(ISymbol symbol) => project is null || ProjectMatches(solution, symbol, project);

        if (global || query.Contains('.'))
        {
            // Restrict ordinary qualified names before formatting. Keep the full
            // search for signatures and constructed types that don't end in a Name.
            var tail = query[(query.LastIndexOf('.') + 1)..];
            var simple = tail.All(c => char.IsLetterOrDigit(c) || c == '_');
            var suffix = "." + tail;
            var exact = new List<ISymbol>();
            var partial = new List<ISymbol>();
            foreach (var symbol in allSymbols)
            {
                if (simple && symbol.Name != tail && !symbol.Name.EndsWith(suffix, StringComparison.Ordinal)) continue;
                var display = symbol.ToDisplayString();
                if (simple && IsExplicitImplementation(symbol) && display.IndexOf('(') is var open && open >= 0)
                    display = display[..open];
                if (display == query && InScope(symbol)) exact.Add(symbol);
                else if (!global && display.EndsWith("." + query, StringComparison.Ordinal) && InScope(symbol)) partial.Add(symbol);
            }
            return exact.Count > 0 ? exact : partial;
        }

        // Simple name match
        return allSymbols
            .Where(s => s.Name == query && InScope(s))
            .ToList();
    }

    // The core library supplying System.Object can be System.Runtime, netstandard
    // or mscorlib in different projects. Preserve unrelated metadata identities.
    private static bool IsCoreLibrarySymbol(ISymbol symbol) =>
        symbol.Locations.Any(l => l.IsInMetadata) &&
        symbol.ContainingAssembly?.GetTypeByMetadataName("System.Object")?.SpecialType == SpecialType.System_Object;

    private static async Task<IEnumerable<INamedTypeSymbol>> FrameworkViewsAsync(
        Solution solution, INamedTypeSymbol type, string query)
    {
        if ((query.Contains("::", StringComparison.Ordinal) && !query.StartsWith("global::", StringComparison.Ordinal))
            || !IsCoreLibrarySymbol(type))
            return [type];

        var display = type.ToDisplayString();
        return (await InventoryAsync(solution)).OfType<INamedTypeSymbol>()
            .Where(s => s.Name == type.Name && s.ToDisplayString() == display && IsCoreLibrarySymbol(s))
            .DistinctBy(s => s.ContainingAssembly.Identity);
    }

    // Roslyn's hierarchy searches use the defining assembly. Searching only the
    // first framework view can silently drop implementations in other targets.
    internal static async Task<List<INamedTypeSymbol>> FindRelatedTypesAsync(
        Solution solution, INamedTypeSymbol type, string query,
        Func<INamedTypeSymbol, Task<IEnumerable<INamedTypeSymbol>>> search)
    {
        var matches = new List<INamedTypeSymbol>();
        foreach (var view in await FrameworkViewsAsync(solution, type, query))
            matches.AddRange(await search(view));
        return matches.Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default).ToList();
    }

    /// <summary>
    /// Deduplicates symbols that appear in multiple project compilations.
    /// </summary>
    private static IReadOnlyList<ISymbol> Deduplicate(Solution solution, List<ISymbol> symbols)
    {
        // A project reference may be visible through several compilations or as
        // metadata. Prefer the declaration. Separate projects can own the same name.
        var assemblies = new HashSet<(string Assembly, SymbolKind Kind, string Display)>();
        var declarations = new HashSet<(string Project, SymbolKind Kind, string Display, string File, int Offset)>();
        var result = new List<ISymbol>();
        foreach (var s in symbols.OrderByDescending(s => s.Locations.Any(l => l.IsInSource)))
        {
            var assembly = IsCoreLibrarySymbol(s) ? "" : s.ContainingAssembly?.Name ?? "";
            var display = s.ToDisplayString();
            var firstView = assemblies.Add((assembly, s.Kind, display));
            if (!s.Locations.Any(l => l.IsInSource))
            {
                if (firstView) result.Add(s);
                continue;
            }

            // Fold views of a shared declaration across targets, but keep separate
            // target-specific declarations (and file-local types) ambiguous.
            var project = ProjectOf(solution, s);
            var shared = false;
            foreach (var location in s.Locations.Where(l => l.IsInSource))
                shared |= !declarations.Add((project, s.Kind, display, location.SourceTree!.FilePath, location.SourceSpan.Start));
            if (!shared) result.Add(s);
        }
        return result;
    }
}
