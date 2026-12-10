using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Reforge;

/// <summary>
/// Configuration for the <c>surface-score</c> command. Loaded from
/// <c>reforge.surface-score.json</c> next to the solution. Reforge is deliberately
/// domain-agnostic: every concept of "ownership" and "service kind" lives in this config.
/// Sections are NOT configured — they are the solution's assemblies (see
/// <see cref="AssemblySections"/>). If no file is present, <see cref="Default"/> supplies a
/// generic classification by name-pattern and the standard weights.
/// </summary>
public sealed class SurfaceScoreConfig
{
    /// <summary>
    /// Top-level keys this version does not read, captured so a stale file is reported rather than
    /// silently ignored. <c>sections</c> lives here: sections are the solution's assemblies, and
    /// per-section policy is gone with the block that carried it.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unrecognized { get; set; }

    public Dictionary<string, ClassificationRule> Classifications { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> Weights { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The classification keys that came from the config <i>file</i>, recorded before the defaults
    /// are merged in. Not serialized — it describes where a value came from, not what it is.
    /// </summary>
    /// <remarks>
    /// Needed because the merge is <c>TryAdd</c>: a user block <b>replaces</b> the default entry for
    /// that key rather than extending it, so a block whose globs match nothing silently switches its
    /// rules off — the defaults that would have matched are gone. Distinguishing declared from
    /// defaulted is what lets <c>surface-score</c> warn about the former without warning about the
    /// latter on every solution that ships no config at all.
    /// </remarks>
    [JsonIgnore]
    public HashSet<string> DeclaredClassifications { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The classification tags the scoring rules actually read. This is exactly the default key set:
    /// a tag is only ever consumed by name, and every consumer's name is one of these, so a declared
    /// key outside this set is inert no matter what it matches.
    /// </summary>
    /// <remarks>
    /// Typed as <see cref="IReadOnlySet{T}"/>, not <c>IReadOnlyCollection</c>: the set carries an
    /// OrdinalIgnoreCase comparer, and only the set interface routes <c>Contains</c> through it.
    /// A collection-typed member would bind to the LINQ extension and compare case-sensitively.
    /// </remarks>
    public static IReadOnlySet<string> KnownClassifications { get; } =
        Default().Classifications.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The weight keys a rule actually reads — exactly the default key set, since <see cref="Weight"/>
    /// is only ever called with a literal rule name and every one of those has a default.
    /// </summary>
    /// <remarks>
    /// No declared-vs-defaulted bookkeeping is needed here, unlike classifications: the merge adds
    /// every default key, so any key outside this set can only have come from the config file. It is
    /// inert — a weight nothing reads — which is what retiring a rule leaves behind in a config that
    /// tuned it. See <see cref="KnownClassifications"/> for why the type is <c>IReadOnlySet</c>.
    /// </remarks>
    public static IReadOnlySet<string> KnownWeights { get; } =
        Default().Weights.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Multiplies every surface charge on a declaration in an assembly named
    /// <c>&lt;Section&gt;.Contracts</c>. Default 1: a contracts assembly is the right shape for a
    /// section everything depends on, and doubling its surface made the hub of a solution its
    /// worst-scoring section for doing the right thing. Set to 2 to price reach (a contracts
    /// assembly can be referenced without its implementation) on top of surface. Whether such an
    /// assembly is needed at all is <c>foldableSatellite</c>'s question, decided by structure.
    /// </summary>
    /// <remarks>
    /// Credits and the implementation-shape axis are never scaled — see
    /// <c>SurfaceScoreEngine.ApplyContractsMultiplier</c>.
    /// </remarks>
    public int ContractsAssemblyMultiplier { get; set; } = 1;

    /// <summary>
    /// Scores the solution as a library: <c>exportedUnusedExternally</c> is not charged. The rule
    /// reads "no other production assembly names it" as "nobody uses it", which holds for an
    /// application and is false for a package whose consumers are outside the solution, where it
    /// charges the whole public API. Off by default; <c>--library</c> turns it on for one run.
    /// </summary>
    public bool LibraryMode { get; set; }

    /// <summary>
    /// The method complexity <c>methodComplexity</c> charges linearly up to. Past it each declaration
    /// also pays <see cref="ComplexityTaxPercent"/>% of the excess raised to
    /// <see cref="ComplexityTaxExponent"/>, so a method far past it is cheapest split into pieces near
    /// it. With the flat <c>methodCount</c> charge this sets the method size the score prefers: a
    /// method is worth splitting once the tax on its excess exceeds the flat charge of another piece,
    /// which the defaults put at complexity 18 for a two-way split. An exponent above 1 keeps that
    /// pressure growing with size; at 1.5 rather than 2 one very large method no longer outweighs a
    /// whole section's surface. Proposals, to tune against a measured corpus.
    /// </summary>
    public int ComplexityThreshold { get; set; } = 10;

    /// <inheritdoc cref="ComplexityThreshold"/>
    public int ComplexityTaxPercent { get; set; } = 16;

    /// <inheritdoc cref="ComplexityThreshold"/>
    public double ComplexityTaxExponent { get; set; } = 1.5;

    /// <summary>
    /// What <c>booleanParameter</c> charges for a flag (a bool or a two-value enum) that steers a
    /// public write, in place of the rule's weight. Such a method is two operations behind one
    /// signature, so the charge has to exceed what publishing the second one costs
    /// (<c>exportedWriteMethod</c> plus two <c>methodCount</c>), or splitting it never pays. A flag
    /// on a read, or one a write only stores, pays the weight.
    /// </summary>
    public int BooleanParameterWritePoints { get; set; } = 20;

    /// <summary>
    /// Depth factor on <c>methodComplexity</c>, in percent per level: a declaration <c>d</c> calls
    /// away from the nearest entry point pays <c>(1 + d·pct/100)</c>. An entry point is a declaration
    /// nothing in the corpus reaches, decided by the call graph and never by accessibility, so
    /// widening a helper cannot shorten it. Off by default: measured from the program's entry point,
    /// depth is mostly layering (Reforge's own code sits 3-8 calls deep), and while it is on,
    /// inlining a helper into its caller lowers the score.
    /// </summary>
    public int ComplexityDepthPercent { get; set; } = 0;

    /// <summary>
    /// Sharing factor on <c>methodComplexity</c>, in percent: a declaration reached from <c>r</c>
    /// members through any chain of calls pays <c>(1 + ln(r)·pct/100)</c>, because complexity in
    /// widely used code has the widest blast radius. Transitive, so a forwarding wrapper cannot hide
    /// the callers behind it. Off by default: most declarations have one or two direct callers, and
    /// transitive reach then mostly tracks depth.
    /// </summary>
    public int ComplexitySharingPercent { get; set; } = 0;

    /// <summary>
    /// Size in tokens: each file's exact count where one was measured or cached, otherwise its lexical
    /// estimate (see <see cref="TokenEstimator"/>). A section (its production and contracts files,
    /// whole) is free up to <see cref="SectionSizeFreeTokens"/>, pays the <c>sectionSize</c> weight
    /// per thousand tokens above it, and past <see cref="SectionSizeTaxTokens"/> also pays
    /// <see cref="SectionSizeTaxPercent"/>% of the excess in thousands raised to
    /// <see cref="SizeTaxExponent"/>. Summing whole files means neither partials nor sibling types
    /// lower it. 50k fits a 200k window with room for tests and the task; past 100k the section and
    /// the work no longer fit together.
    /// </summary>
    public int SectionSizeFreeTokens { get; set; } = 50_000;

    /// <inheritdoc cref="SectionSizeFreeTokens"/>
    public int SectionSizeTaxTokens { get; set; } = 100_000;

    /// <inheritdoc cref="SectionSizeFreeTokens"/>
    public int SectionSizeTaxPercent { get; set; } = 50;

    /// <summary>
    /// The same curve per class, summed over every partial declaration (nested types included):
    /// free up to <see cref="ClassSizeFreeTokens"/>, the <c>classSize</c> weight per thousand above
    /// it, and <see cref="ClassSizeTaxPercent"/>% of the excess past <see cref="ClassSizeTaxTokens"/>
    /// raised to <see cref="SizeTaxExponent"/>. 8k reads comfortably with room to edit; 25k is about
    /// where one file read stops.
    /// </summary>
    public int ClassSizeFreeTokens { get; set; } = 8_000;

    /// <inheritdoc cref="ClassSizeFreeTokens"/>
    public int ClassSizeTaxTokens { get; set; } = 25_000;

    /// <inheritdoc cref="ClassSizeFreeTokens"/>
    public int ClassSizeTaxPercent { get; set; } = 500;

    /// <summary>Exponent of the size tax on sections and classes.</summary>
    public double SizeTaxExponent { get; set; } = 1.5;

    /// <summary>
    /// A section's test tokens are free up to this percentage of its production and contracts
    /// tokens; above it each thousand pays the <c>testSize</c> weight, linearly.
    /// </summary>
    public int TestSizeFreePercent { get; set; } = 100;

    /// <summary>
    /// Glob patterns matched against a dispatcher parameter's <i>type</i> name. These act
    /// only as a tie-breaker — the read/write decision is made behaviorally (does the
    /// method mutate?), so a shape type cannot be used to evade a penalty on a mutation by
    /// renaming. Listing a type here additionally exempts borderline read methods whose
    /// behavior is ambiguous. Mutations are never exempted regardless of this list.
    /// </summary>
    public List<string> AllowedShapeTypes { get; set; } = new();

    /// <summary>
    /// Glob patterns matched against <c>Type.Method</c> (e.g. <c>RotaService.GetRotaAsync</c>).
    /// A matching method is fully exempt from the structural dispatcher / flags penalties —
    /// the escape hatch for a genuinely cohesive dispatcher the heuristic misjudges.
    /// </summary>
    public List<string> AllowedDispatcherMethods { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public const string DefaultFileName = "reforge.surface-score.json";

    /// <summary>
    /// Loads config from an explicit path, an upward search for
    /// <see cref="DefaultFileName"/>, or returns <see cref="Default"/>. Missing file
    /// is never an error — the generic defaults are designed to produce a useful
    /// (if shallow) score for any C# solution.
    /// </summary>
    public static SurfaceScoreConfig LoadOrDefault(string? explicitPath, string solutionDirectory, out string? loadedFrom)
    {
        loadedFrom = null;
        var path = explicitPath ?? DiscoverConfigFile(solutionDirectory);
        if (path is null || !File.Exists(path))
            return Default();

        var json = File.ReadAllText(path);
        var loaded = JsonSerializer.Deserialize<SurfaceScoreConfig>(json, JsonOptions)
                     ?? throw new InvalidOperationException($"Config at {path} parsed to null");

        // System.Text.Json assigns BRAND-NEW dictionaries through these setters, discarding the
        // OrdinalIgnoreCase comparers from the field initializers — so a config key differing only
        // in case from the name it targets would silently never match. That is easy to hit now that
        // section names come from assembly names (a hand-written "camp" key vs the derived "Camp")
        // rather than being defined by these keys themselves. Rebuild before the defaults merge, so
        // TryAdd below also dedupes case-variants instead of keeping both.
        loaded.Classifications = CaseInsensitive(loaded.Classifications);
        loaded.Weights = CaseInsensitive(loaded.Weights);

        // Record authorship before the merge — afterwards the two are indistinguishable.
        loaded.DeclaredClassifications = new HashSet<string>(loaded.Classifications.Keys, StringComparer.OrdinalIgnoreCase);

        // Merge defaults for any classification/weight the user didn't override. TryAdd, so a
        // declared key wins outright: the default patterns for that key are NOT also applied.
        var defaults = Default();
        foreach (var (k, v) in defaults.Classifications)
            loaded.Classifications.TryAdd(k, v);
        foreach (var (k, v) in defaults.Weights)
            loaded.Weights.TryAdd(k, v);

        loadedFrom = path;
        return loaded;
    }

    /// <summary>
    /// Re-keys a deserialized dictionary case-insensitively. A source that contains two keys
    /// differing only in case keeps the last one rather than throwing — config is user input,
    /// and a duplicate key is not worth failing the whole run over.
    /// </summary>
    private static Dictionary<string, T> CaseInsensitive<T>(Dictionary<string, T> source)
    {
        var result = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in source)
            result[key] = value;
        return result;
    }

    private static string? DiscoverConfigFile(string solutionDirectory)
    {
        var dir = new DirectoryInfo(solutionDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, DefaultFileName);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        return null;
    }

    /// <summary>
    /// Generic defaults. No domain-specific knowledge — only conventional name patterns.
    /// Calling code with no config file will still get meaningful output.
    /// </summary>
    public static SurfaceScoreConfig Default()
    {
        return new SurfaceScoreConfig
        {
            Classifications = new(StringComparer.OrdinalIgnoreCase)
            {
                ["dto"] = new ClassificationRule
                {
                    NamePatterns = new() { "*Dto", "*DTO", "*Info", "*Command", "*Result", "*Request", "*Response", "*Model", "*View" }
                },
                ["readServiceInterface"] = new ClassificationRule
                {
                    NamePatterns = new() { "I*ServiceRead", "I*ReadService", "I*QueryService" }
                },
                ["fullServiceInterface"] = new ClassificationRule
                {
                    NamePatterns = new() { "I*Service" }
                },
                ["repositoryInterface"] = new ClassificationRule
                {
                    NamePatterns = new() { "I*Repository" }
                },
                ["repositoryImplementation"] = new ClassificationRule
                {
                    NamePatterns = new() { "*Repository" }
                },
                ["applicationService"] = new ClassificationRule
                {
                    NamePatterns = new() { "*Service" }
                },
                ["controller"] = new ClassificationRule
                {
                    NamePatterns = new() { "*Controller" },
                    Inherits = new() { "ControllerBase", "Controller" }
                },
                ["backgroundJob"] = new ClassificationRule
                {
                    NamePatterns = new() { "*Job", "*Worker", "*BackgroundService" },
                    Inherits = new() { "BackgroundService", "IHostedService" }
                }
                // There is no `entity` classification. It existed for a single rule,
                // methodReturnsEntityAcrossSection, and both were retired together — see the
                // changelog. A config still declaring one is reported as
                // `unknown-config-classification` rather than silently doing nothing.
            },
            Weights = new(StringComparer.OrdinalIgnoreCase)
            {
                // Durable surface
                ["dtoScalarProperty"] = 1,
                ["dtoCollectionProperty"] = 2,
                ["dtoNestedProperty"] = 3,
                ["publicDtoType"] = 5,
                // Every public method an exported type publishes, priced by behaviour. A write a
                // consumer in another assembly can call is the dearest surface there is; a read
                // is a commitment too, at a third of the price. The unused surcharge is small
                // because its fix (make it internal) also clears the method's own charge.
                ["exportedReadMethod"] = 4,
                ["exportedWriteMethod"] = 12,
                ["exportedUnusedExternally"] = 2,
                // A method wider than private that nothing outside its type names: cheaper than
                // public surface, dearer than private, so widening a helper never pays.
                ["internalWiderThanUse"] = 2,
                ["protectedWiderThanUse"] = 1,
                ["repositoryInterfaceMethod"] = 10,
                ["repositoryImplementationMethod"] = 10,
                ["newRepositoryInterface"] = 15,
                ["newRepositoryImplementation"] = 15,
                ["controllerAction"] = 8,
                ["backgroundJob"] = 12,
                ["duplicateDbSetOwner"] = 20,

                // Boundary-input surface — a parameter-object refactor can dodge
                // methodParameterOverflow by moving a long argument list into an input/command
                // object. These charge for that object as durable boundary surface (multipliers
                // over base points computed from the symbol model; default 1, 0 disables).
                ["publicInputWithHiddenState"] = 1,
                ["parameterBagInput"] = 1,
                ["inlineParameterObjectConstruction"] = 1,

                // Dependency use. Coupling predicts later fixes beyond size better per point than
                // any other surface measure; these weights put it near a tenth of a large total.
                ["sameSectionReadService"] = 0,
                // Two gaps are load-bearing. Full sits more than three reads and their unused
                // surcharges above read, so adding a sibling read interface to narrow even one
                // consumer pays. Concrete sits ten unused surcharges above full, so dropping an
                // interface another section consumes never pays for a service of ten methods.
                ["crossSectionReadInterface"] = 6,
                ["crossSectionFullService"] = 28,
                ["crossSectionConcreteService"] = 48,
                ["crossSectionRepository"] = 75,
                ["writeCapableInterfaceUsedReadOnly"] = 36,
                // A floor per other section a project's code names, however it reaches it, waived
                // where a crossSection* rule already prices the pair; and per csproj ProjectReference
                // it does not use, about a cross-section service injection. A satellite project that
                // could be merged into its home costs what a useless reference does; two sections
                // naming each other cost a little less, enough that adding a back edge to make a
                // satellite unfoldable does not pay.
                ["projectReference"] = 5,
                ["unusedProjectReference"] = 25,
                ["foldableSatellite"] = 25,
                ["mutualSectionDependency"] = 20,

                // Signature shape (surface axis — method/return shape smells)
                ["methodParameterOverflow"] = 1, // per param after 2
                ["booleanParameter"] = 3,
                ["tupleReturn"] = 4,
                ["optionsBag"] = 8,
                // Below full minus read minus two unused surcharges: narrowing a full interface's
                // last outside consumer switches this on for the interface left behind, and the
                // narrowing still has to pay.
                ["oneImplementationInterface"] = 12,

                // Implementation-shape axis — implementation cost hiding behind the surface.
                // Tracked on a separate scalar (implementationShapeTotal), never added into the
                // surface score; 0 disables a rule.
                //
                // The contents census charges every declaration that carries code, whatever its
                // accessibility. methodComplexity multiplies each declaration's own cognitive
                // complexity through the curve set by ComplexityThreshold/TaxPercent/TaxExponent;
                // methodCount is the flat points per declaration. Proposals to tune against a
                // measured corpus (the report's `contents` block), not settled.
                ["methodComplexity"] = 1,
                ["methodCount"] = 3,
                // The rest are MULTIPLIERS over base points computed from syntax (dispatcher arm
                // count); default 1 applies the base points as-is.
                ["actionDispatcher"] = 1,
                // No genericActionDispatcher key: it was folded into actionDispatcher as three
                // surcharges rather than kept as a rule gated on all of them at once.
                ["mutationModeParameter"] = 1,
                ["flagsControlFlow"] = 1,
                // Size in tokens, points per thousand above the free allowance (see
                // SectionSizeFreeTokens), exact where counted and estimated elsewhere. Tests pay half the
                // section rate and no tax: they cost reading, but nothing calls into them.
                ["sectionSize"] = 2,
                ["classSize"] = 5,
                ["testSize"] = 1
            }
        };
    }

    public int Weight(string key) => Weights.TryGetValue(key, out var v) ? v : 0;

    /// <summary>
    /// The warning for config keys this version no longer reads, or null when there are none.
    /// A dropped key that used to change the score has to be visible: <c>sections</c> carried DTO
    /// anchors, surface-requirement overrides and grandfathered debt, and a file still declaring it
    /// would otherwise look like it were still doing that job.
    /// </summary>
    public string? UnreadConfigKeysWarning()
    {
        if (Unrecognized is null || Unrecognized.Count == 0) return null;

        var keys = Unrecognized.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
        return $"Config declares keys this version does not read, so they are ignored: {string.Join(", ", keys)}. " +
               "Sections are the solution's assemblies and carry no config policy; type classification " +
               "is the only per-project input.";
    }
}

public sealed class ClassificationRule
{
    public List<string> NamePatterns { get; set; } = new();
    public List<string> Paths { get; set; } = new();
    public List<string> Namespaces { get; set; } = new();
    public List<string> Inherits { get; set; } = new();
    public List<string> AttributeNames { get; set; } = new();
}




/// <summary>
/// Compiled matchers — glob-to-regex once, then reuse. The regex cache lives here
/// so the engine doesn't recompile patterns per-symbol.
/// </summary>
public static class GlobMatcher
{
    private static readonly Dictionary<string, Regex> NameCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Regex> PathCache = new(StringComparer.Ordinal);

    public static bool MatchesName(string name, string pattern)
    {
        if (!NameCache.TryGetValue(pattern, out var rx))
        {
            var rxStr = "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$";
            rx = new Regex(rxStr, RegexOptions.Compiled);
            NameCache[pattern] = rx;
        }
        return rx.IsMatch(name);
    }

    public static bool MatchesPath(string path, string pattern)
    {
        if (string.IsNullOrEmpty(path)) return false;
        if (!PathCache.TryGetValue(pattern, out var rx))
        {
            // Hand-rolled glob-to-regex so we can give `**/` the standard meaning
            // "zero or more path segments". A naive escape-then-replace forces at least
            // one segment before `**/foo`, which is the opposite of what users expect.
            var sb = new System.Text.StringBuilder();
            sb.Append('^');
            int i = 0;
            while (i < pattern.Length)
            {
                char c = pattern[i];
                if (c == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    if (i + 2 < pattern.Length && pattern[i + 2] == '/')
                    {
                        sb.Append("(?:.*/)?"); // **/ -> zero or more path segments (each ending with /)
                        i += 3;
                    }
                    else
                    {
                        sb.Append(".*"); // bare ** -> any characters including /
                        i += 2;
                    }
                }
                else if (c == '*')
                {
                    sb.Append("[^/]*");
                    i++;
                }
                else if (c == '?')
                {
                    sb.Append("[^/]");
                    i++;
                }
                else
                {
                    sb.Append(Regex.Escape(c.ToString()));
                    i++;
                }
            }
            sb.Append('$');
            rx = new Regex(sb.ToString(), RegexOptions.Compiled | RegexOptions.IgnoreCase);
            PathCache[pattern] = rx;
        }
        return rx.IsMatch(path.Replace('\\', '/'));
    }
}
