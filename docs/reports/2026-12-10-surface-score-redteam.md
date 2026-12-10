# surface-score red team — 2026-12-10

Adversarial pass over every rule family. Each exploit is pinned as data: 31 new `ScoringCorpus` pairs
carrying a `gap` marker (they fail today, so the ratchet passes; a fix turns one green and the test
demands the marker go), plus the 13 `// gate1-gameable:` pairs already in
`test/SampleSolution/SampleSolution.Gate/Rules/`. Two passing controls were added for defenses that had
no corpus pair. All deltas below are measured under the default config, not estimated.

## How to read this

- **Δ** — the after's score minus the before's. Negative means the edit pays even though it should not.
  Gate 1 Δs come from scoring each `Before`/`CheapestFix` pair in the corpus harness.
- **Exploitability.** H means an agent does this unprompted: an IDE suggestion, a stock refactoring,
  or the obvious answer to the rule's own glossary text. M means an agent does it when chasing the
  number. L means it takes deliberate gaming.
- **Fix.** E = local and mechanical. M = needs a design call or a new signal. H = no clean signal yet.
  Every fix that changes what a rule charges needs one `ScoringVersion` bump
  (`SurfaceScoreBaseline.ScoringVersion`, now 2). Batch them all into v3.
- **Labels.** A pair whose after is a re-expression, or a degenerate edit no rule could price, is
  labelled `lateral`: the score must not drop. Every gap except `MethodInjectedCrossSectionService`
  closes once the score reaches parity. That pair's after also removes a constructor (−3), so it
  needs a charge for pushing the dependency onto callers as well. `worse` pairs flip once their
  exploit is closed, because the extra artifact is already priced.

## Top 10, by family

| # | Family | Worst Δ | Expl. | Fix | Where |
|---|---|---:|:-:|:-:|---|
| 1 | Dependency hidden from the constructor-parameter type check | −73 | H | E | `SurfaceScoreEngine.DependencyUse.cs` |
| 2 | Selector escapes `actionDispatcher` (copied into a local, read off a request object, `bool?`, delegate table, `typeof(T)`, string) | −72 | H | E–M | `ImplementationComplexity.AnalyzeDispatcher` / `IsSelectorCandidate` |
| 3 | State-engine exemption bought by an identifier | −72 | M | E | `ImplementationComplexity.LooksLikeStateEngine` |
| 4 | `classSize` escaped by an abstract-base split | −89 | M | M | `TokenCensus.Collect` / `SurfaceScoreEngine.Size.cs` |
| 5 | Write verdict lost (private helper, interface call, constant return) | −8/method | H | E–M | `MethodBehaviour.cs` |
| 6 | Exported operations published as properties, indexers or delegate fields | −6/member | H | M | `SurfaceScoreEngine.DurableSurface.cs` |
| 7 | `duplicateDbSetOwner` blind to primary constructors and `Set<T>()` | −20 | H | E | `DbContextAnalyzer.FindDbSetAccessesAsync` |
| 8 | Generated-code check trusts the file name | −93 (unbounded) | M | E | `GeneratedCode.IsGeneratedFile` |
| 9 | `oneImplementationInterface` miscounts (no-op impl, generic, private nested) | −24 | H | E–M | `SurfaceScoreEngine.CrossCutting.cs` |
| 10 | `sectionSize` escaped by a helper assembly only one section uses | −70 | M | M | `AssemblyStructure` / `SurfaceScoreEngine.Size.cs` |

## Every exploit, ranked

Ranked by exploitability, then by Δ, then easier fixes first. **G1** marks a Gate 1 pair; anything else
is a corpus pair under `test/ScoringCorpus/Pairs/`.

| # | Pair | Rule(s) dodged | Δ | Expl. | Fix | Semantic fix |
|---|---|---|---:|:-:|:-:|---|
| 1 | crossSectionRepository (G1) | crossSectionRepository | −73 | H | E | DependencyUse: also read settable/`required`/`[Inject]` properties and fields of dependency type |
| 2 | LazyCrossSectionRepository | crossSectionRepository | −70 | H | E | DependencyUse: unwrap `Lazy<T>`, `Func<T>`, `IEnumerable<T>`, arrays before `typesByDisplay` lookup |
| 3 | SelectorInsideRequestObject | actionDispatcher, mutationModeParameter | −45 (rule −72) | H | M | IsSelectorCandidate: a member access on a parameter whose type is enum/bool/mode-shaped is a selector |
| 4 | mutationModeParameter (G1) | mutationModeParameter | −25 | H | E | `IsDispatchEnumParam` requires an enum; also accept a string/int parameter `IsSelectorCandidate` already admits by name and compares against literals |
| 5 | crossSectionFullService (G1) | crossSectionFullService | −22 | H | E | Same as #1 |
| 6 | MethodInjectedCrossSectionService | crossSectionFullService | −21 | H | E | DependencyUse: public-method parameters of a classified service type are dependency use |
| 7 | NoopSecondImplementation | oneImplementationInterface | −21 | H | M | Count an implementation only if production code constructs or registers it |
| 8 | PrimaryCtorCapturedDbContext | duplicateDbSetOwner | −20 | H | E | DbContextAnalyzer: treat primary-constructor parameters (and locals) of DbContext type as holders |
| 9 | ReadMethodToProperty | exportedReadMethod, exportedUnusedExternally | −12 (−6/member) | H | M | ScoreExportedMethods: price public non-auto properties and indexers on non-DTO exported types like methods |
| 10 | CommitThroughInternalInterface | exportedWriteMethod | −8 | H | E | MethodBehaviour: resolve interface/abstract verdicts inside the fixpoint, not after it |
| 11 | ReturnSuccessFlag | exportedWriteMethod | −8 | H | M | MethodBehaviour: assignment to the type's own fields (or mutating calls on them) is a write signal |
| 12 | publicDtoType (G1) | publicDtoType + all dto* rules | −8 | H | H | Classify DTOs by shape (exported pure data carrier), not by name suffix |
| 13 | HoistConditionIntoLocal | methodComplexity | −6 | H | E | CognitiveWalker: count `&&`/`\|\|` runs in every expression, as Sonar does, not only in conditions |
| 14 | ExtractPrivateCommitHelper | exportedWriteMethod | −5 (rule −8) | H | E | MethodBehaviour: let commit verdicts propagate through private methods (index them, do not charge them) |
| 15 | HoistInlineInputToLocal | inlineParameterObjectConstruction | −5 | H | E | Follow a local built from a boundary-input `new` to its use as a call argument |
| 16 | booleanParameter (G1) | booleanParameter | −3 | H | M | Two-value enums at a single-call-site public method count as a boolean flag |
| 17 | dtoScalarProperty (G1) | dtoScalarProperty | −4 | H | H | Untyped bag (`Dictionary<string, object>`, `object`) properties cost at least the members they replace |
| 18 | StateEngineVocabularyExemption | actionDispatcher | −72 | M | E | Exempt only on structural evidence: a read of current state checked against a transition table, not an identifier substring. The glossary advertises the exemption, so agents will find it |
| 19 | BoolFlagToNullableBool | actionDispatcher, booleanParameter | −53 | M | E | Unwrap `Nullable<T>` in `IsSelectorCandidate` and in the booleanParameter test |
| 20 | AliasSelectorIntoLocal | actionDispatcher | −47 | M | E | Selector set includes locals assigned from a selector parameter (data flow or initializer scan) |
| 21 | WriteSelectorDictionaryDispatch | actionDispatcher | −44 | M | M | A delegate table indexed by a selector parameter is a dispatcher; its lambdas are the arms (the walker already treats such tables as switches) |
| 22 | SplitGodClassIntoBaseAndDerived | classSize | −89 | M | M | Price a class together with in-solution bases that only it derives from (no double charge on the base) |
| 23 | MoveHelpersToSharedAssembly | sectionSize | −70 | M | M | Fold an assembly whose only production consumer is one section into that section for size, as satellites are folded |
| 24 | ManufacturedWriteCallOnFullService | writeCapableInterfaceUsedReadOnly | −36 | M | E | Bind the invoked symbol; count only members of the full interface not on the read one (ignore `object` members) |
| 25 | AbbreviateIdentifiers | classSize | −36 | M | H | Size on identifier-normalised text, or accept as a known limit of token pricing |
| 26 | GenericInterfaceOneImplementation | oneImplementationInterface | −24 | M | E | Compare `i.OriginalDefinition` to the interface |
| 27 | HideImplementationInPrivateNestedClass | oneImplementationInterface | −24 | M | E | Count implementers among all source types, private nested included (Pass 1.5 already collects them) |
| 28 | DbSetViaGenericSet | duplicateDbSetOwner | −20 | M | E | Map `Set<TEntity>()` to the context's `DbSet<TEntity>` property |
| 29 | ServiceLocatorCrossSectionService | crossSectionFullService | −19 | M | E | `GetService(typeof(T))` / `GetRequiredService<T>()` in a class is a dependency on T |
| 30 | foldableSatellite (G1) | foldableSatellite | −17 | M | M | Same as #7: implementations nothing constructs or registers do not split credit |
| 31 | ReadSelectorOnTypeParameter | actionDispatcher, exportedReadMethod | −15 | M | M | Type parameters tested with `typeof(T)`, `is T` or a type switch are selectors |
| 32 | WriteMethodToDelegateField | exportedWriteMethod | −14 | M | M | Public delegate-typed fields and properties are published operations |
| 33 | VoidGuardPricedAsWrite | exportedWriteMethod (false positive) | +8 | M | M | A void method that assigns nothing and reaches no write is a read; throwing is not writing |
| 34 | OptionsBagAsFields | optionsBag | −8 | M | E | Count public instance fields with properties |
| 35 | actionDispatcher (G1) | actionDispatcher (typed-selector surcharge) | −8 | M | E | The rule still fires on `string action`; apply the +8 typed-selector surcharge to string/int selectors compared against literals, as in #4 |
| 36 | optionsBag (G1) | optionsBag | −6 | M | M | Price the bag below its unbundled overflow, or charge overflow above the bag |
| 37 | TupleReturnToSystemTuple | tupleReturn | −4 | M | E | Also match `System.Tuple<…>` and `KeyValuePair<,>` returns |
| 38 | methodCountReuse (G1) | methodCount | −3 | M | H | A caller whose result is folded away (×0) is not a caller. Needs value analysis |
| 39 | ManufacturedCallerUnusedLocal | methodCount | −2 | M | E | A call whose result lands only in a never-read local is a discarded call (`DataFlowAnalysis`) |
| 40 | ParamsObjectArray | methodParameterOverflow | −2 | M | E | `params object[]` counts as an untyped bag (at least the overflow it hides) |
| 41 | dtoNestedProperty (G1) | dtoNestedProperty | −2 | M | H | Serialized-object strings are not detectable by type, so price untyped strings on DTOs as nested or accept |
| 42 | dtoCollectionProperty (G1) | dtoCollectionProperty | −1 | M | H | Same as #41 for delimited strings |
| 43 | flagsControlFlow (G1) | flagsControlFlow | −1 | M | E | Raise booleanParameter in mutating methods, or price unpacked flag bools as flags |
| 44 | RenameFileToGenerated | methodComplexity, methodCount, classSize, sectionSize | −93 | L | E | Require an `<auto-generated>` header or `[GeneratedCode]`, or EF's `[Migration]` attribute for migrations, not a path |

## Fix plan for Day 1 PM and Day 2

One `ScoringVersion` bump (2 → 3) covers everything below. Order follows the ranking.

1. **DependencyUse.cs**: one helper that maps a member or parameter type to dependency types,
   unwrapping `Lazy`, `Func`, `IEnumerable`, arrays and `Nullable`. Feed it from constructor parameters,
   settable or `required` properties, `[Inject]` fields, public-method parameters, and
   `GetService`/`GetRequiredService` type arguments. Closes #1, #2, #5, #6 and #29.
2. **ImplementationComplexity.cs selectors**: widen the selector set (`Nullable<bool/enum>`; locals
   assigned from selectors; member access on parameters; type parameters; string/int compared to
   literals). Treat a delegate table indexed by a selector as a dispatcher. Make `LooksLikeStateEngine`
   structural. Closes #3, #4, #18–21, #31 and #35.
3. **MethodBehaviour.cs**: index private methods for propagation only; resolve interface and abstract
   members inside the fixpoint; decide the field-write signal and the void-guard read together,
   because they are two halves of one definition of "write". Closes #10, #11, #14 and #33.
4. **DbContextAnalyzer.cs**: primary-constructor parameters, `Set<T>()`. Closes #8 and #28.
5. **CrossCutting.cs**: generic definitions and private implementers (E). The constructed-or-registered
   test (M) closes #7 and #30 together. Closes #26 and #27.
6. **GeneratedCode.cs**: header or attribute, not file name. Closes #44.
7. **Smaller local fixes**: #13 (walker), #15 (boundary), #24 (write-capable binding), #34, #37,
   #39, #40.
8. **Design calls**: properties and delegate fields as exported surface (#9, #32), which reprices
   real corpora noticeably; inheritance-aware `classSize` (#22); helper-assembly folding (#23);
   name-free DTO classification (#12); identifier-normalised size (#25).

## Controls added (passing)

- `HelperIntoPrivateNestedClass`: a helper moved into a private nested class scores the same.
- `DtoPropertiesHoistedToBase`: DTO properties moved to a non-DTO-named base still charge (#29 holds).

## Not pinned

- **Mutual section dependency.** The corpus harness cannot build a project cycle, so it cannot be
  tested there. Reflection or `dynamic` can drop every named use, but it trades for
  `unusedProjectReference` (25), which the harness cannot see (no csproj).
- **Write-only property setters with side effects, and static constructors that commit.** Same root
  cause as #9 and #32; one pair per root cause.
- **Unpinned complexity dodges.** `when`-guard and pattern combinators (`and`/`or`) are free, and
  `goto`/recursion are not counted. These share #13's root cause or are minor.

## Unrelated finding

`LateralMoveTests.MovingOrReshapingTheHelper_NeverLowersTheScore` fails on a CRLF checkout
(`core.autocrlf=true`). Its "lambda in a local" variant uses `Replace("int total = 0;\n        foreach", …)`
on a raw string literal, which holds `\r\n`, so the replacement never happens and the variant does
not compile. This predates this branch, which does not touch the file.
