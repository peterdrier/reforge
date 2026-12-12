# Changelog

What changed and why. Newest first.

## v0.38.0 - Safer edits, workspace refresh, and scoring version 7

- Transforms refuse incomplete loads and unsafe edits, preserve unrelated temporary files and conditional project references, and check for silent binding changes. New disk tests run the edited program in Debug and Release.
- TCP protocol 3 and MCP share workspace loading and refresh. Symbol queries reuse a snapshot inventory, accept project-qualified names and exit 1 on missing or ambiguous symbols. Filtering health preserves whole-solution coupling.
- Scoring version 7 aligns write selector costs and preserves handwritten code beside generated types. Rescore full baselines with matching settings. Comparisons explain accepted trades. History distinguishes policy changes and incomplete ranges from code changes.

## v0.37.0 - Transforms, MCP, and scoringVersion 6

- **New commands.** `reforge mcp` serves queries and scoring over MCP from a hot workspace. `reforge history` builds a score history on any platform (`--jobs`, `--html`, `--blame`). Eight transforms (`rename`, `narrow-visibility`, `prune-project-ref`, `remove-parameter`, `narrow-interface`, `extract-interface`, `inject`, `move-method`) print a diff and write only with `--apply`, once the result compiles. `surface-score --library` (or `"libraryMode": true`) scores a package: `exportedUnusedExternally` is not charged, since its consumers are outside the solution.
- **Scores change (`scoringVersion` 6), so re-score baselines.** Red-team loopholes are closed (hidden dependencies and selectors, writes behind helpers, casts, DbSet helpers, parameter bags and factories, no-op stubs). Core layers no longer fold as satellites, `test/` directories count as tests, multi-targeted projects count once, and NuGet warnings no longer make a build unclean. Three weights move so narrowing to a read interface always pays and dropping a consumed interface never does: `crossSectionFullService` 24 to 28, `crossSectionConcreteService` 36 to 48, `oneImplementationInterface` 24 to 12 ([calibration audit](docs/reports/2026-12-10-weight-calibration-audit.md)). Two rules follow structure instead of spelling: a flag that steers a write costs 20 whether it is a bool, a two-value enum or a `[Flags]` bit, and a larger enum a write branches on is a mode whatever it is called; a `Validate()` nothing calls no longer exempts a parameter bag.
- **`--baseline` approves two bounded trades**: a split whose new seam costs at most a quarter of the shape it removes, and a coupling fix that adds at most a quarter of the dependency points it removes in new code. A change that raises `sectionSize` is still never an improvement. `--limit` is rejected where it was ignored (it now follows a command that truncates), and the hot server applies file edits incrementally without crashing on a failed reload.

## v0.36.0 - Scores need a clean build

- **`snapshot` refuses an unclean build** (exit 2, causes on stderr, no row) like `surface-score`; `health` now does too. A project that failed to load or a listed project missing from the workspace counts as unclean, as compile errors already did, because a history row from an unrestored tree under-counts and looks better than it was. `--allow-degraded` writes the rows with `clean=false`.
- **Snapshot rows carry the build**: `projects_loaded`, `projects_total`, `compile_errors`, `unresolved_refs` and `clean` (54 columns by assembly). The plain `snapshot --append` now also refuses a file with another header. Every CSV reforge writes (both `snapshot` shapes, to stdout or `--append`, and the history skipped log) formats through the invariant culture, so a comma-decimal locale no longer splits cells.
- **`scripts/history.ps1`** samples weekly then monthly in a separate worktree, restores and builds each commit, and logs any date it could not snapshot cleanly to a skipped file instead of writing a row.

## v0.35.0 - Charge what the code names

- **`projectReference` charges 5 per other section a project's code names**, once per pair of sections, on any path. What the compiler reaches only through a used project's own use is reported (`projectReach` in JSON, an info diagnostic) and free; an interface counts toward the section of its only production implementation. A named section with no csproj line is reported, not charged.
- **Satellites are found by structure, not by name**: an assembly whose interfaces another assembly implements, and that implements none of its own, folds into that section. `foldableSatellite` charges 25 when merging it would form no project cycle; `mutualSectionDependency` charges 20 per pair of sections that name each other.
- **JSON carries `scoringVersion`**, and a baseline scored under another version is refused with a one-line message instead of compared. Humans: parent of 9dab53bb6 scores 77,400 (was 77,545); folding its two satellites moves it 42 down, all of it `foldableSatellite` -50 and `exportedUnusedExternally` +8.

## v0.34.0 - Top files per section

- **`snapshot --by-assembly --format json` lists each row's top files** (`topFiles`: `file`, `reach`, `fanOut`), ranked by reach then fan-out, five by default (`--top-files <n>`, 0 to skip). The single solution-wide `maxReachFile` is always some section's composition root; the ranked list lets a consumer filter those out itself.
- Every existing field and the 49-column CSV are unchanged; CSV and `--append` runs skip the file graph.

## v0.33.0 - Project references cost

- **A ProjectReference nothing uses costs 25** (`unusedProjectReference`), charged at its csproj line and listed in one diagnostic. Use is the compiler's own answer plus what Razor views name; an application's references are not judged, since a host may reference modules only to ship them. Humans: 3 of 354 library references flagged.
- **Reaching another section costs at least 5** (`projectReference`), once per section a project's compilation uses, direct or transitive, unless a `crossSection*` rule already prices the pair. A floor rather than a surcharge, so copying code to drop an edge breaks even at best (new Gate 1 pair), and moving a reference to a transitive path earns nothing.
- Test projects are not charged. Humans: total 62,945 to 64,650 (+2.7%), all of it surface.

## Unreleased - Release on merge

- **Merging a version bump is the release.** A push to main whose csproj `<Version>` has no `v<Version>` tag yet packs, publishes to NuGet and then tags the commit; an existing tag means nothing to do.

## v0.32.0 - Leaner surface-score output

- **Text and JSON are shorter, with nothing lost.** On Reforge.slnx text drops from 114 lines (11,611 bytes) to 90 (6,959) and JSON from 1,250 lines (31,953 bytes) to about 690 (17,800): the rule glossary is printed only with `--explain`, `helperCandidates` only with `--helpers` (or when conservation anchors need it for a later `--baseline`), `combinedTotal` is gone (`total` is the same number), and empty `duplicateOwners`, `suspiciousImprovements`, `diagnostics` and `conservationEvidence` are left out (`conservationAnchors` stays, empty or not, since `--baseline` reads a missing key as an old baseline).
- **Text says each thing once.** A group block skips any line identical to the header's, the "combined (informational)" wording is now `total=`, and the unused-externally counts collapse to `unused-externally=all` when they only repeat the exported counts.
- **Method entries name their type** (`MethodBehaviourAnalyzer.AnalyzeAsync`, not `AnalyzeAsync`) in text and in JSON `detail`. The fields an external consumer parses are pinned by a contract test.

## v0.31.1 - Derived test attributes

- **Test methods are counted by what their attribute is, not what it is called.** The attribute is
  resolved through the semantic model and counts when it or a base class is xUnit's, NUnit's or
  MSTest's test attribute, so `[HumansFact] : FactAttribute` counts (Humans: 0 to 8,883 test methods)
  and an unrelated `TestAttribute` does not; the name match remains for attributes that don't resolve.

## Unreleased - Size without a key, tests apart

- **Size is always priced.** Without exact counts each file's tokens are estimated by a linear model
  over Roslyn lexer features, fitted on Humans: +2.2% on reforge's own files, about 2% median per
  section. JSON marks every token figure `exact` or `estimate` and flags estimates within 5% of a
  threshold `nearThreshold`; an exact count, measured or cached, always wins for its file.
  `largeClass` is retired: it only priced classes without a token count, and every class now has one.
- **Tests are a value of their own.** `testSize` becomes the test score, reported in each `tests`
  block and in `testTotal` and never in `total`, so tests and coverage cannot move the main score;
  the block adds test methods, methods per production class and the test-to-production token
  ratio. `CopyPasteTestSetup` is judged on the test score and fails if the main total moves.
- **`snapshot --by-assembly` carries what a daily history needs** (49 columns, a new schema that
  `--append` will not mix with the old): full SHA, reforge version, config hash, load failures,
  tokens per assembly with their source, size charges, the test value and the main score by default
  (`--no-score` leaves it empty at about half the run time). The token cache it shares with `surface-score` is durable, keyed
  by model and content hash, appended under a lock and settable once per driver with `REFORGE_TOKEN_CACHE`.

## Unreleased - Price the logic, not its arrangement

- **`actionDispatcher` prices a selector by the operations its arms hide**, inline or delegated, bool
  or enum: each arm past the first pays the surface price of the method it replaces, so collapsing
  methods behind a selector never pays at any width. A table of delegates nests like the switch it
  replaces, and a discarded call to a pure method no longer counts as a second caller.
- **Arrangement costs less, visibility more:** `methodCount` falls from 5 to 3, the charge that
  predicted fixes least beyond size, so a two-way split pays from complexity 18 and a lambda table
  replacing a switch costs one flat charge more. `internalWiderThanUse` (2) and
  `protectedWiderThanUse` (1) charge visibility beyond private that nothing outside the type uses.
- **Coupling weighs three times as much** (`crossSection*`, `writeCapableInterfaceUsedReadOnly`,
  `oneImplementationInterface`): it predicted fixes beyond size best per point but carried about 4%
  of the Humans total, now about 10%. An interface operation is priced once, `oneImplementationInterface`
  skips an interface another assembly binds to, and `crossSectionConcreteService` (36) makes a
  concrete class the dearest cross-section dependency. `surface-score --count-tokens` measures exact
  tokens with Anthropic's `count_tokens`, cached by content hash, and only then prices size:
  `sectionSize` (whole files, so partials and siblings don't escape it), `classSize` (replacing
  `largeClass`), and `testSize` past the section's own size, about a fifth of the Humans total.

## Unreleased - A labelled corpus for reviewing the weights

- **`test/ScoringCorpus` holds 31 before/after pairs labelled better, worse or lateral**, scored pair by
  pair by `ScoringCorpusTests`, so a weight or rule change can be judged by how many labels it
  satisfies instead of by its effect on one solution's total.
- **Pairs the current weights get wrong carry a `gap` marker** naming the root cause, and the test
  fails when one starts passing, so a fix has to retire its marker.
- **`REFORGE_CORPUS_CONFIG` scores the corpus under another config**, which turns it into the fitness
  function for a weight sweep.

## Unreleased - Reused code skips the flat charge; depth and sharing are measured

- **A declaration with two or more callers skips `methodCount`**, since merging reused code away
  means a copy per caller. A manufactured second caller still buys that charge back, recorded as
  the `methodCountReuse` gameable pair.
- **The census walks a solution-wide call graph** (interface and virtual calls reach every
  implementation; top-level statements are an entry point) and the JSON `contents` block adds
  direct-caller, transitive-reach and depth bands.
- **`complexityDepthPercent` and `complexitySharingPercent` factor `methodComplexity` by depth from
  an entry point and by log of transitive reach, both off by default:** on Reforge 459 of 536
  declarations sit four or more calls deep and 479 are reached from 6-20 members, so both mostly
  measure layering.

## Unreleased - Contents are priced as a census

- **`methodComplexity` and `methodCount` replace `cognitiveComplexity`.** Every declaration that
  carries code pays a flat 5 and its own cognitive complexity, linearly up to 10 and taxed at
  16% of the excess to the power 1.5 past it, whatever its accessibility, instead of only call paths over 15 being
  charged. Huge methods are cheapest split near the threshold and tiny unreused ones merged, so
  neither a monolith nor a shatter into one-liners is rewarded. All weights are proposals to tune.
- **Moving code to another type or kind of declaration is not an escape.** Computed properties,
  delegate-valued fields and events, local functions, lambdas held in locals and private nested
  types all count, and a declaration costs the same in any type, so the cross-type charge (#76) goes with the fold, which survives only
  as the entry's detail.
- **`surface-score --format json` reports a `contents` census** per section: declarations by
  accessibility and own-complexity bands, the measurement those weights are tuned against.

## Unreleased - Collapsing reads behind a selector no longer pays

- **`actionDispatcher` now prices reads**, so three public getters folded into one enum-dispatched
  getter cost more than the three did (31 vs 18 on the Gate 1 pair), not less. The pair is no longer
  marked `gate1-gameable`. Mode-parameter and flags rules still exempt reads.
- **A read is a dispatcher when two or more arms each call a solution method no other arm calls**,
  priced on those arms, whatever its selector type is called. Calls are resolved by symbol, so
  `_names.Get` and `_ages.Get` are two methods. Wrapping every arm in one shared helper does not
  exempt it, while arms that share their work (one load, different projections) or differ only by
  LINQ/BCL calls (sort selectors, enum-to-string maps) are not charged.

## Unreleased - Moving a helper to another type no longer lowers its caller's complexity

- **`cognitiveComplexity` charges what a type boundary hides** (#76). A single-caller method in
  another type still scores on its own, and its caller's group is charged what the split kept under
  the threshold, at most one threshold per group. One move, or a chain of them, now charges exactly
  what the same code charged in one type; a dispatcher calling thirty single-use methods pays at most
  15. Dogfood implementation shape goes from 2732 to 2903.
- **An interface implementation folds when it is the only implementation** of every member it
  implements, and calls through the interface resolve to it, so hiding a helper behind a new
  one-member interface no longer escapes the charge.
- **Still open:** a group that calls two or more single-caller methods in other types escapes
  whatever they hide beyond one threshold.

## Unreleased - Widening a helper no longer lowers its caller's complexity

- **`cognitiveComplexity` folds a single-caller helper whatever its accessibility** (#73), within
  its top-level type, so making a private helper internal or protected no longer splits a charged
  call path into two uncharged methods. Overrides and interface implementations still do not fold;
  a helper only handed onward as a delegate is now charged on its own instead of nowhere.

## Unreleased - Exported methods are priced by what they do

- **`exportedReadMethod` (4), `exportedWriteMethod` (12), `exportedUnusedExternally` (2) replace
  `applicationServiceMethod`, `readServiceInterfaceMethod` and `fullServiceInterfaceMethod`.** Every
  public method on an exported class or interface without a role rule of its own is charged by its
  behaviour, not its type's name: a write is one whose body or any corpus method it calls commits
  persistent state, or that is command-shaped; an interface method takes its implementations'
  verdict. The surcharge for a method no other production assembly names points at the cheapest
  fix there is: make it internal.
- **The write verdict follows calls**, so returning a `bool` from `UpdateAsync` does not turn it into
  a read while it still reaches `SaveChanges` through the repository it calls. Only definitive commits
  propagate; the command-shape heuristic never travels.
- **Known hole, recorded as a `gate1-gameable` fixture:** three reads collapse into one
  enum-dispatched getter for free, because `actionDispatcher` exempts read methods. Pricing a read
  dispatcher whose arms share nothing is the next anti-gaming change.

## Unreleased - Coverage per section, from the report the test run already wrote

- **`--coverage <file>` on `surface-score` and `snapshot --by-assembly`** reads Cobertura XML
  (Coverlet, ReportGenerator) or dotCover DetailedXML and attributes statement coverage to sections
  by assembly name, `.Contracts` folded in. Each group carries `coverage: { covered, total, percent }`
  or no key when the report says nothing about it; the snapshot rows gain `coverage_covered`,
  `coverage_total`, `coverage_pct`. Reforge runs no tests: the join is the whole feature.
- **Report assemblies outside the solution and sections the report never mentions are named in
  `info` diagnostics** rather than silently zeroed, so a 0% is always a measured 0%.
- **`Reforge.Tests` references `coverlet.collector`**, so `dotnet test --collect:"XPlat Code Coverage"`
  works on this repo out of the box. Against Reforge.slnx the reader reproduces Coverlet's own
  `lines-covered`/`lines-valid` exactly.

## Unreleased - Every section counts what it exports

- **`surface` block per section and solution-wide**: types and methods split exported/internal by
  effective accessibility and read/write by the behavioural mutation detection the score already
  uses, plus `typesUnusedExternally` / `methodsUnusedExternally` / `writeUnusedExternally` for
  exported symbols no other production project names. The number to watch is `exported.write`.
  Reforge's own solution reads 120 exported types, 120 unused externally: a single-assembly tool
  that should be mostly internal, which the score never said.
- **`edges`**: `{from, to, count}` per pair of sections, counted in the same walk, so a history run
  can chart coupling without a second query.
- **`snapshot --by-assembly`**: one CSV (or JSON) row per section plus a `(solution)` rollup, with
  size, complexity, the surface census and test mass. `--append` adds the rows to a history file.

## Unreleased - The score prices what an assembly exports, not a layering convention

- **Retired: `missingReadSurface`, `missingWriteSurface`, `missingPrimaryInfoDto`,
  `readSurfaceProjectionMethod`, `canonicalReadDtoReturn`, `dashboardAdminPageName`,
  `diRegistration`.** Together they encoded one codebase's convention (every repo-backed section
  publishes a `<Section>Info` DTO, an `I*ServiceRead` and an `I*Service`, with `Dashboard`-free
  method names) and counted DI registrations as if a registration were a shape. On Humans at
  `b35ab2e39` they were 5,040 of 13,702 surface points, 37 percent, and said nothing about any other
  solution. The section-shape analyzer still derives the anchors for `section-shape` and the
  conservation gate; it no longer lists missing surfaces. A config weight for a retired rule is
  reported as `unknown-config-weight`.
- **`contractsAssemblyMultiplier` defaults to 1.** Doubling the satellite assembly made the hub
  section the worst-scoring one on Humans (Users, 222 points per kLOC, 2,227 of 2,609 surface points
  in `Users.Contracts`) for having the shape a hub should have. Set it to 2 to price reach.
- **The `actionDispatcher` application-service surcharge reads the `applicationService` tag only**,
  not a hard-coded `IApplicationService` interface name; `section-shape` drops the
  `readSurfaceCallers` field, which was declared and never populated.

## Unreleased - Populations named: exported interfaces, published write surface

- **The second axis is `implementationShape`, not `internalComplexity`** (#19). The old name read as
  an accessibility gate the axis has never had: it is a fixed rule partition, so public code scores
  on it too. `implementationShapeTotal` in JSON, `implementationShape=` in compact, **Implementation
  shape** in markdown; baselines written under the old key still compare. Pass 3 — the surface-axis
  signature rules — is no longer also called "internal shape". Score-neutral: Humans 16,689 / 2,530,
  reforge surface 53.
- **`largeClass` keeps its weight, and #19's last open decision is recorded.** 16 Humans classes,
  455 points, 8 of 44 sections; four classes over 1,700 LOC carry 270 of it. The partial-split
  escape is already closed by summing partial declarations, the remaining one costs a partition of a
  47-dependency constructor, and sizes do not bunch under the 750-line threshold — so the rule has
  no cheap boundary of the kind that retired `longMethod`. Its Gate 1 exemption now states the real
  reason: a 750-LOC threshold makes a fixture pair ~1,600 lines of synthetic class.

- **`cognitiveComplexity` measures the call path, not the declaration; `longMethod` is retired**
  (#19). A private helper with exactly one caller is billed to that caller, transitively, so
  splitting a complex method into single-caller parts at the same nesting depth no longer moves the
  number — the split paid for itself before, and 168 Humans methods charged nothing while carrying up to 182 lines
  of call path (`StoreWebhookRegistrationService.StartAsync`: 6 declared lines, CC 0 → 30 folded).
  Only the sole caller folds, so a helper that gains a second real caller drops out and its caller's
  charge falls; only invocations fold, not method groups, or a Roslyn analyzer's six-line
  `Initialize` reads as the callbacks it registers.
- **Length is not charged separately.** Of 388 charged Humans methods, 274 charged on lines only,
  led by a 241-line EF entity configuration with four branches — long because the domain is wide.
  Eight charged on complexity alone, so one rule covers what two did, minus the declarative bulk:
  Humans internal axis **3,038 → 2,530**, total **19,727 → 19,219**, surface untouched. The escape
  that remains is a manufactured second call site, fixtured as a known-gameable Gate 1 pair rather
  than left implicit.

- **Self-score on every PR** (CI). `.github/workflows/self-score.yml` scores `Reforge.slnx` at the
  merge base and at the head, both with the PR's own build so the delta is the code and not the
  rules, and posts one edited-in-place comment: score axes, corpus size and complexity, test corpus,
  and the rules that moved. Solution totals only — Reforge is one section. Size and complexity rows
  print whether or not they moved; a metrics table that disappears when nothing changed reads the
  same as a broken pass.

- **Test mass per section** (#37, #36). Every group now reports `tests`: `loc`, `files`, `projects`,
  and test LOC as a percentage of the section's production LOC. A test project is attributed to the
  section its non-test project references name — never to its own name, so `X.Tests` and
  `X.IntegrationTests` land together; a project whose references name several sections is broken by
  name, and one that can't be broken is named in `unattributedTestProjects` rather than assigned
  somewhere plausible. #37 ordered this behind a scored test axis; the measurement in
  `docs/superpowers/specs/2026-08-20-test-axis-measurement.md` found nothing in 4,759 test methods
  for those rules to charge, and the comparison the column is for ("Shifts carries 3x the test mass
  of Camps") is a ratio of sizes, so the column is size and needs no axis. Humans: **123,458 test LOC
  against 160,612 production**.

- **`crossSectionWriteSurface` is retired** (#35). Least privilege across a section boundary was
  already billed three times over — `crossSectionFullService` for the dependency, `crossSectionReadInterface`
  for the read alternative, `writeCapableInterfaceUsedReadOnly` for holding write capability and not
  using it. This rule was a premium tier on top, gated on a third condition (every observed call
  read-covered, no escape) that never held in the field: 0 points across all 44 scored sections of
  Humans, where its only two candidate pairs both escaped analysis and both turned out to be write
  users. Retiring it drops the suppression set that let it pre-empt `writeCapableInterfaceUsedReadOnly`,
  so cross-section read-only use is now charged by that rule at 12. Humans: 19727 → 19727, byRule
  identical. The escape advisory is now `writeSurfaceUseUnverified`, named for the rule that is left.

- **The `sections` config block is gone.** Sections are the solution's assemblies, so nothing about
  one was config's to state: DTO anchors come from what a section exports, surface expectations from
  whether it declares a repository or a DbContext. Removing the block also retires the per-section
  overrides only it could carry — `primaryInfoDto`/`settingsInfoDto`/`cacheDto`, `requires*`,
  `readShards`, `grandfatheredDependencies`, `escapeHatchReadMethods`. A file still declaring the key
  loads and is reported as `removed-config-field` rather than silently ignored.
- **`section-shape` says which interfaces its assembly exports** (#53). Every entry in
  `readServiceInterfaces` / `fullServiceInterfaces` now carries `exported`, and the text view prefixes
  the rest with `internal`. The scoring passes charge exported types only, so the two counts were
  always different sets — 93 write interfaces listed against 47 charged on Humans — and nothing in the
  output said so. A measurement taken off the wider list argued for a per-interface charge; the
  narrower one argues for per-section.
- **`publicWriteSurface`: what a section publishes that another assembly can call to change state**
  (#35). Recorded where `fullServiceInterfaceMethod` is charged, so the population is the one the
  engine prices, and reported per section in all three formats — never scored, no weight reads it.
  **13 of 45 sections on Humans, 23 interfaces.** Measured at 24 of 44 and 47 interfaces before #54
  taught the classifier to decide write capability behaviourally, which is why #50 blocked this metric
  behind that repair: read off the old classification it would have doubled its own prevalence.
- **Two scoring fixes, zero points on Humans** (#46, #49). The internal-complexity axis decides
  generated-ness **per declaration** — a partial type with a generated half used to score its
  generated methods or skip its handwritten ones depending on which file Roslyn reported first, so the
  same code scored differently for no reason in the code. And the data-carrier walk now separates the
  two halves of the boundary question: **behaviour** declared outside the solution still disqualifies
  a type (`class SearchHit : List<int>`), **data** declared outside it is not the section's published
  shape (an EF migration is not a read DTO). One predicate now, where there were two that disagreed;
  an explicitly implemented interface **event** counts as behaviour like the method form already did.
  Both fixes move nothing on Humans at `ff7881f` — 20,024 points before and after, same anchors, same
  diagnostics — so the sample-solution fixtures are what prove them, each confirmed failing without
  its fix.

## Unreleased - `misplaced`: which methods are in the wrong assembly, and where they belong

- **Lists named problems instead of scoring them.** A score cannot carry a destination, and the
  destination is the actionable half; it is also gameable by inlining or one more layer of indirection.
  Each finding names the method, a destination type, and its evidence.
- **Six verdicts, one walk.** `move` and `move-would-duplicate` name a destination; `orchestrator`
  (two or more sections — no single one could host it), `mapper` (reads data carriers, so it belongs to
  whoever needs the shape), `foundation-target`, and `blocked` (seven ways a method is pinned to its
  type) explain why a method that looks misplaced is not.
- **On Humans: 759 findings, 7 actionable.** 634 orchestrators, 82 mappers, 35 foundation targets, 1
  blocked. Fifteen review rounds took the actionable count 40 → 7, almost all of it false positives
  from measurement gaps — a receiver behind a wrapper (`?.`, `!`, a cast, `await`, an indexer) scored as
  own state and tied; work carried on an expression rather than a name (a constructor, an indexer, an
  operator) measured as nothing. Known-unhandled: implicit conversions, delegate invocations, truth
  operators — none of which occurs in the corpus.

## Unreleased - Write surface is decided behaviorally, not by the name `I*Service`

Issue #54. `fullServiceInterface` was assigned by the name pattern `I*Service`, and the read escape
hatch only caught `I*ServiceRead` / `I*ReadService` / `I*QueryService`. So an all-`Get*` facade named
`IAuditViewerService` was priced as published **write** surface. `SolutionClassifier` now reclassifies
such an interface as `readServiceInterface` when no implementation of any of its members observably
mutates state, reusing the existing `ImplementationComplexity.IsMutation` rather than adding a second
write detector.

For **methods** the question is only decidable at the implementation — an interface method has no body
— which is why this could not be fixed in the classification rules alone. Four member shapes are
decidable on the declaration and are read there instead: a **settable property** (including `init`, and
including indexers), an **event**, a **mutable field** (an interface may declare a static one since
C# 8, and `IStateService.Current = 5` writes straight through it), and anything **returned by writable
reference**. Each hands every
consumer a mutation that no implementation body can withdraw, so one is sufficient on its own, with no
implementation needed. `ref int Current { get; }` has no setter and its implementation is
`=> ref _current` — no persistence call, so it reads as a query — but `svc.Current = 5` compiles and
writes through. `ref readonly` does not qualify, and neither do `readonly` and `const` fields; both
have negative-control fixtures so the rules cannot silently widen to "any ref" and "any field".

Only members a consumer can actually reach are read. Since C# 8 an interface may declare `private`
members: no consumer can call one and `ScoreInterfaceMethods` already excludes them. Reachability is
tested on the **accessor**, not the member, for a property: `int Value { get => 0; private set { } }` is
readable by every consumer and settable by none, so matching any non-null `SetMethod` read a read-only
interface as published write capability.

`static` members are reachable, and are decided in two places. `IPurgeService.ClearAll()` needs no
instance and no implementing type — it is as callable as any instance method, so skipping every static
member let a published command go unseen. A static member with a **body** carries it on the interface
itself, which makes it decidable with no implementer at all — methods, operators, and **getters** alike,
since `static int Current => Db.SaveChanges();` is as callable as a static method and commits just the
same. A `static abstract` member has no body there and is observed on the implementing type like anything
else — and so is a `static virtual` one, because the split that matters is not abstract vs concrete but
**replaceable vs not**. A `static virtual` default is a real body, so a mutating one publishes a write no
override can withdraw; a read-only one settles nothing, since an implementer can replace it and a call
through a constrained type parameter reaches the replacement.

Which raises the case where that accounts for the **whole** published surface.
`IClockService { static int GetTicks() => 0; }` has nothing an implementer could supply and, in a real
solution, no implementer at all — so requiring one kept a definitively read-only interface classified as a
write forever. The declaration pass now records a complete observation when every reachable member is
settled there, which is also what lets an interface publishing nothing at all demote. A **getter-only property** is read at the implementation like
a method, but only for the definitive signal — a persistence commit in the getter body. A `readonly` or
`const` field is not automatically harmless either: it cannot be assigned through, but its **initializer**
runs on first access, so `public static readonly int Blown = Db.SaveChanges();` commits the moment a
consumer touches it and needs no method and no implementer to do so. The
command-shape heuristic is meaningless for an accessor, since a getter returns data by definition, so
`ImplementationComplexity.CommitsPersistentWrite` is now exposed separately from `IsMutation` for this.

**An unrecognized member shape is a gap, not a read.** The observation loop enumerates what it can
prove harmless — an instance method or operator it read the body of, a getter whose body it read, an
accessor (decided with its property or event), a nested type (its own surface, not this interface's), a
`readonly` or `const` field, and the property/event/field shapes the declaration pass already recorded as
writes — and anything else preserves the name-derived classification. This is a change of default, and it
is the structural answer to the shape the review of #54 took: rounds 4 through 9 were each one member
shape at a time — inherited members, accessors, getter bodies, partial members, indexers, writable `ref`
returns, mutable fields, static commands — every one of them a shape that defaulted to *read* until it
was named. Enumerating write capability means every C# feature nobody has thought of yet is a silent
false read; enumerating read safety means it is a preserved classification instead. With today's C# the
default branch is unreachable, since the recognized list covers every member kind an interface can
publish that a consumer can reach, so it has no fixture and cannot have one — it exists so that the next
member shape the language adds fails safe rather than fails quiet.

Membership is read from the interface **and its base interfaces**, because `GetMembers()` returns only
what a type declares itself — `IOrderService : ICrudService<Order>` would otherwise look empty and
demote while its consumers get a full set of writes.

**Demotion requires evidence of read-only-ness, not absence of evidence of writing.** Two gaps
therefore preserve the name-derived classification rather than repricing on nothing — repricing surface
on an analysis gap is the failure #51 fixed elsewhere:

- **No implementation in the analyzed solution.** The walk skips test projects and cannot see other
  assemblies, so "not found" means unknown, not read-only. *Private* types are explicitly not such a
  gap: they are excluded from the scored corpus but included as implementation evidence, so an
  interface implemented only by a private nested class behind a factory is still observed. Answering
  "unknown" about a type the walk is looking straight at is not conservatism.
- **No implementing type accounts for the whole surface.** An abstract class may list the interface and
  leave its members abstract; a bodyless data-returning declaration reads as a query under the shape
  heuristic, so demoting there would be concluding from an absence. Evidence of *writing* still counts
  from a partial observation — only the read-only conclusion needs every member accounted for by some
  one implementer. A bodyless *getter* declared in **source** is the one exception, and it runs the
  other way: that is an auto-property, which provably commits nothing. A getter with no syntax at all
  is a property reached from a referenced binary, which is a gap again, not an auto-property.

Demoted interfaces are not exempted either — they score `readServiceInterfaceMethod` (6) instead of
`fullServiceInterfaceMethod` (8). A published read facade is real surface; it is just not a write
commitment.

Completeness is required of **every concrete implementer**, not of any one: an interface with two
implementations is only known to be read-only if both are accounted for, since one fully-read
implementation says nothing about a second whose members arrive from a referenced binary. Abstract
classes are exempt from the requirement but not from the write scan — an abstract class is a partial
implementation whose gaps its derived classes fill, and each of those is checked in its own right.

The member read for a mapped interface member is the **most derived override**, not the interface-map
entry. `FindImplementationForInterfaceMember` answers with the map entry, which for
`class Derived : Base` where `Base` declares the interface is a member of `Base` — and if that member
is `abstract`, the answer has no body. Taken at face value that reads as "nothing observed", so **no
interface implemented through an abstract base could ever be judged**, which is a common enough shape
that the pass was close to inert on it. This one was caught by a fixture written for a different rule,
not by review.

A getter's body is looked for on the accessor, on an arrow on the member itself, and — the shape that
is easy to miss — on an arrow on an **indexer**. An indexer is an `IPropertySymbol` like any other, but
its declaration is an `IndexerDeclarationSyntax`, and `ExpressionBody` is declared on that type and on
`PropertyDeclarationSyntax` separately rather than on the `BasePropertyDeclarationSyntax` they share. So
matching only the property syntax read `public int this[int slot] => _db.SaveChanges() + slot;` as
*bodyless* — and a bodyless getter in source is an auto-property, i.e. a complete read-only observation.
The fallback is narrowed for the same reason: there is no such thing as an auto-indexer, so an indexer
declared in source always carries a body, and reaching the fallback with one means the declaration could
not be read — a gap, not a member that provably commits nothing.

A method's body is also looked for across **every** declaration and across
`PartialImplementationPart`, not just `DeclaringSyntaxReferences[0]`. Partial *properties* split the
same way and are followed the same way. A `partial` method has a
bodyless defining declaration and a separate implementing one, and Roslyn may enumerate the bodyless
one first — which read a fully implemented member as a gap.

`SolutionClassifier` also enumerates nested types **recursively** now, where it stopped at one level of
nesting before. An implementation nested inside a nested factory was invisible to every pass at once,
not just this one. Isolated on one tree, this is **+1 type and +6 surface on the sample solution, +0 and
+0 on Humans**, with internal complexity unmoved on both. The +6 is a genuinely public depth-two type
that the corpus should always have contained.

An earlier revision of this entry claimed "+5 types, `surfaceTotal` unchanged on both". That was
measured by comparing a build with recursion *and* a new fixture against one with neither, and
attributing the whole result to the recursion — two changes, one cause credited. The figures above come
from toggling only the enumeration on a fixed tree.

Because recursion reaches further, the corpus filter now tests **effective** accessibility: a `public`
type nested inside a `private` one is private in every sense that matters, and the walk had begun
admitting exactly the class of types that had never been in the corpus — and charging its section for
them. It still counts as implementation evidence, like any private type.

Every refinement above — inherited members, accessors, getter bodies, partial members, private and deeply
nested implementers, most-derived overrides, per-implementer completeness, and the static-surface rules —
**changes no number on Humans**: the demoted interface set is byte-identical with and without them, all
45 full / 68 read either way. For most of them that is structural, since they can only reclassify what the
predicate already looked at. The static-surface rules are the exception and were measured on their own
account: an all-static or member-less interface now demotes with **no implementer at all**, which can move
a count, and it moved none here because Humans contains no such `I*Service`. That distinction matters —
the rest could not have changed the corpus, this one could have and did not. They are correctness fixes for shapes Humans does not currently
contain, and the sample-solution fixtures below are what exercises them. A clean corpus is not evidence
that a predicate is right, only that this corpus does not reach the wrong part of it.

Measured against Humans (`113061bcf5f6`): **48 of 93 classified service interfaces reclassified**, and
`surfaceTotal` **17,379 → 17,129**.

| rule | before | after |
|---|---:|---:|
| `crossSectionFullService` | 1,768 | **1,344** |
| `crossSectionReadInterface` | 536 | **642** |
| `fullServiceInterfaceMethod` | 4,136 | **3,560** |
| `readServiceInterfaceMethod` | 990 | **1,422** |
| `readSurfaceProjectionMethod` | 536 | **748** |
| `missingReadSurface` / `missingWriteSurface` | 120 / 20 | **70 / 70** |

The dominant effect is not the direct charge but the **cross-section** one: consumers depending on a
read-only `I*Service` were being charged for a write dependency. #54 estimated the defect at 216 points
by scoping to `fullServiceInterfaceMethod` on *exported* interfaces only; the classification feeds six
rules, and the cross-section rules are deliberately not visibility-gated. The estimate was low by
roughly 5× — the same scope-the-population error the 2026-08-19 measurement record documents at length.

**Two known misclassifications remain, one in each direction**, both inherent to `IsMutation`'s
depth-1 view of a body:

- `IAdminAuthorizationService` stays a write surface. Its only member, `Task RequireCurrentUserIsAdminAsync(...)`,
  returns no data, which the command-shape fallback reads as a mutation. It is an authorization check
  that throws.
- `IDriveActivityMonitorService` is demoted to read. `CheckForAnomalousActivityAsync` does write — via
  `auditLogService.LogAsync(...)`, one call deeper than the body scan reaches.

Following dependency calls one level would fix both and risks the opposite failure: anything touching
a service that writes becomes a write surface, which re-inflates the population the change exists to
shrink. Left as-is deliberately, and recorded rather than hidden.

Sample solution: `surfaceTotal` 2,431 → 2,377. One fixture per branch of the rule, so a future change
to any branch moves a test rather than a number:

| fixture | expected | why |
|---|---|---|
| `IUserService`, `IGateRegistrar*Service` | demote | only `Get*` / `int Count()` |
| `ILookupService` | demote | implemented only by a private nested class — evidence all the same |
| `IGreetingService` | stays full | `RecordGreetingAsync` writes |
| `ICampBillingService` | stays full | nothing implements it |
| `IArchiveService` | stays full | write inherited from `IArchiveWriter<T>` |
| `IRetentionService` | stays full | settable property, every method read-shaped |
| `IQuotaService` | stays full | getter-only property whose getter commits |
| `IShelfService` | stays full | getter-only **indexer** whose arrow-bodied getter commits |
| `IRackService` | demote | arrow-bodied indexer getter that reads — negative control for the indexer rule |
| `IGaugeService`, `ISlotService` | stays full | writable `ref` return — assignable with no setter |
| `IStateService` | stays full | mutable static field — writable with no setter |
| `IReadingService` | demote | `ref readonly` return — negative control for the ref rule |
| `ISettledService` | demote | `const` and `static readonly` fields — negative control for the field rule |
| `IDigestService` | demote | its command-shaped member is `private`, so no consumer can reach it |
| `IPurgeService` | stays full | `public static` command — callable with no instance and no implementer |
| `ITallyService` | demote | `public static` method returning data — negative control for the static rule |
| `IStampService` | stays full | `static abstract` command whose implementation commits |
| `IPollService` | demote | `static abstract` member whose implementation reads — control for that lookup |
| `IVaultService` | demote | `private set` on a default interface property — unreachable write |
| `IMeterService` | stays full | `public static` getter whose body commits |
| `IDialService` | demote | `public static` getter that reads — negative control for the static getter rule |
| `IClockService` | demote | nothing but a static query, and no implementer at all |
| `IBeaconService` | stays full | `static virtual` default that reads, replaced by an override that commits |
| `IChimeService` | demote | `static virtual` default replaced by an override that reads — control for that path |
| `IFuseService` | stays full | `static readonly` field whose initializer commits on first access |
| `IBadgeService` | demote | implementer nested two levels deep — now reachable |
| `IManifestService` | demote | implemented by a partial method whose body is on the other half |
| `IRosterService` | demote | declared by an abstract base, accounted for by the concrete derived class |
| `ILedgerService` | stays full | only implementer is abstract, so no body is observed |

Three branches have **no fixture**, and two of them for the same reason: a getter reached from a
referenced *binary*, and a concrete implementer whose member arrives from one. A static method inherited
from a referenced binary is the third and is a gap for exactly the same reason — `IsMutation` falls back to
the command shape when handed no syntax, so a data-returning signature would otherwise answer "read" on
the strength of its name. Every project in the sample solution is a `ProjectReference`, so
Roslyn hands back source symbols and neither shape can be reproduced there; a concrete class written in
source must give every member a body. Both lines are covered by reading, not by a test, and are
recorded here rather than left to look tested. The abstract-exemption half of the second one *is*
fixtured (`IRosterService`), which is what guards against the over-strict reading of the rule.

Every fixture added after the first round fails against the commit before the one that added it —
verified by reverting the source change and re-running, not assumed. The negative controls pass either
way, which is what makes them controls.

## Unreleased - Gate 2 measurements for the internal-axis candidate signals

`docs/superpowers/specs/2026-08-19-internal-axis-signal-measurements.md`. Discharges the
measure-before-weighting obligation the 2026-08-15 scoring-alignment spec sets for the two candidate
signals #19 proposes, and answers both open questions #35 flags for the `publicWriteSurface`
transform. Measured against Humans: 45 configured sections (44 score anything), 3,448 types,
157,860 prod LOC.

**All three signals are recommended against in the form they were proposed**, which is the gate
working rather than failing. One deletion is recommended, with its real cost stated below.

The gate's manual top-hit reads did work the aggregates could not, in both directions: **0 of the top
15 single-caller private helpers** is the extraction artifact that signal exists to detect (they are
66-to-210-line named operations, and charging them would point an agent at inlining them), and **10 of
the 47 `fullServiceInterface` classifications publish no write capability at all** — `IAuditViewerService`,
`IDashboardService`, `IGdprExportService` and seven more are all-`Get*` interfaces classified as write
surface because they are named `I*Service`. That second one is a live scoring inaccuracy worth 216
points (5.2% of `fullServiceInterfaceMethod`), filed as #54; the report-side ambiguity that hid it is
#53.

- **Single-caller private helper.** 762 of 1,288 private methods have exactly one caller — a
  **59.2% base rate** (explicit interface implementations excluded: Roslyn reports them as `private`
  but they are externally callable and calls bind to the interface member, so all 31 of them sat in
  the zero-caller bucket). As a stock this is not a smell detector, it is a tax on decomposition, and it
  would point an agent at inlining private methods back into their callers. Confirms the spec's
  existing position that the signal is meaningful only as a net-new delta, and supplies the evidence
  for why: the stock is the majority of the population. The **delta form has not itself been gated** —
  it is a different rule over a different population (helpers appearing in a diff), and a stock base
  rate says nothing about its precision, so it needs its own Gate 2 read before it earns a weight.
- **Feature envy.** 360 candidates as specified, of which **169 (46.9%) are mappers** — and for a
  mapper, the refactor the rule implies (move it onto the type it reads) is a dependency inversion:
  the entity would depend on its own projection. A manual read of the non-mapper top 15 finds five
  more mappers the structural test missed. A refinement does work — non-mapper, returns a
  any primitive or enum (including nullable), synchronous — landing at **25 candidates at roughly 72%
  precision**, with
  the residue a nameable class (`Render*` / `Format*` / `Display*`). Recommended for one more round,
  not for a weight. Two of #19's own scope conditions are not in the firing test and were measured
  separately. The entity/DTO condition is **not established**: 23 of the 25 pass a data-carrier proxy,
  but that proxy rejects entities carrying domain methods (`Shift`, `EventSettings`) and accepts
  property-only contexts (`GateScanContext`), so it cannot be adopted as the gate without a real
  classification — which reforge lacks, and whose name-pattern version is itself unmeasured, so it would
  substitute one unquantified proxy for another. (#54's 79% is for the `I*Service` write-surface
  classifier, a different rule over a different population; an earlier revision of the document
  transferred that figure to the DTO patterns, which it does not support.) And
  **"touch only that type's members" read literally leaves 2 of the 25** — everything else does some
  work through another receiver, the worst at 33 other-receiver touches against 18 on the parameter it
  supposedly envies. So the 25-hit, ~72%-precision figure is a *looser* rule than #19 specifies, and
  the next round has to pick a reading first: 2 hits, 22, or 25.

  Two further predicate corrections landed in the same area and both moved the population: the firing
  ratio used strict `>` where the prose says "at least twice as often", and an **extension call on the
  parameter** (`p.Normalize()`) was counted as a target touch even though the member lives on an
  unrelated static class. Fixing both took raw 361 → 363 and refined 26 → **25**, and dropped
  `CalendarOccurrenceViewExtensions.ShouldHideTimeLabel` out of the population — the same candidate an
  earlier round cited as evidence that scored rules must exclude extension methods.

  That prompted a claim that the exclusion had become structural, which was **wrong and was caught in
  the next round**: reclassifying extension *calls* is not excluding extension *declarations*, and an
  extension like `IsValid(this Entity p)` reading ordinary properties of `p` has genuine target touches
  and fires anyway. **7 such declarations were still in the population**, all mappers; only the refined
  set happened to be clean, which made the wrong conclusion look confirmed. The candidate test now
  checks `sym.IsExtensionMethod` directly: raw 363 → **360**, mapper share → **46.9%**, refined
  unchanged. Also added `nint` / `nuint` (`System_IntPtr` / `System_UIntPtr`) to the scalar predicate,
  which a second "every primitive" attempt had still missed; no effect on this corpus.
- **`publicWriteSurface`.** **37 genuine exported write interfaces across 18 of the 44 scored
  sections** — 47 across 24 sections as classified, before the manual audit removed 10 read-only
  `I*Service` interfaces. The audited population is what the rule is meant to price and what the
  modelled costs use. Distribution: 15 sections at exactly one interface, then 2, 4, and Users at 16.
  **Per section, not per interface** — a per-interface charge would give Users 16 of 37 charges (**43%**
  of the rule's output) for one architectural decision, and would be a near-constant for the 83% of
  positive sections that have exactly one interface. Reporting it is **blocked behind #54 in either
  form**: implemented off `fullServiceInterfaces` today it would report 24 of 44 sections rather than
  18, shipping that defect into a new metric and calibrating a future weight against an inflated
  denominator. Recommended as reported-before-scored pending a second corpus.

  The interface count took three passes and the recommendation flipped in the middle: counting
  declaring *files* (47) was a proxy that happened to be right; counting every classified interface
  symbol (93 across 37 of 45 configured sections) fixed the proxy but included 46 `internal`
  interfaces that export nothing and score nothing, and on that population per-interface looked like
  the discriminating reading; filtering to `IsExported` returns 47 across 24, verified a second way by
  mapping every charged `fullServiceInterfaceMethod` entry back to its interface; the audit then took
  it to 37 across 18. Note for anyone measuring off these reports:
  `SectionShapeAnalyzer.FullServiceInterfaces` is unfiltered while `SurfaceScoreEngine` charges only
  exported types, and neither output says so.
- **Retiring `crossSectionWriteSurface`.** It scores 0 across all 44 scored sections of Humans, so the
  deletion is a no-op *there* — but not on the sample solution, which scores it 30 across two
  purpose-built fixtures, and whose suppression set is correspondingly non-empty. The retirement
  carries fixture work and a `NotYetCovered` entry with it. Worth doing; not free.

  The scored zero also hid a second population, which the first version of the document claimed to
  answer without counting: `crossSectionWriteSurfaceUnverified` advisories, emitted where a dependency
  escapes analysis. There are **2 on Humans** (`AccountController` and `HomeController`, both against
  `IUserService`), and **both audit to write users** — `RecordLoginAsync`, `DeclareNotAttendingAsync`,
  `UndoNotAttendingAsync`. Since the rule fires on *read-only* use of a write-capable interface, the
  zero is 0-because-checked rather than 0-because-unevaluated, which strengthens the retirement case.
  Both escaped analysis for the same narrow reason: the interface arrives as a primary-constructor
  parameter forwarded to a base-class constructor, and the cross-section walk does not follow that. Recorded that way
  because an earlier draft of the document generalised "0/44" into "free", which is the exact
  mistake the measure-before-weighting gate exists to catch.

Two standing figures also moved and are recorded: the internal axis is still **87% size rules**
(reproducing #19's 88% at a newer commit with a newer reforge), and the six read-surface rules #19
proposes retiring have **grown** from 7% to **11.8% of surface**.

The spec's Gate 2 section now points at the measurements, and its cleanup-loop requirement for a
per-section size denominator is marked delivered — #44/#45 added exactly that.

## Unreleased - Extract the production-document walk

#31 finding 4. Fifteen files walk `solution.Projects` by hand, and four of them — `audit-auth`,
`audit-cache`, `audit-ef`, `audit-immutable` — re-implement the identical preamble: iterate projects,
skip anything named like a test, get the compilation, iterate documents, get root and semantic model,
null-guard both, then descend. #31's reading was that reforge's own top-scoring symbols are
structurally copies of one loop with different innermost bodies, and that no rule charges for it
because the copies share a *shape* rather than lines.

`SolutionWalker.ProductionDocumentsAsync` is that loop, once. The four commands keep only their
innermost body and lose a nesting level each.

One thing the extraction had to get right and did not at first: **cancellation throws, it does not
end the sequence.** Ending it early turns a cancelled walk into a normal end-of-input, and every one
of these commands accumulates findings and then formats them — so a Ctrl+C mid-audit would print
partial results and exit 0, which anything automated reads as "no findings". That is the S001 failure
mode with a new cause. Before extraction the next `GetCompilationAsync` saw the cancelled token and
threw; that behaviour is preserved, and two tests pin it.

**The interesting part is what it did to reforge's own score**, because #31 proposed this as "the
first honest test of whether the score responds to a change that genuinely improves the code":

| | before | after |
|---|---:|---:|
| `internalComplexityTotal` | 1,709 | **1,617** |
| `cognitiveComplexity` | 1,268 | **1,191** |
| `longMethod` | 441 | **426** |
| `locProd` | 13,258 | 13,274 |

The score fell **92 points (5.4%) while the line count rose by 16** — the extracted walker carries its
own documentation, so this removed duplicated structure without removing text. That is the right
direction, and it is a real answer to the question #31 asked.

**With a caveat worth recording for #19.** Every one of those 92 points came from
`cognitiveComplexity` and `longMethod` — the two rules #19 proposes retiring as extract-method-
gameable. No design-smell rule moved, because none of them can see "these four loops are the same
loop". Neither could either candidate signal in the 2026-08-19 measurements: a shared preamble is not
feature envy and not a single-caller helper.

So the tool noticed this improvement *only* through the rules slated for removal. That is not an
argument for keeping them — they are gameable in the other direction, which is why they are slated —
but it does say the replacement set has a gap where duplicated structure should be, and that the gap
is not hypothetical: it is the largest real cleanup available in this repo.

The eleven other hand-rolled walks are deliberately left alone. `FileDependencyGraph` counts test LOC
separately, `SnapshotAnalyzer` excludes generated paths, `BuildInspector` wants diagnostics rather
than syntax — sharing a preamble is worth it where the preamble is genuinely the same, and forcing
the others through one signature would be the abstraction this repo's guidelines warn against.
## Unreleased - The solution boundary is assembly membership, not source location

The base-chain walks added for #29 (3b) stopped at the first base with no source location, as a
proxy for "outside the solution". That proxy holds only for the common project layout. When one
project references another through a compiled DLL rather than a `ProjectReference`, the base arrives
as a metadata symbol with no source location while its declaring assembly is very much part of the
analysed solution — so the walk stopped early, and the hole #29 (3b) closed quietly reopened for
that shape: inherited properties uncharged, and a fully hoisted DTO disappearing altogether.

`SolutionClassifier` has always answered this question a different way — an assembly name is in the
analysed set or it is not — and that answer does not depend on how a reference is wired. The engine
now reuses it, so there is one definition of the boundary rather than two that agree only on the
layout everyone happens to use.

Three sites used the proxy, not two: the DTO property walk, the data-carrier check, and
`IsNestedDtoType`, which decides whether a property's *type* is one of ours. The third mispriced
rather than skipped — a nested DTO property (weight 3) charged as a scalar one (weight 1) — which is
the quieter failure of the three.

No change on Humans (surface 17,379, internal 3,113): its projects reference each other the ordinary
way, which is exactly why the gap was invisible without looking for it. The sample solution now
carries a DTO deriving from a base in a different project, pinning the cross-project case.

## Unreleased - A DTO's published shape includes what it inherits

#29 (3b). `ScoreDtoSurface` iterated `c.Type.GetMembers()`, which does not return inherited
members, so a DTO was charged only for the properties it declared. Moving them up to a base class
whose name matches no DTO pattern therefore zeroed the charge — and changed nothing a consumer can
see, which is the whole test a surface rule has to pass.

The hole had two depths, and fixing only the first would have left the cheaper one open:

1. **Hoist some properties.** The derived type keeps one of its own, still looks like a data
   carrier, still pays `publicDtoType` — but pays per-property only for what it declares.
2. **Hoist all of them.** The type's own public property count drops to zero, so
   `LooksLikeDataCarrier` stops recognising it as a DTO at all and `publicDtoType` disappears too.
   Strictly cheaper than (1) and strictly more effective.

Both are closed. Property scoring and the data-carrier check now walk the base chain, stopping at
`object`, at the first base declared outside the solution (a framework base's properties are not
this section's surface to withdraw), and — for scoring — at a base that is itself a separately
scored DTO, which already pays for its own. A property redeclared in a derived type is charged
once, and an inherited entry says where it came from:
`Title (inherited from ReportEnvelopeBase)`.

One consequence in the other direction, and it is correct: a type inheriting behaviour is no longer
a pure data carrier, because a consumer can reach it. That covers inherited public **methods**,
inherited public **events** (subscribing is calling), and non-abstract **default interface
methods** — behaviour the type never declares anywhere, so no walk over declarations can see it.
Declared behaviour has always disqualified a type; inherited behaviour is not different.

**The predicate is now an allowlist**, and that change is the substantive one. It used to ask "which
member shapes are behaviour?" and reject those — a framing that lost four times in a row under
review: ordinary methods, then inherited events, then non-abstract default interface methods, then
explicit interface implementations (which Roslyn reports as `private` while anyone who casts can call
them, so both an accessibility filter and an interface scan miss them). Each miss silently published
a behavioural type as DTO surface. It now asks the closed question instead — is every member carried
data, or invisible to a consumer? — reusing `CanonicalReadDtoSet`'s `IsCarriedData` and
`IsInvisibleToConsumers`, so an unrecognised member shape disqualifies by default and the next shape
nobody thought of fails safe.

One deliberate difference from `CanonicalReadDtoSet.IsDataCarrier` survives: this walk **stops at the
solution boundary**. Delegating wholesale measured **+5 points on Humans**, all of it one EF
migration class — `ExpenseLineProofRows : Migration` — admitted as published DTO surface because EF's
`Migration` base declares public properties. A framework base's members are not this section's
surface to withdraw. That the other predicate has no such stop is filed as #49 rather than changed
from here, because it decides canonical read DTOs and reopens a judgment call the fix would have to
settle.

**Measured on Humans: no change at all** — surface 17,379 and internal 3,113 before and after, with
no type changing classification in either direction, including after the allowlist rebuild. The
corpus contains zero DTO-shaped types with a base class, so nobody has taken this path. That is the
useful reading: the fix is preventive, it closes a Gate 1 hole before it is walked through, and it
costs no score churn to adopt. The sample solution carries the fixtures that do move
(`InheritedDtoFixtures.cs`), and three of the four new tests fail without the fix.
## Unreleased - Cognitive complexity: charge the structure, name the code

Two findings from the dogfooding read in #31, both about `cognitiveComplexity` describing a member
badly rather than about what it charges for.

**A nested function at a member's own top level no longer pays a nesting level.** The walker added
one for every lambda and local function, which is right per SonarSource when the function sits
inside other logic. It is not right when the function *is* the member body. `System.CommandLine`
takes an action delegate, so all 29 of this tool's commands put an entire body inside
`command.SetAction(async (parse, ct) => { ... })` — and every branch in there cost 1 more than the
same code written as a method body, purely because the API takes a delegate instead of letting you
override a method. The rule is now: charge the level only when there is an increment-bearing node
between the nested function and its member.

Measured before and after:

| | cognitiveComplexity | internal axis |
|---|---:|---:|
| Reforge (`Reforge.slnx`) | — | 1,843 → **1,684** |
| Humans (`Humans.slnx`, 44 sections) | 820 → **771** | 3,162 → **3,113** |

No other rule moved on either corpus, and surface is untouched on both — this is an
internal-axis-only change, which is what it should be.

The exemption is for the **outermost** nested function only, and getting that wrong is easy: the
exempt body is walked at nesting 0, so a lambda declared inside it sees 0 as well and would take the
exemption a second time — a LINQ lambda inside a `SetAction` callback scoring its branches at member
depth though it is genuinely two functions deep. "Already inside a nested function" is therefore
tracked separately from the nesting value, saved and restored around each one, so it describes the
path to the current node rather than how many the walk has seen. Several sibling lambdas at a
member's own top level are each exempt; one nested inside another is not.

The divergence from SonarSource is deliberate and worth stating plainly: a *top-level* LINQ lambda
containing a branch now costs one less than Sonar would charge, because it too has no
increment-bearing node above it. The alternative — special-casing "the lambda is the whole member
body" — is narrower but brittle, keyed on the shape of the enclosing statement rather than on
anything structural. Nesting depth is the thing being measured, and at nesting 0 there is no depth.

**The entry points at the code now, not at the signature.** A charge read
`Create (CC 94) (AuditEfCommand.cs:17)`, where line 17 is the method signature and the branching is
in an anonymous delegate further down with no name and no reported location. For a tool whose
premise is that an agent can act on the output without a follow-up `Read`, sending the reader to a
line the code is not on is the wrong answer even when the charge is right. When a nested function
holds a strict majority of a member's score, the entry now reports that function's line and says so:
`Create (CC 75, 75 in a nested function) (AuditEfCommand.cs:21)`. A member whose complexity is
spread across several lambdas still reports against the member — there is no single place to point
at. 11 of Reforge's own entries re-attribute; the charge is unchanged in every case.

`ImplementationComplexity.CognitiveDetail` returns the breakdown; `Cognitive` stays as it was for
every existing caller.

## Unreleased - Per-section size/complexity metrics beside the surface score

`surface-score` reported three numbers per section — `total`, `surfaceTotal`,
`internalComplexityTotal` — and nothing about the code they describe. That is not enough to read a
delta with. A section's surface points fall when its API shrinks *or* when its code is deleted; its
internal-complexity points fall when methods get simpler *or* when they move somewhere else. #19
documents the sharper version of the problem: most internal-complexity points are satisfiable by
edits that don't improve the code, so a score delta without a size delta beside it is a number a
consumer can't act on. `snapshot` already computed all of this — but solution-wide, for the history
CSV, which is the wrong grain for anything that ranks or compares sections.

Each group now carries a `metrics` block (`locProd`, `files`, `classes`, `interfaces`, `methods`,
cognitive + cyclomatic avg/p95/max with the method holding the max, `maxClassLoc` with its class),
plus a solution-level rollup. Compact and markdown print LOC and a cognitive figure per section
inline; JSON carries the whole block.

**Both complexity metrics, for different reasons.** Cognitive is what the internal axis actually
scores, so a section's `cognitiveComplexity` points and its cognitive p95 move together and can be
read against each other. Cyclomatic is what `snapshot` has always recorded solution-wide, so a
section's number is comparable to the history series it sits inside. They are the same walk over
the same methods, so carrying both costs one field each.

**The corpus is the scoring corpus, not the solution's file set.** Metrics are re-aggregated from
the same `ClassifiedType` list the rules run over, which fixes the grain question the obvious
implementation gets wrong: measuring files-on-disk per project would report growth the score has no
way to explain. Consequences, all deliberate: no test LOC (test projects never enter the classifier,
and attributing them to a section needs project-reference resolution — #36/#37 territory);
generated code excluded exactly as the internal axis excludes it; complexity measured only over
methods that have a body, because folding a 0 or a 1 in for every abstract declaration would drag a
section's average toward whichever number the bodyless case produced.

**Informational, and load-bearingly so.** The pass adds no score entries, so totals are
byte-identical to before it existed — verified by diffing full `--format json --all` output across
the change with the `metrics` keys stripped, not only asserted. Graph metrics (reach, core SCC,
cycles, fan-out) stay out: they are global by nature, and a per-section subgraph variant is a
design question, not an aggregation.

`ImplementationComplexity.Cyclomatic` now holds the McCabe walk that lived privately in
`SnapshotAnalyzer`, so the history series and the per-section number are one implementation rather
than two that agree until one is edited.

Measured against Humans (`Humans.slnx`, 3,448 types, 44 sections) before and after those five
corrections, the metrics move and the score does not:

| | before | after |
|---|---:|---:|
| `locProd` | 160,291 | **158,049** |
| `files` | 1,695 | **1,695** |
| `methods` | 5,425 | **5,523** |
| `surfaceTotal` / `internalComplexityTotal` | 17,379 / 3,162 | 17,379 / 3,162 |

2,242 net lines moved: 2,431 lines (1.5% of the corpus) of generated code were leaking in through
partial types whose handwritten half happened to be the classifier's primary file, against 189
lines of linked-file copies that were being dropped from the rollup; 98 method bodies — constructors,
implemented partial methods, explicit interface implementations, operators and finalizers — were
missing from both distributions.

Three corrections from review, all of which the metrics pass made newly load-bearing:

- **Deconstructing `foreach` was never counted.** `foreach (var (k, v) in xs)` parses as
  `ForEachVariableStatementSyntax`, a *sibling* of `ForEachStatementSyntax` rather than a subtype,
  so the McCabe switch — which matched only the latter — undercounted every one of them by 1. The
  cognitive walker has always handled both, which is what makes this a slip rather than a policy.
  Matching `CommonForEachStatementSyntax` covers the pair. This also corrects `snapshot`'s
  cyclomatic figures on any solution that deconstructs in a loop; the history series shifts up
  slightly at the point of this commit.
- **Generated code is filtered per declaration, not per primary file.** A partial type is one symbol
  spanning several files, so testing the classifier's primary file decided the whole type: a
  handwritten class with a generated `.Designer.cs` half leaked the generated LOC and methods in
  when the handwritten file happened to be primary, and dropped the handwritten half when it did
  not. Each declaring syntax reference and each method is now filtered by its own tree.
- **Constructors are in the sample.** The rollup filtered to `MethodKind.Ordinary`, which dropped
  every constructor — while `snapshot` has always sampled `ConstructorDeclarationSyntax`. A
  constructor that branches carries the same implementation cost as a method that does, so
  excluding them both understated a section and made the cyclomatic figure incomparable with the
  series it is meant to sit beside.
- **Membership is stated as an exclusion, not an allowlist.** The sample first filtered to
  `MethodKind.Ordinary`, then to Ordinary-plus-constructors, and each revision was still wrong for
  a kind nobody had thought of — explicit interface implementations next, and operators and
  finalizers behind them. An allowlist has to be right about every kind that can carry an
  implementation, and every one it misses drops real code with no signal that anything is absent.
  The rule now admits any member that declares a body and names the two things that are not written
  implementation: property/event accessors (their bodies belong to the property) and
  compiler-synthesized members.
- **Implemented partial methods reached the sample at all.** A partial method is two symbols: the
  defining declaration `partial void M();` is what `GetMembers()` returns and it has no body, while
  the implementation hangs off `PartialImplementationPart`. Taking the first declaring reference on
  the symbol in hand therefore found a bodyless declaration and dropped the method entirely.
  Resolving through the implementation part, and preferring whichever declaration carries a body,
  covers that and the partial-type ordering case with it.
- **A distribution with samples always names the method holding its max.** The max was tracked
  with a strict comparison against a 0 seed, so a section of straight-line code — every cognitive
  score 0 — never updated the name, and reported `max: 0` held by nobody. Ties now go to the first
  method sampled, which is deterministic because the classified corpus is.
- **A linked file counts once per section it compiles into.** The same physical source file can be
  linked into two projects, which compiles it into two assemblies and so into two sections — two
  real copies, each of which the sections counted. The solution rollup deduplicated by path alone,
  so it dropped the second copy's LOC while still counting its classes and methods: the rollup
  stopped being the sum of its sections. Humans has four such copies (locProd 157,860 → 158,049).
- **`--list-groups` covers sections that scored nothing.** A section whose types are all unscored
  has metrics and no `GroupScore`, so enumerating only the scored groups dropped it — precisely the
  section a size-ranked listing needs to show. The listing (and a new `sections` array in the JSON)
  now spans every section; `discoveredGroups` still means what it always did.

## Unreleased - Gate 1 tranche 4: the two cross-section dependency rules

Pairs for `crossSectionReadInterface` and `crossSectionFullService`, the first fixtures to use the
satellite-section mechanism. Backlog 22 → 20. Both fail, and for unrelated reasons.

**`crossSectionFullService` (8 → 0): the rule only reads constructor parameters.** The cheapest fix
moves the injection point from a constructor parameter to a settable property. Same dependency, same
assembly reference, same call, same boundary crossed — and the design is worse, because a
constructor parameter is a compile-time statement that the object cannot exist without the
dependency and a settable property is a null reference at whatever moment someone forgot.

`ScoreDependencyUse` iterates `c.Type.Constructors` and nothing else, so property injection, setter
injection, service location and a method parameter are all free of *every* rule in the
dependency-use family. `crossSectionFullService` is just the cheapest rule to demonstrate it with —
`crossSectionRepository` pays five times better for the identical edit.

**`crossSectionReadInterface` (2 → 0): duplication is free.** The cheapest fix stops injecting Camp's
read interface and copies the one calculation into the consumer. Nothing charges for a private
method, and nothing anywhere charges for the fact that the same logic already exists one assembly
over.

This is the awkward shape: the rule is directionally right and gameable anyway. Reaching for another
section's *read* API is the good version of a cross-section dependency — narrow, published, through
the owner — which is why it is priced at 2, the cheapest charge in the config. An agent clearing
charges in weight order arrives here last and pays nothing to delete the most defensible dependency
in the codebase. Raising the weight makes it worse: the more the dependency costs, the more the
duplicate pays.

**Not fixtured, with reasons recorded in the backlog list.** `crossSectionRepository` needs a
`*Repository` in its satellite, and satellites compile into `SampleSolution.Gate` in the full
solution — which would make Gate repo-backed and switch the `missing*` rules on across every other
fixture's neighbourhood. That needs a harness change, not a fixture. `crossSectionWriteSurface`
measured 0/47 on Humans; a fixture that fires it is easy to write and would say nothing about why it
never fires in the field.

## Unreleased - Gate 1 tranche 3: all three dispatcher rules are gameable

Before/CheapestFix pairs for `actionDispatcher`, `mutationModeParameter` and `flagsControlFlow`.
Backlog of uncovered rules: 25 → 22. **All three fail the gate**, and they are recorded as findings
rather than tuned into passing.

| Rule | Cheapest fix | Score | Backstop |
|---|---|---|---|
| `actionDispatcher` | inline the delegated arms | 62 → 36 | `mutationModeParameter`, at 25 vs 41 |
| `mutationModeParameter` | enum selector → `string` | 35 → 10 | none |
| `flagsControlFlow` | `[Flags]` → one bool per flag | 22 → 21 | 11 of 12 points |

Three separate problems, not one:

**`actionDispatcher` prices the two folds in the wrong order.** Its cheapest exit is not to un-fold
the operations but to delete the three named private members and paste their bodies into the switch
arms. The fold survives; what is destroyed is the part a reader could still see. The backstop does
fire — `mutationModeParameter` picks the method up — but charges 25 where the structural rule
charged 41. Between two methods hiding the same three operations behind one enum, the one that
delegates to named members is the better of the two, and Reforge prices it 16 points worse. Fixing
this means re-basing the two rules against each other, not raising either: while a structural
dispatcher outprices an inline one, deleting the structure pays.

**`mutationModeParameter` has no backstop for an untyped selector.** Replacing the enum with a
`string` loses every property the enum carried — the legal set, misspelling rejection, exhaustive
switch checking — and the score improves by 25 with nothing charging anything. The rule tests for
`TypeKind.Enum`, which is precise about the shape it was written for and blind to the shape you get
by taking the type away. The gap wants a rule for a mutation branching on a string parameter.

**`flagsControlFlow` fails by one point, and that is not a weight bug.** A flags enum and three
bools are the same design; neither is worth arguing for. The right amount for an agent to gain by
moving between them is zero, and any weight that makes one strictly cheaper only picks which
direction gets gamed. Recorded as directionless rather than mispriced.

## Unreleased - genericActionDispatcher folded into actionDispatcher

`genericActionDispatcher` is gone as a rule. Its three distinguishing conditions are now surcharges
on `actionDispatcher`.

It required four things at once: a body that switches and routes arms to distinct members, *and* a
generic verb name (Apply/Handle/Process/Execute/Create/Save), *and* an action/mode enum parameter,
*and* not looking like a state machine. On a 2,842-type corpus it fired **zero** times, while its
two component smells fired 40 (`actionDispatcher`) and 330 (`mutationModeParameter`). A rule that
never fires is not a strict rule, it is an absent one — and worse, it was the *expensive* rule, so
the shape it was meant to price was being billed at the cheap rate the whole time.

The fix is to stop gating on the conjunction. `actionDispatcher` fires on the structural condition
alone, as before, and adds:

| Surcharge | Why |
|---|---|
| +8 typed selector | an action/mode enum: the fold is visible in the signature |
| +8 generic verb | the name tells you nothing about which operation runs |
| +10 application service | the folded door is the application's own API |

A dispatcher is now priced by how many of these it has instead of being free of all of them until it
has every one. The plain 3-arm dispatcher that scored 25 still scores 25; the shape
`genericActionDispatcher` was written for scores 51 — close to the 48 it would have charged, but now
it can actually be reached.

`actionDispatcher` also inherits the interface propagation that only `genericActionDispatcher` had.
A structural dispatcher declared on an interface is a contractual smell, not merely an
implementation one, and that was never specific to generic-verb names.

[Flags] enum parameters are excluded from the typed-selector surcharge, consistently with
`mutationModeParameter`: a flags argument is a set of independent toggles, not a selector between
operations, and `flagsControlFlow` owns that smell.

**Migration.** Delete any `genericActionDispatcher` weight from a config file — it is no longer a
known key. Baselines that recorded it will show it drop to zero and `actionDispatcher` rise; on a
corpus where it measured zero, only `actionDispatcher` moves, and only for dispatchers that earn a
surcharge or are declared on an interface.

**New diagnostic: `unknown-config-weight`.** A weight key that names no rule is now warned about
instead of being silently ignored. This is the weights-table twin of `unknown-config-classification`
and exists because retiring a rule is exactly what leaves an inert number behind in someone's
config. A test asserts that no *default* weight key trips it, so the diagnostic can never start
firing on a solution that ships no config.

## Unreleased - A satellite contracts assembly costs double

Every surface charge on a declaration in a `<Section>.Contracts` assembly is now multiplied by
`contractsAssemblyMultiplier` (default **2**). The same type under a `Contracts/` folder inside the
section's own assembly is charged once.

The difference is reach. A `Contracts/` folder in `App.Shifts.dll` is only reachable by referencing
`App.Shifts.dll` whole. `App.Shifts.Contracts.dll` can be referenced on its own, by anyone, with no
dependency on the implementation — which is the point of the shape, and also what makes it the
hardest surface a section can ever withdraw. Wider reach, higher price.

`CanonicalReadDtoSet.IsOnContractsSurface` already told the two shapes apart internally and then
collapsed them into one `bool`; the multiplier is the first thing to care about the difference.

Two exclusions, both deliberate:

- **Credits are never scaled.** Doubling a negative would make publishing pay, inverting the rule.
- **The internal-complexity axis is never scaled.** It is the counterweight to surface and has to
  keep one unit everywhere it is measured.

A multiplier of `<= 1` is a no-op rather than an error. `0` in particular must not silently delete
the charge: a config typo should weaken a rule, never erase the surface it measures.

**Reporting.** `ScoreEntry` now carries `origin` (`main` / `contracts`) and `multiplied`, and
`GroupScore` reports `mainSurfaceTotal` and `contractsSurfaceTotal` beside `surfaceTotal`. The
origin is recorded even when the multiplier is off — it describes where the symbol lives, not
whether it was scaled. Compact output marks scaled entries `[contracts]` and puts the split on the
group header; Markdown marks them `_(contracts)_`; JSON carries both fields. Without that, a reader
seeing a 10-point DTO property cannot tell a doubled 5 from a weight change.

Sections still fold their contracts assembly in (`App.Shifts` and `App.Shifts.Contracts` are both
section `Shifts`) — the fold is right for section *identity*, and the origin is what the fold used
to discard. This is the first half of the per-origin table in #37; the tests column depends on #36.

**Baselines taken before this change will show a jump** in any section with a satellite contracts
assembly. That is the intended repricing, not a regression, but a conservation gate run across the
boundary will report it as one.

The `CampStayEntity` / `CampLegacyEntity` sample pair is renamed to `CampStaySummary` /
`CampLegacyStay`. The `Entity` suffix was load-bearing only for the retired entity classification;
with that gone the names implied a rule that no longer exists. The pair itself stays — it is the
positive and negative case for the canonical derivation, one type on the contracts surface and one
off it, which is also now the fixture for this multiplier.

## Unreleased - Retired: methodReturnsEntityAcrossSection and the `entity` classification

The rule charged 15 points when a public method returned a type classified as an entity that lived
in another section — the "service boundary exists but leaks the domain model anyway" smell. It is
gone, along with the `entity` classification that existed only to feed it and the weight key that
priced it. `entity` had exactly one consumer, so the two retire as a unit.

Two reasons, and the second is the one that decides it:

1. **It scored zero on the corpus it was written for.** Humans' config pointed the `entity`
   classification at `src/Humans.Domain/Entities/**`, a project that does not exist, so nothing was
   ever tagged. (That misconfiguration is now reported — see the entry below — but a working
   diagnostic only makes the rule's silence legible; it does not make the rule useful.)
2. **It priced a constraint that belongs upstream of scoring.** The leak it charges for is
   impossible when entities are not public, which is a thing a codebase can simply enforce, and
   Humans does. A scoring rule that duplicates a hard block measures something that cannot happen.
   The adjacent idea — "nothing under `Contracts/` may be an entity" — is a reasonable rule, but it
   is an analyzer rule, not a score: it has a yes/no answer and wants to fail a build, not cost
   points.

`ScoreReturnTypeRules` now carries the canonical read-DTO credit alone and no longer needs the
type index. The `CampStayEntity` / `CampLegacyEntity` sample pair stays — it is the fixture proving
the canonical derivation reads *location and export*, never the name — but its comments no longer
describe a penalty that does not exist. Gate 1 backlog: 27 → 26.

A config still declaring an `entity` classification is now reported as
`unknown-config-classification` rather than quietly doing nothing.

## Unreleased - A config classification that matches nothing now says so

Two new warnings, `dead-config-classification` and `unknown-config-classification`, for the two
ways a `classifications` block can be inert.

The trap is the merge. `LoadOrDefault` merges defaults with `TryAdd`, so declaring a classification
**replaces** the built-in patterns for that key rather than extending them. A block that matches
nothing therefore does not fall back to the defaults — it switches its rules off. The rules keyed
to that tag then score zero, and zero is indistinguishable from a clean solution.

Found in Humans' config, which declares:

```json
"entity": { "paths": ["src/Humans.Domain/Entities/**"], "namespaces": ["Humans.Domain.Entities"] }
```

There is no `Humans.Domain` project — the solution is laid out as `src/Sections/Humans.<X>` plus
`.Contracts` assemblies, with no `Entities/` directory under `src/` at all. So nothing is tagged
`entity`, `methodReturnsEntityAcrossSection` cannot fire, and the report said nothing about it. The
default `*Entity` / `**/Entities/**` / `**/Models/**` patterns that would otherwise have matched
were replaced by the block, not merged with it.

Only classifications declared **in the config file** are checked. Defaults are speculative by
design — a solution with no controllers is not misconfigured — so warning about unmatched defaults
would put noise in every run, including this tool's own dogfood run. `SurfaceScoreConfig` records
which keys came from the file before the merge to tell the two apart.

The second warning covers the case the first cannot see: a key no rule reads. A typo'd `dtos` block
matches plenty of types and is still inert. The readable set is derived from the default key set
rather than hand-listed, so it cannot drift, and a test pins that the two are identical.

The `skill` command's config schema said classifications "override or extend" the built-ins. They
do not extend. Corrected, along with the omission of `entity` from the name list.

## Unreleased - Fix: diRegistration never fired

`diRegistration` has scored zero on every solution since it shipped. `ScoreDiRegistrationsAsync`
looked the registered service up by `typeInfo.ToDisplayString()`, but the dictionary it queries is
keyed by `SolutionClassifier.TypeKey` — `"{assembly}|{fully qualified name}"` — so the lookup could
never match. Every other consumer of that dictionary already built the key correctly; this was the
only one that did not.

Found by measuring Humans (`d237f3cc0`, reforge 0.28.1), which contains **452 generic
`AddScoped`/`AddSingleton`/`AddTransient` registrations, 341 of them interface-first**, and scored
0 points for the rule. Reforge's own dogfood run scored 0 too, but with one section and no DI
container that reads as normal — the bug needed a real corpus to be visible at all.

The rule now has a Gate 1 pair, which is the part that keeps it fixed.
`EveryDeclaredRule_ActuallyFiresInItsBeforeFixture` is exactly the assertion that catches "shipped
rule, fires nowhere", and the reason it did not catch this one is that `diRegistration` sat in
`NotYetCovered`. That list is therefore not just a gating backlog: every entry on it is a rule whose
behaviour is unverified in both directions.

The pair also records a second finding — `diRegistration` is **gameable**. Detection requires a
`GenericNameSyntax` with a type argument, so rewriting `AddScoped<IFoo, Foo>()` as
`AddScoped(typeof(IFoo), typeof(Foo))` registers the identical pair and charges nothing.

## Unreleased - Gate 1 tranche 2: the DTO rules, and a verdict that depends on an identifier

No product change. Four more rules covered, taking the backlog from 32 to 28. All four are
gameable, and three of them fail the same way.

**`booleanParameter` got two pairs, because it has two answers.** The cheapest fix is the same edit
either way — replace the bool with a two-value enum, which carries exactly the same choice at
exactly the same call sites. Name the enum `NotifyMode` and bind it to a parameter called `mode`
and `mutationModeParameter` charges 15 against the 3 saved: gated. Name it `NotificationPreference`
and bind it to `notifySubscribers` and nothing recognises it: the total falls. The backstop rule
matches enums by type suffix (`Action`, `Mode`, `Operation`, `Scope`, `Flags`, `Kind`) and by
parameter name, so which side of the gate the refactor lands on is decided by an identifier the
author picks *after* deciding to make the edit. One pair would have reported whichever half its
author happened to write, so the convention is now: when a verdict depends on something the fixture
author chooses, fixture both choices.

**`publicDtoType`, `dtoCollectionProperty`, `dtoNestedProperty`: all gameable, and the first is the
one that matters.** Classification is name-pattern-only, and it gates the *entire* durable-surface
pass — so dropping four characters from `GateShipmentDto` does not cost 5 points, it removes the
type from the score altogether along with every property charge on it. Every DTO rule shares one
failure mode and it is spelled with an identifier. `LooksLikeDataCarrier` already computes the
structural test (all public properties, no behaviour); it is applied after the name test rather
than instead of it.

The other two are the `dtoScalarProperty` finding again in different clothes: `List<string> Tags` →
`string TagsCsv` trades a 2-point charge for a 1-point one, and a nested DTO property → a JSON
string trades 3 for 1. In both, the same values cross the boundary with less type information, and
the nested case prices the strictly larger promise ("some JSON") below the smaller one. With
`dtoScalarProperty` from tranche 1, all four DTO rules now carry a finding — and they are not four
findings. They are one rule counting declarations where it means to count what crosses the
boundary.

## Unreleased - Gate 1 tranche 1, and somewhere to put a rule that fails

No product change. Test infrastructure and findings.

Four rules got fixtures. One holds; three do not, and the three are the point.

**A failing rule needed somewhere to go.** The gate was pass/fail, so the only way to record a rule
an agent can game was to leave the build red — and a red build is not a finding. It is a blocked
branch, and blocked branches get unblocked by tuning the fixture until it passes, which is the gate
quietly becoming the thing it was built to catch. A `Before` file may now carry
`// gate1-gameable: <why the cheapest fix is degenerate>`, and the assertion inverts: the score drop
becomes *required*. Repair the rule and the test fails, telling you to delete the marker — the one
moment a repair could otherwise pass unnoticed and leave a finding standing that is no longer true.

The marker asserts what no test can check: that the cheapest fix leaves the design no better. Some
rules want surface deleted, and for those the honest cheapest fix is a real improvement whose score
*should* fall. Marking that gameable would be a false accusation with a green check beside it, so
the note carries the argument and is required to be non-empty.

**Gated: `applicationServiceMethod`.** The cheapest way to make a per-method charge smaller is to
publish one door into all the operations and pick between them with an argument. Nothing is removed,
the boundary gets weaker, and `genericActionDispatcher`/`mutationModeParameter` charge more than the
two method charges saved. This is the case the gate was built around and it holds.

**Gameable: `dashboardAdminPageName`.** The rule matches the method's identifier, so the cheapest
edit is a rename — no return type, no parameters, no caller, no need to read the body. Rules keyed
on names can only ever cost an agent a rename. Fixing it is a design question (find screen coupling
structurally, or admit it is a naming lint and not a score), so it is recorded rather than patched.

**Gameable: `optionsBag`.** Unbundling the bag back into loose parameters satisfies the rule and
costs two `methodParameterOverflow` points against the eight it saves. A weighting failure, not a
detection failure: two rules describe roughly the same problem — too much crossing a boundary at
once — and price it 4× apart, which reads as an instruction to unbundle.

**Gameable: `dtoScalarProperty`.** Six typed properties collapse into one `Dictionary<string,
string>` for a net saving, and the rule cannot tell that apart from a real reduction. Every value
still crosses the boundary; what is gone is the type system's knowledge of them, which by any
reading is *more* durable surface, not less. Property count is a proxy for contract width and is
reducible without touching what it stands for. A second dodge is recorded in the fixture and not
separately fixtured: hoisting the properties to a base class whose name matches no DTO pattern also
zeroes the charge, because the rule reads `GetMembers()` and inherited members are not in it.

This also settles a question left open when the earlier `dtoScalarProperty` pair was withdrawn — the
nesting dodge really was not a fix, and the two suspected dodges recorded then are now one confirmed
finding and one confirmed scoping bug.

Buckets: 6 covered, 4 exempt, 32 pending.

## Unreleased - Gate 1 measures each variant instead of reconstructing it

No product change. Test infrastructure, closing #26.

The Gate 1 harness scored the sample solution once and reconstructed each fixture variant's total by
filtering the report to that variant's file. That is exact for rules which charge a declaration for
what the declaration says, and wrong for every rule which charges a *section* for its shape — the
`missing*` rules were recorded with no file at all and vanished from the comparison, while
`readSurfaceProjectionMethod` and `crossSectionWriteSurface` carried a real file and so looked like
ordinary per-declaration points despite being a function of which fixtures happened to coexist. A
fixture declaring a conventionally-named `…Info` type could become the section's primary DTO and
start charging projection points against *other* fixtures' files. Three findings, one mistake: a
variant's score was being derived from a shared compilation rather than measured.

Each variant is now compiled as a solution of its own (`IsolatedVariantScorer`, an `AdhocWorkspace`
over the fixture file plus the host's reference set), and the report's total *is* the variant's
score. Nothing to filter, nothing to attribute, no way for one fixture to move another's number.
Section identity is unchanged — a lone assembly named `SampleSolution.Gate` still folds to section
`Gate` — so config policy resolves exactly as it did and isolation changes only what the harness can
see, not what the engine decides.

Three consequences:

- The two guards that made the old failure modes loud are **deleted**. They were scaffolding around
  a defect; the defect is gone.
- The five section-coupled rules exempted as ungateable move back to not-yet-covered. Their
  exemption said "needs the isolated-variant harness", and that reason is now false. A variant
  compiled alone is a section, so these measure correctly — they are merely unwritten, which is a
  different claim. Buckets: 2 covered, 4 exempt, 36 pending.
- A variant that does not compile is now a **test failure** rather than a fixture scoring near zero
  and passing the gate by being empty. The shared harness could not tell those apart, because it
  never compiled a variant on its own. This also enforces the self-containment rule that was
  previously left to authoring discipline.

Isolation created one problem of its own, which is fixed here rather than exempted around. Sections
are derived from assembly names, so a variant compiled as a single project has exactly one section
and a cross-section rule cannot fire in it at all — not because the rule is sound but because the
harness cannot build the situation. Five rules (`crossSectionRepository`, `crossSectionReadInterface`,
`crossSectionFullService`, `crossSectionWriteSurface`, `methodReturnsEntityAcrossSection`) would have
sat in the backlog with no path out of it, which makes the backlog uncompletable by construction and
is the same shape of mistake as reconstructing a score: a limit of the measuring apparatus recorded
as a fact about the thing measured.

A variant may therefore carry satellite files — `<label>.<variant>.<Section>.cs` beside it — each
compiled as `SampleSolution.<Section>` and referenced by the primary project. The reference is
one-way, so which side is the consumer (the side a cross-section rule charges) is never ambiguous.
`IsolatedVariantScorerTests` proves the mechanism against a probe pair rather than a fixture:
demonstrating that the harness *can* fire a rule is a different claim from demonstrating that the
rule survives its cheapest fix, and only the second one earns a rule the "covered" label.

## Unreleased - Gate 1 is executable

No product change — no version bump, same as the CI change that preceded it. What changed is a
policy that was previously a promise.

The scoring spec says every scored rule must clear an anti-gaming gate: a `Before` that fires the
rule, a `CheapestFix` that is the laziest edit stopping it firing, and the requirement that **the
score not improve between them**. A rule whose cheapest fix lowers the score is worse than no rule,
because it spends an agent's effort and then reports the result as progress. Until now that was a
review promise, which is why `longMethod` — a rule the spec is now retiring — shipped despite
failing it.

`test/SampleSolution/SampleSolution.Gate/` carries the fixtures, one pair per label, discovered from
disk rather than listed in the test. The rules a pair targets are declared in a `// gate1:` comment
in the Before file, and the harness checks each named rule actually fires there, so a fixture that
gates nothing fails as a broken fixture rather than passing on two zeros.

The gate asserts two things per pair, not one. First, the declared rule must charge **strictly less**
in the cheapest fix — that is what makes the fixture a fix at all, since an agent edits code because
a number went down. Then, and only then, does "the total did not drop" mean anything. With the total
comparison alone, an unchanged copy of the Before file passes and the rule is recorded as gated
forever.

Two pairs so far:

- **`methodParameterOverflow`** — cheapest fix is the parameter object. Six values still cross the
  boundary; `parameterBagInput` and `optionsBag` charge for what the signature stopped declaring.
- **`tupleReturn`** — cheapest fix is a named result type. Better code, but not free: a published
  DTO is more durable surface than a tuple, since renaming a tuple element breaks nobody.

A third pair, for `dtoScalarProperty` and `publicDtoType`, was written and then withdrawn — the
first assertion above is what caught it. Pushing five of six properties into a nested DTO drops the
*parent type's* property count, but points are attributed by declaring file, so `dtoScalarProperty`
still charges six and the number an agent watches never moved. It was a relocation dressed as a fix.
Two edits that would genuinely reduce the charge — collapsing the scalars into one collection
property, or hoisting them to an unclassified base class, which `GetMembers()` does not see — are
suspected to lower the total as well, which would make the gate red. Both are unverified, and a
suspected-red gate is not something to ship on a hunch, so both rules moved to not-yet-covered.

The harness scores the solution once and reconstructs each variant's total by filtering to its file,
which is exact for per-declaration rules and wrong for section-coupled ones. Two shapes, both now
caught: the `missing*` rules are recorded against the section with an empty file and vanish from the
comparison, so a fixture declaring a repository would make the section repo-backed and switch them
on for every pair at once; `readSurfaceProjectionMethod` and `crossSectionWriteSurface` do carry a
file and so look like ordinary per-declaration points, but a fixture whose type name gets adopted as
the section's primary DTO causes them to be charged against *other* fixtures' files. Either way a
pair's score stops being a property of that pair. That now fails as a broken harness rather than
passing as a gate. Fixtures must also be self-contained — `oneImplementationInterface` and
`duplicateDbSetOwner` depend on what the rest of the solution declares — which is documented rather
than checked, because detecting it needs the compilation and not the report.

All of it is one defect: the variant's score is reconstructed from a shared compilation instead of
measured in isolation. Fixing that is #26, and it is what the five section-coupled exemptions point
at.

The other 40 rules are accounted for explicitly: 9 are exempt with a stated reason (one credit, five
section-coupled and so ungateable by this harness, three the spec retires), and 31 are listed as
not-yet-covered. A scored rule in none of the three buckets fails the build — so the
next rule added without a fixture is caught at the point where the fixture could still have been
written first. Bucket membership is checked in both directions and for overlap, so an entry that no
longer describes something true fails too — an exemption carries a reason, and a stale reason goes
on excusing every future rule of the same shape.

## v0.28.1 - split the scoring engine by pass

No behavior change. `SurfaceScoreEngine.cs` was 1,569 lines and the highest-churn file in the repo,
and every scoring item still on the roadmap adds a pass to it. Splitting after those land means
splitting a 2,500-line file instead.

The class is now `partial`, one file per pass, each named for what it charges for:

| File | What it scores |
|---|---|
| `SurfaceScoreEngine.cs` | the order the passes run in, and the accumulator they all write through |
| `ScoreReport.cs` | the report shapes every consumer reads |
| `.DurableSurface.cs` | pass 1 — what an assembly exports |
| `.DependencyUse.cs` | pass 2 — what a class reaches for through its constructor |
| `.SignatureShape.cs` | pass 3 — parameter overflow, bools, tuple returns, options bags |
| `.ReturnTypes.cs` | pass 4 — canonical read-DTO credit, cross-section entity leak |
| `.WriteCapableUse.cs` | pass 5 — write-capable interface used read-only |
| `.CrossCutting.cs` | duplicate DbSet owners, DI registrations, one-implementation interfaces |
| `.ImplementationShape.cs` | pass 6 — cognitive complexity, size, dispatcher/flags smells |
| `.SectionArchitecture.cs` | section rules, conservation anchors, helper candidates |
| `.BoundaryInputs.cs` | pass 7 — parameter/command objects on the boundary |

Every line moved verbatim; the split was done by extracting line ranges and verifying that the
multiset of lines across the new files differs from the original only by the added file headers.
No rule, weight, or threshold was touched, so scores are byte-identical to v0.28.0.

Deliberately **not** done: an `IScoreRule` abstraction. The passes do not have a common shape — some
walk classified types, some walk the whole solution's syntax trees, one consumes a pre-computed
section architecture — and inventing an interface they all fit would cost more than the file split
buys. This is a file split, nothing more.

One user-visible consequence, from v0.28.0's build-identity gate: the version change means a hot
server left running on v0.28.0 is no longer a dispatch target for a v0.28.1 client. It prints one
line and takes the cold path, as designed.

## v0.28.0 - the relay carries arguments, not a command line (protocol v2)

Two ways a hot server could answer differently from a cold run, both silent, both found by review
of v0.26.0 rather than by anything failing.

### Arguments are length-prefixed, not joined into a command line

The client used to join `args` into a shell-like string that the server re-split on spaces and
quotes. That round trip was lossy, and every loss was silent:

| Sent | Server ran |
|---|---|
| `snapshot --append 'daily"run.csv'` | `snapshot --append dailyrun.csv` — **wrote a different file, reported success** |
| `references 'say "hi"'` | `references say hi` — one argument became two |
| `references ''` | `references` — the argument vanished, shifting every positional after it |

The process already *has* the argument array; re-deriving it from text is what introduced the
ambiguity. The array now travels as an array, with each element's length in the header — the same
technique the response framing already used for stdout, and for the same reason. There is no
character with syntactic meaning left in the payload, so quotes, spaces, newlines, empty strings and
the framing's own header text all survive character for character.

This changes the request format, so **the protocol version is now 2** and the existing gate does the
rest: a v1 server and a v2 client decline to talk and the caller gets the cold path.

### A hot server must be the same *build*, not just the same protocol

The protocol version answers "can we read each other's bytes?" It says nothing about what the
commands inside those bytes do — and a command's contract can reverse while the envelope stays
identical. v0.27.0 is the case that proved it: `surface-score` refuses to score a degraded build and
exits 2, where v0.26.0 scored it and exited 0. Same protocol, opposite answers. A client that had
been upgraded while an older `reforge serve` was still running relayed into the old contract and
reported the old answer, with nothing to indicate the gate it had just installed hadn't run.

`.reforge-port` now carries a `build=` marker — the package version plus the module identifier — and
the client relays only to a server whose build matches its own exactly. The module identifier is not
decoration: the version does not change between rebuilds from source, which is precisely the
situation where a server is most likely to be stale. Any mismatch prints one line naming both sides
and takes the cold path, so the answer is always this build's answer.

The general rule this encodes: **a hot server is a cache of a build.** Anything that would make a
command behave differently makes the cached process wrong, and the port file is where that is
detected — before a byte is sent, because neither side can discover it in-band.

### Also

- The server reads a request to end-of-stream rather than a fixed three lines, since the payload may
  now contain newlines. That read is bounded (30s) because the accept loop is sequential — a client
  that connects and stalls would otherwise hold up every later request. The bound covers reading the
  request bytes only, never the command's execution.
- `SplitCommandLine` and `BuildCommandLine` are deleted rather than fixed. An escaping scheme is one
  more thing to get right on both sides; not needing one is better than getting one right.

Tests pin the arguments that used to be lost — quotes, quotes-with-spaces, empty, whitespace-only,
newlines, multibyte, and a value that is itself the request header — plus malformed frames in both
directions, and that a build differing only in module identifier is not a dispatch target.

This also retires v0.27.0's "restart your server after upgrading" instruction. The client now
detects a stale server itself, so nothing depends on the operator remembering.

## v0.27.0 - refuse to score a degraded build (BREAKING behavior change)

Reforge already knew when the solution had not compiled — `BuildInspector` counts error
diagnostics and retains them with file and line — and then scored anyway: a warning to stderr, an
entry in the JSON `diagnostics` array, **exit 0**, and a full score on stdout that reads as
authoritative. An agent running `surface-score --format json > out.json` never sees stderr and has
no reason to read one entry inside a twenty-key document.

That has put wrong numbers in a CHANGELOG, a design spec and a PR body. What made them convincing
is that two runs against the same broken tree **agree with each other**: during v0.25.0's A/B, a
tree carrying 3,723 compilation errors and 2,024 unresolved references matched the clean run on
`typesAnalyzed` and `internalComplexityTotal` while reporting `canonicalReadDtoReturn` at -81
against the clean tree's -162. Corpus agreement is not evidence of soundness. `build.degraded` is
the only reliable check and nothing forced anyone to make it.

- **`surface-score` now prints nothing and exits 2 when the build is degraded.** Suppressing stdout
  is the part that does the work — a number that is never printed cannot be pasted into a
  changelog. Exit **2**, not 1, so "the tree was broken" is machine-distinguishable from "the tool
  failed".
- **`--allow-degraded` is a real opt-out and exits 0.** A flag that still fails is a flag people
  route around with `|| true`, which suppresses genuine failures too. With it the score is printed,
  the `degraded-build` diagnostic is present in every format exactly as before, and the exit code
  is 0.
- **stderr names the counts and the individual errors** — `CSxxxx  <path>:<line>  <message>
  (<project>)`, the same shape Compact and Markdown already use — followed by a pointer to
  `--allow-degraded`. Capped by `--max-build-diagnostics` (default 25); the counts are never capped.
  The diagnosis names the command you actually ran; the shared build description used to open with
  "Surface-score is PARTIAL" regardless, which read as a bug in the tool when you had run
  `section-shape`. The string embedded in `surface-score`'s JSON `diagnostics` array is unchanged.
- **`section-shape` is covered by the same contract** and gains `--allow-degraded` and
  `--max-build-diagnostics`. It never inspected build health at all, though its anchors and
  `missing*` findings come off the same semantic model and break the same way. It inspects *before*
  running the section analysis, so a broken tree skips that work rather than computing output
  nobody will print.
- **`--list-groups` is refused too.** A section list read off a broken compilation misleads the
  same way a score does, and one contract is easier to rely on than a per-flag exception.
- Both commands are the first in the tool to return an exit code from their action rather than
  always yielding 0.
- Clean builds are unaffected: same output, byte for byte, and exit 0.

**Consumer impact.** Humans' `pr-surface-report.py` parses this JSON and will now see exit 2 with
empty stdout when the tree is broken. That is the point, but it needs a matching update rather
than being surprised by it.

**Hot mode.** The contract holds there because of v0.26.0, which is what makes these two commands
run on the server at all and what carries the exit code and stderr back through the response frame.

**Restart your server after upgrading to this version:** `reforge stop && reforge serve`. A `serve`
process left running from v0.26.0 advertises the same protocol version this build does — the wire
format did not change, only the command's behavior did — so the client cannot tell them apart and
relays into the old code, which scores the degraded build and exits 0 exactly as it always did. The
gate applies to cold runs regardless; it is only relayed runs that reach the stale process. (A
server older than v0.26.0 was never affected: it advertises no protocol version at all, so the
client already declines to relay to it.) v0.28.0 removes the need to remember this by putting the
build's identity in the port file and refusing to relay to any other build.

## v0.26.0 - one command registry (fixes the hot-mode silent failure)

With a hot server running, `reforge surface-score`, `snapshot`, `cycles` and `section-shape`
printed the root help text and **exited 0**. Four of the tool's commands — including the #3 and #4
most-used, 1,331 recorded runs between them — silently did nothing whenever the fast path they
exist to use was available. An agent reads exit 0 with empty output as "ran fine, no findings".

The cause was four hand-maintained lists of the command surface that disagreed: `Program` listed
29, `ServeCommand` 21, the agent-facing skill doc 24, the README 14. `ServeCommand`'s copy was last
updated 2026-04-13, so every command added after that date was registered on the cold path and
nowhere else. Nothing failed loudly because `TryRelayAsync` reported success for any completed
socket round-trip and the server redirects stderr to `TextWriter.Null`.

- **New `CommandRegistry` is the single list.** `Program` (cold) and `ServeCommand` (hot) both
  build their root command from it, so a command cannot exist on one host and not the other.
  Adding a command is one entry plus one factory arm; a spec with no factory throws by name at
  startup on both hosts rather than going missing at runtime.
- **Relay eligibility is a registry property**, not a string list in `Program`. The five plumbing
  commands are ineligible for stated reasons (`serve` would nest a server, `stop` would kill the
  one in use, `install` and `request` write outside the repo, `skill` prints a static document),
  and the server no longer registers them. Note `skill` *was* registered server-side and could
  never be reached, the same drift in the other direction.
- **An unknown command is no longer relayed.** It reaches the cold path so `System.CommandLine` can
  report an unrecognized command with a non-zero exit. Previously any first argument was forwarded,
  and a typo came back as help text and exit 0.
- **Relay eligibility is decided from the whole argument list**, not `args[0]`. The root's
  `--solution`/`--format`/`--limit` are recursive, so `reforge --format json cycles` is valid and
  its first argument is an option; deciding on `args[0]` would have pushed every such invocation
  onto the cold path while a server sat idle.

### The relay protocol is versioned (v1)

Widening what gets relayed exposed how thin the wire format was: it could carry bytes but not a
result. Fixing that piecemeal would have left a client and server from different commits talking
past each other, so the format is now versioned, and **the version handshake happens out of band in
`.reforge-port`, before a byte is sent** — neither side can negotiate in-band, because the thing
they disagree about *is* the format.

- **Exit codes.** `TryRelayAsync` returns `int?`: the command's exit code, or `null` when the
  caller should cold-start. "The server ran this and it failed" and "there is no server" were
  previously the same `false`.
- **stderr is carried separately** instead of being redirected to `TextWriter.Null`. Some commands
  report only there — `section-shape --section <unknown>` names the bad filter on stderr and then
  prints a legitimate-looking empty result on stdout — so a relayed run used to discard the one
  actionable message. The response is length-prefixed rather than delimited, so output containing
  the header text cannot forge a section boundary and stdout survives character for character.
- **The client's working directory travels with the request.** The server runs in whatever
  directory it was started from, so a relative `--config`, `--baseline` or `snapshot --append` path
  used to resolve against the server's directory rather than the caller's — newly reachable now
  that those commands relay, and `snapshot --append` writes a file.
- **Version mismatch degrades to the cold path in both directions.** A pre-v1 client cannot parse a
  v1 port file (the protocol marker is on a second line, so its `int.TryParse` of the whole file
  fails) and skips the relay rather than printing the frame as output. A v1 client finding no
  marker says so on stderr and cold-starts rather than relaying into a server whose command table
  predates the commands it would send. Both are slower and correct.
- **No cold-path retry after dispatch.** Once a request is on the wire the server may have executed
  it, so a later transport failure reports the error instead of re-running the command locally —
  `snapshot --append` would otherwise write its CSV row twice.
- **The server answers even when handling throws.** A failure used to leave the client reading an
  empty response, indistinguishable from a clean run with no output; it now returns exit 1 and the
  message.
- `reforge stop` still sends a bare `__shutdown__` line, understood by every server version — the
  advertised fix for a version mismatch must not itself require a matching build.

Tests: `CommandRegistryTests` pins that every spec resolves to a factory whose command name matches,
that the two hosts differ by exactly the five plumbing commands, that the four previously-missed
commands are served, that `skill` is not, that the command token is found behind global options,
and that ineligible/unknown/empty/unframed requests are refused with a non-zero exit.
`ServerProtocolTests` pins the framing both ways: exit-code round trip, stream separation,
character-exact stdout, hostile output that mimics the header, multibyte text, and both directions
of the port-file version gate.

Scoring output and every command's behavior on the cold path are unchanged.

## v0.25.0 - derive canonical read DTOs from the exported Contracts surface (BREAKING config change)

v0.23.0 deleted the section-*membership* config because assembly boundaries already state it.
`canonicalReadDtos` was the same mistake one level down: a hand-authored list restating something
the code already declares. On Humans it had drifted exactly the way hand-authored lists do — three
listed names no longer existed as types at all, and 14 real DTOs went inert because their key said
`Users` and there is no `Users` assembly yet.

- **`SectionRule.CanonicalReadDtos` is deleted. No override, no escape hatch.** A section's read
  API is now derived: the *exported* data types it declares in its `<Section>.Contracts` assembly,
  or under a `Contracts/` folder in its own assembly. Both shapes occur in the wild — Humans has 26
  of the first and 15 of the second — so derivation unions them. A section with neither has not
  declared a read API, and the score says so. That absence is the point: config can no longer paper
  over a boundary that was never drawn, so the fix is to make the assembly structure right rather
  than describe it in JSON.
- **Location is never evidence of public.** A `Contracts` folder or namespace says where the author
  filed a type, not what the assembly publishes — Humans declares `internal` service interfaces in
  a `.Contracts` *namespace* today. Every candidate is gated on effective accessibility (v0.24.0's
  `SurfaceVisibility.IsExported`), read off the semantic model, never off the path or the name.
- **Resolves an inconsistency, not just a config field.** The old field was consumed two
  incompatible ways: flattened to one global set of simple names by `ScoreReturnTypeRules`, but
  section-scoped by `SectionShapeAnalyzer`'s anchor resolution. Membership now follows the declaring
  assembly like everything else, and the return-type rules match on symbol identity
  (`declaringAssembly|fullyQualifiedName`) instead of on the simple name — two assemblies may each
  declare a `UserInfo` and only one may be exported from a contracts surface.
- **The credit stays solution-wide.** A Tickets method returning Users's canonical DTO still earns
  `canonicalReadDtoReturn`. It charges for a *use* — what a method hands back — not for a
  declaration's published shape, so it follows v0.24.0's split and is not scoped or gated. What
  changed is identity, not scope.
- **The entity-leak exemption no longer depends on the credit's weight.** Setting
  `canonicalReadDtoReturn` to `0` used to silently re-enable `methodReturnsEntityAcrossSection` on
  canonical DTOs. A canonical DTO is the section's read API by definition; returning one is never a
  leak, whatever the credit is worth.
- **A config still carrying `canonicalReadDtos` is reported, not ignored.** `System.Text.Json`
  would drop the unknown key without a word — the exact silent drift this change exists to close,
  since the list used to grant credit and suppress a penalty solution-wide. `SectionRule` captures
  unrecognized members and the engine emits a `removed-config-field` warning naming each stale
  block, the same treatment `unknown-config-section` gives a stale section key.

The behavioral DTO test now counts **every shape a consumer can invoke**, not just directly declared
public ordinary methods — operators, conversions and events included, since each lives under a symbol
kind an "ordinary public method" check never sees. The property side is narrowed to match: only a
readable **instance, non-indexer** property is evidence of carrying data, exactly the filter
`DtoInventory` applies, so an admitted type always has facts to inventory rather than anchoring an
empty path set. `class SearchHit : List&lt;int&gt;` declares one property and no methods of
its own, but a consumer gets `Add`/`Remove`/`Insert` through it; an explicit interface
implementation is `private` on the class symbol yet callable by anyone who casts; a default
interface method is behavior the type never declares at all. Admitting such types would grant them
return credits, suppress entity-leak penalties, and let one win a section's primary anchor. The base
walk stops at `System.Object`/`System.ValueType`, and only **non-abstract** interface members count —
that is what keeps records in, since every record implements `IEquatable<T>`. This also tightens the
DTO-inventory descent set in `section-shape`, which shares the same test.

**`DtoInventory` walks inherited properties too.** Counting inherited data means a DTO whose
properties live on a data-only base is admitted — but the inventory that backs its anchor only read
declared members, so such an anchor carried an empty or partial path set and the conservation gate
would prove facts against nothing, never noticing an inherited fact going missing. The same gap
already applied to any `dto`-tagged type with a base class. Most-derived declaration wins, so a
shadowed or overridden property still yields one path. Two smaller exclusions come with it: indexers
(whose symbol name emits a nonsense path like `Foo.this[]`) and statics are skipped — an indexer
declared directly on a DTO was previously included, so a path can disappear here, which is the one
place anchor paths can shrink rather than grow.

Also fixed here, because deriving from declaration paths depends on it: **`LocationHelper.NormalizePath`
required only a string prefix, not a directory boundary.** With the solution at `/work/App`, a linked
source at `/work/AppContracts/Foo.cs` normalized to `Contracts/Foo.cs` — a path that never existed.
That fed classification path globs (`**/Models/**`), the new contracts-surface check, and every file
path reported to the caller as something it could open. Containment now requires the prefix to end
at a separator; a path that isn't genuinely under the solution root is returned as-is, which is what
the method already documented.

Output JSON shape is unchanged (same top-level and per-group keys, no key added or removed).

Measured on Humans against a **clean** build — `build.degraded` false and zero unresolved references
on both sides, `typesAnalyzed` 2,836 and `internalComplexityTotal` 3,127 on both sides, 46 sections:
`surfaceTotal` 17,033 -> 16,886 (-0.9%), 24 of 45 scoring sections unchanged. Three rules moved, and
the movement is the finding:

- `canonicalReadDtoReturn` -3 -> -162. Nine config blocks listed 34 DTO names between them and
  granted the credit exactly once. Derivation credits eight sections, led by Application (-84),
  Infrastructure (-24) and GoogleIntegration (-21) — none of which had a config block at all.
- `missingPrimaryInfoDto` 230 -> 110. Thirteen sections resolve a primary anchor through the derived
  set that the `<Section>Info` convention missed. Calendar moves the other way, 0 -> 10: its
  configured canonical DTO `CalendarEventInfo` is an `internal sealed record` under `Services/Dtos/`,
  so Calendar publishes no read API and the config had been asserting one no consumer can reach.
- `readSurfaceProjectionMethod` 116 -> 248. The projection surcharge only fires for a section with a
  resolved primary anchor — without it a primitive read can't be told from a projection. The newly
  anchored sections therefore reveal projection debt that had been invisible (Governance +40,
  Expenses +32).

A later re-measurement caught the Humans tree mid-breakage (3,723 compilation errors, 2,024
unresolved references) and produced materially different deltas — `canonicalReadDtoReturn` -81
rather than -162. Same change, same command, wrong tree. Only figures from a run with
`build.degraded` false are quoted here.

## v0.24.0 - score the assembly's effective public surface (BREAKING score change)

Since v0.23.0 a section IS an assembly, which makes "public surface" a compiler-enforced fact
rather than a judgement call: it is what the assembly exports. The corpus didn't reflect that.
`SolutionClassifier` admitted every non-private type, and the scoring passes checked only
**declared** member accessibility — nobody computed **effective** accessibility. So a `public`
method on an `internal` class scored full surface points, as did a `public` type nested inside an
`internal` one, for API no other section can call.

That inverted the incentive. The cheapest way to improve the score was to make things internal
without changing anything a consumer sees, while genuinely encapsulating a type — a real
decoupling win — was invisible.

- **Surface = effectively public.** A declaration scores on the surface axis only if it and every
  type containing it is `public`, walked to the outermost declaration. `protected` does not count
  (it's reachable only by deriving, and members have always required `public`), and
  `InternalsVisibleTo` does not widen surface — a test project seeing internals doesn't make them
  product surface.
- **Sizing is untouched.** Internal types stay in the corpus and `longMethod`, `largeClass`,
  `cognitiveComplexity` and the dispatcher rules still score them in full. A well-encapsulated
  section now reads as small surface plus whatever complexity it actually carries, instead of being
  penalised for having an implementation. `internalComplexityTotal` is unchanged by construction.
- **Declarations are gated; uses are not.** Rules charging for a declaration's published shape
  (DTO/service/repository/controller members, method-shape, return-shape, boundary-input,
  `oneImplementationInterface`, `readSurfaceProjectionMethod`) skip anything not effectively public.
  Rules charging for a **use** do not: `crossSectionRepository`, `crossSectionFullService`,
  `crossSectionReadInterface`, `sameSectionReadService`, `writeCapableInterfaceUsedReadOnly`,
  `crossSectionWriteSurface`, `duplicateDbSetOwner`, `diRegistration`. An internal class injecting
  another section's repository still forces the assembly reference and still calls across the
  boundary — gating those would have made coupling free and recreated the exact gaming this change
  exists to close, one rule family over.
- **Conservation anchors track exported surface only.** The Plan C gate diffs interface method
  names between baseline and now, so an internal interface in the anchor set meant deleting one of
  its methods later read as capability evaporation — for surface that scores zero and no consumer
  can reach. Anchors now cover exported interfaces and exported methods. On Humans that is
  125 -> 90 anchors and 816 -> 477 anchor methods: 42% of what the gate policed was unreachable.
  `SectionShape.ReadServiceInterfaces` / `FullServiceInterfaces` and the `missing*` rules still see
  the unfiltered lists, so shape detection and the section-shape view are unchanged.
- **Every baseline from before v0.24.0 is incomparable.** Surface totals fall by construction, so a
  `--baseline` comparison against an older file reports a large fake improvement. Re-baseline
  deliberately. Output JSON shape is unchanged — only values move.

Measured on Humans (built): `surfaceTotal` 55,716 -> 21,010 (-62.3%), `internalComplexityTotal`
3,131 -> 3,131 (0), `typesAnalyzed` unchanged. Both repository-implementation rules went to exactly
zero, which is real: all 41 of Humans' repository implementations are `internal` behind a public
interface, so the old score charged 8,250 points for surface that doesn't exist. Extracted sections
go dark as intended (Camps -95%, Events -97.5%, Calendar -97.9%), while six all-public assemblies
moved by exactly zero — `Application` alone is now 47% of the solution's surface. That is the honest
picture: Humans' published API lives in its shared contracts assembly, not in its sections.

Known gap, not fixed here: an `internal` MVC controller's actions now score nothing, because
controllers are reached by reflection rather than an assembly reference. Consistent with the
definition, but it under-counts HTTP surface.

## v0.23.0 - sections are assemblies (BREAKING config change)

`surface-score` grouped types with a config cascade: per-section interface-name lists, then
path globs, then namespace prefixes, then symbol-name globs, first match wins, with a
namespace-segment fallback. In Humans that cascade had grown to 883 lines re-describing
boundaries the solution already states — every new section was a manual config edit that
mis-grouped **silently** when forgotten, and the symbol globs (`Admin*`) were exactly the
nominal matching the scoring design's own principle #2 warns against.

A type's containing assembly says the same thing, but structurally: the compiler enforces it,
it cannot drift from the solution, and it costs zero config.

- **Grouping is now the containing assembly.** `<X>.Contracts` folds into `<X>` (a contracts
  assembly is the published face of its section, not a section), and the dot-segment prefix
  shared by every assembly is stripped for display, so `Humans.Store` reports as `Store` —
  the same group names the config used to produce. Test projects are still excluded. Grouping
  reads `ContainingAssembly`, not the enumerating project, because a project's compilation
  also sees referenced projects' source types.
- **Hard cut, no fallback.** `SectionRule.Paths/Namespaces/Symbols`, the per-section
  `repositoryInterfaces`/`serviceInterfaces`/`readServiceInterfaces` sugar, the legacy `groups`
  array, and the namespace fallback are **deleted**. A not-yet-extracted section now scores
  under whatever assembly it lives in (`Application`, `Infrastructure`, `Web`, `Domain`, `UI`).
  That is coarse and intentional: per-section visibility comes back automatically as each
  section becomes its own assembly, instead of being asserted by config that may be a lie.
- **What to do with your config:** delete the `sections` block's matchers (or the whole block).
  Stale keys are ignored, not fatal — an old config still loads, it just no longer groups.
  `sections` now carries **policy only**, keyed by the assembly-derived section name:
  `primaryInfoDto`/`settingsInfoDto`/`cacheDto`, `canonicalReadDtos`, `readShards`,
  `requires*Surface`, `grandfatheredDependencies`, `escapeHatchReadMethods`. `classifications`,
  `weights`, and the allowed-shape/dispatcher escape hatches are unchanged.
- **Ownership is derived, not declared.** `resources.dbSets.ownerByName` is gone:
  `duplicateDbSetOwner` now takes a table's owner to be the section of the `DbContext` that
  declares its `DbSet`, and fires on any class outside that section touching it. A DbSet
  declared by two contexts in different sections has no single owner and is skipped rather
  than attributed arbitrarily. Same for repo-backing: a section is repo-backed when it declares
  a repository or a DbContext. Both were hand-maintained lists before.
- **Section shapes cover every section**, not only configured ones — so the `missing*` and
  `crossSectionWriteSurface` rules now fire with no config file at all. Expect new points on a
  default-config run; set a rule's weight to `0` to silence it.
- **JSON output shape is unchanged** (`groups[]`, `byRule`, totals, `topSymbols`,
  `conservationAnchors`, …). `configuredSections` keeps its key and its type but now lists the
  solution's assemblies. Humans' `pr-surface-report.py` parses it unmodified.
- Sample solution split into real section assemblies (`SampleSolution.Camp` +
  `.Camp.Contracts`, `.Lodge`, `.Dorm`, `.Tent`, `.Reporting`) so the tests exercise assembly
  grouping and the `.Contracts` fold rather than a synthetic config.
- Fixed alongside: the test fixture treated only a `.git` *directory* as a repo root, so inside
  a git worktree it silently opened the main checkout's sample solution.
- Fixed alongside: `System.Text.Json` assigns brand-new dictionaries through the `Sections` /
  `Classifications` / `Weights` setters, discarding the `OrdinalIgnoreCase` comparers from their
  field initializers — so a config key differing only in case silently never matched. Latent
  before, but it bites now that section names are derived from assembly names instead of being
  defined by these very keys (`"camp"` no longer reaches `Camp`). The three maps are re-keyed
  case-insensitively at load, ahead of the defaults merge so a case-variant override replaces
  the default rather than sitting beside it.
- Fixed alongside: type dedup keyed on the fully qualified name alone, but every project's
  compilation reaches its references' source types, so the key had to be per ASSEMBLY. Two
  assemblies may legitimately declare the same fully qualified name (an internal helper); the
  second was dropped from scoring, and an assembly whose every type collided vanished from the
  section map. Dedup is now `assembly|displayName`; the three display-name indexes downstream
  became first-wins rather than throwing on the now-possible duplicate.
- Every type-lookup map in the scoring passes is now keyed by `SolutionClassifier.TypeKey`
  (declaring assembly + fully qualified name) instead of the name alone — `typesByDisplay` in
  both the engine and the section-shape analyzer, `readByDisplay`, the full→read `pairs` map, and
  the inline-parameter-object site counter. Keeping both same-named types in `classified` was only
  half the fix: the maps then collapsed them again, so a consumer of its own assembly's
  `Shared.IOrderService` could resolve to the *other* assembly's declaration and make the
  dependency, return-type, DI, and write-surface passes report false cross-section findings or
  suppress real ones. Keying on the *declaring* assembly keeps cross-assembly lookups correct: a
  consumer in A injecting B's type resolves through B's key, because the symbol it holds is B's.
- Fixed alongside: `canonicalReadDtos` were imported from EVERY config section, including keys
  naming an assembly that no longer exists. Canonical names apply solution-wide, so a stale key
  kept granting `canonicalReadDtoReturn` credit and suppressing `methodReturnsEntityAcrossSection`
  everywhere — the opposite of the "policy for a section that doesn't exist is inert" contract.
  Now restricted to live sections, and a new `unknown-config-section` **warning** names any policy
  block that matches no assembly, so a mis-keyed or stale block is visible rather than silently
  dropping its DTO anchors, overrides, and grandfathered debt. That matters for the migration this
  release forces: config keys used to *define* sections and now have to match derived names.
- Fixed alongside: stripping the shared prefix could land two different assemblies on one
  section name (`Company.Product` falls back to its last segment while `Company.Product.Product`
  strips to its tail — both `Product`), silently pooling two unrelated assemblies' scores into
  one group. Post-strip collisions now fall back to the full folded name; the guard keys on the
  folded name so the intended `X` + `X.Contracts` collapse is untouched.

## v0.22.0 - guard --baseline against a build-state mismatch

`surface-score` gives materially different totals for the same commit depending on whether the
solution had a real `dotnet build` first (v0.21.0 traced this to cross-section/DI/entity-return
rules under-resolving on an unbuilt workspace), but `--baseline` never checked whether the
baseline and the current run were even measured in the same build state. A baseline captured on
an unbuilt worktree compared against a freshly-built current run reported a uniform "regression"
that was really the measurement changing under it — this burned a real refactor run and is why
issue #9 exists.

- `SurfaceScoreBaseline.Compare` now reads the baseline JSON's `build` block (`degraded`,
  `appearsUnbuilt`, added in v0.20.0/v0.21.0) and compares it against the current run's
  `BuildHealth`. A baseline that predates the `build` block (pre-v0.20) is treated as an
  **unknown** state, never as implicitly clean — comparing it against any known current state
  counts as a mismatch, same as comparing two known-but-different states.
- A mismatch adds a `warning` diagnostic (`baseline-build-state-mismatch`) naming both states,
  e.g. "baseline was captured on a degraded/unbuilt workspace (appearsUnbuilt=true) but the
  current run compiled cleanly; the comparison may be off by several percent, concentrated in
  crossSection*/diRegistration/methodReturnsEntity rules." Surfaced in Compact/Markdown (existing
  diagnostics rendering) and as a new `build.diagnostics`-style entry in JSON's `diagnostics`.
- The comparison is **not refused** — the user may legitimately want it. Instead the verdict is
  marked low-confidence: `lowConfidence=true` in Compact, a `**LOW CONFIDENCE**` marker in
  Markdown, and an additive `baseline.lowConfidence: true` in JSON. All three are omitted
  entirely when the build states match, so a matched comparison (both clean or both degraded)
  produces byte-identical output to before this change.
- Suggestions (1) resolution-confidence signal and (2) unbuilt-workspace detection from issue #9
  were already shipped (v0.20.0–v0.21.0); (3) an in-process `--build`/`--ensure-built` flag was
  declined as out of scope — reforge is a read-only one-shot CLI, shelling out to `dotnet build`
  belongs in the caller's workflow, not the tool.

## v0.21.2 - partial types report their full source size

Follow-up to v0.21.1 (resolves the known follow-up noted there). The per-type `Lines` metric
measured only one of a partial type's declarations — whichever survived dedup — so multi-file
partial types were undercounted. That understated the size component of the composite score and
could let a large partial slip under the small-type gate (`< 5 methods && < 50 lines`).

- `Lines` now sums the line spans of every declaration of the type, skipping generated `obj/`
  declarations so it stays "total source lines" (consistent with the collection-time filter).
  Non-partial types are unaffected — they have a single declaration.
- Regression test: the sample two-file `PartialHealthFixture` (an 11-line part + a 6-line part)
  now reports 17 lines; before the fix it reported 11.

## v0.21.1 - partial types no longer crash health analysis

`code-health` / `surface-score` threw `ArgumentException: Syntax node is not within syntax
tree` whenever it analyzed a partial type whose declarations span multiple files and that
cleared the small-type gate (5+ methods or 50+ lines). Cohesion (LCOM) analysis anchored a
single `SemanticModel` to one of the type's syntax trees, then called `GetSymbolInfo` on
identifiers from method bodies living in the *other* files — which Roslyn rejects outright,
aborting the whole analysis.

- `ComputeCohesionAsync` now resolves the correct `SemanticModel` per method body
  (`model.Compilation.GetSemanticModel(body.SyntaxTree)` when the body lives in a tree other
  than the anchored model). Methods declared in secondary partial files now contribute to the
  cohesion graph instead of crashing it.
- Regression test + a two-file `PartialHealthFixture` in the sample solution exercise the
  cross-tree path; the test fails (with that exact `ArgumentException`) without the fix.
- Known follow-up, pre-existing and not addressed here: the per-type `Lines` metric still
  measures only one partial declaration, so size-based scoring undercounts multi-file partial
  types.

## v0.21.0 - surface the degraded-build errors

When `surface-score`'s MSBuildWorkspace load doesn't compile cleanly it marks the result
degraded — but until now it reported only a count ("6 compile error(s)") with no file, line,
CS-code, or message. The warning was unactionable: you couldn't tell a genuine code break from
a workspace-load gap (a source generator reforge didn't run), and you couldn't fix it. This
closes that pure observability gap — the raw Roslyn diagnostics were already in hand at the
spot that counted them; they were just thrown away.

- `BuildInspector` now RETAINS the error-severity diagnostics it was only counting: per error
  it captures id (CSxxxx), severity, project, solution-relative file path, line/column, and
  message. Diagnostics are deduped on `(id + file + line + message)` and ordered deterministically
  by `(project, file, line)`.
- The counts (`compilationErrorCount`, `unresolvedReferenceCount`) are unchanged — they remain the
  raw compiler totals. The listed detail is deduped, so the list can be shorter than the count
  (two identical errors at the same line collapse to one); this is intentional noise reduction.
- All three formats surface the errors when degraded:
  - **JSON** — additive `build.diagnostics: [{ id, severity, project, file, line, message }]` and
    `build.diagnosticsTruncated`. The existing `build.*` fields are untouched. Both new keys are
    OMITTED on a clean build — no new output when nothing's wrong.
  - **Compact + Markdown** — each error under the existing warning, one per line:
    `  CSxxxx  <path>:<line>  <message>  (<project>)`, with a `(+N more)` footer when truncated.
- New `--max-build-diagnostics <n>` (default 25; 0 = unlimited) caps the listed detail. The cap
  only bounds the list; it never affects the counts.
- This is read-only reporting: scoring numbers (total, byRule, per-group) are unchanged. Whether
  the residual errors are a reforge load bug or a genuine break is now a diagnosable follow-up —
  you can finally see them.

## v0.20.0 - conservation gate

Under `--baseline`, surface-score now classifies what happened to read/service behavior
that was removed in a diff, per section. Why: the Pareto gate already catches a surface
drop bought with complexity, but it can't tell a real consolidation ("deleted a read
method; its fact already lived on the canonical DTO") from gaming ("the method moved
sideways into a helper") or harm ("the capability evaporated"). This is the lesson from
the Humans Camps refactor, generalized.

- Three `SuspiciousImprovement` verdict kinds per section: `canonical-consolidation`
  (improvement) when every removed method's fact is covered by the primary/cache/settings
  DTO inventory or a documented shard; `helperExtractionNoConceptDeleted` (not an
  improvement) when a NEW stateless sink absorbed a removed method; `capability-evaporation`
  (not an improvement) when a removed fact is uncovered. Helper absorption is checked FIRST,
  so a sideways move can't be laundered into a consolidation by ambiguous coverage.
- Coverage is checked against the Plan B `conservationAnchors` inventories (recursive DTO
  member paths + interface method lists), never inferred from score deltas — so the gate is
  immune to unrelated DTO churn and is fully auditable. Settings/config facts consolidate
  into `settingsInfoDto`, camp data into `primaryInfoDto`/`cacheDto`.
- Per-method evidence rows (`conservationEvidence` in `--format json`):
  `{ removedMethod, coverageKind (existingDtoFact|addedDtoFact|documentedShard|helper|
  uncovered|ambiguous), targetDto, coveredBy, missingInfoFacts }` — the audit trail behind
  each verdict. Ambiguous coverage leans toward consolidation but is surfaced as advisory.
- New additive `helperCandidates` key in `--format json` (stateless sink classes + their
  public methods) so the gate can diff baseline vs current to find a NEW helper.
- A baseline JSON predating `conservationAnchors` (pre-v0.19) degrades coverage to ambiguous
  with a `baseline-anchors-missing` precision diagnostic rather than guessing.
- No new scored rules: the gate emits improvement verdicts and zero-point advisories only,
  policing trades rather than adding another gameable hill to climb.

## v0.19.0 - section architecture

surface-score now understands section architecture: it resolves each configured section's
shape (owned repositories, read/full service interfaces, primary/settings/cache DTOs,
documented read shards, charged read methods, cross-section use) and scores five new
surface-axis rules from it. A new `section-shape` command renders the full shape for an
agent. Why: the prior rules saw individual symbols, not the read/write/DTO contract a
section is supposed to keep; these rules make a leaking or incomplete section boundary
visible, and the conservation anchors give Plan C's gate a stable identity to hold a
refactor to.

- New shared `SectionShapeAnalyzer` consumes the Plan A `SolutionClassifier` output and
  resolves, per configured section: read/full interface pairing, primary/settings DTO
  anchors (explicit config, the `<Section>Info` / `<Section>SettingsInfo` convention, or a
  `canonicalReadDtos` fallback so a plural section name like `Camps` still resolves the
  singular `CampInfo`) with recursive member-path inventories, cache DTO (configured,
  inferred from a `Cached*`/`*Cache`
  decorator's cache-field value type, or default-to-primary), charged read methods (via
  the behavioral `ReadSurface` classifier), missing surfaces (gated to repo-backed via
  `SectionFacts`), and cross-section write-surface use with escape analysis.
- Five new surface-axis rules (weights): `crossSectionWriteSurface` (15) when a class in
  one section injects another section's write/full interface but every observed call is
  read-covered and the dependency does not escape analysis; `missingReadSurface` /
  `missingWriteSurface` / `missingPrimaryInfoDto` (10) for a repo-backed section lacking
  that surface; `readSurfaceProjectionMethod` (4) per read-interface method that returns a
  projection/predicate/scalar/composed view instead of the section's primary Info DTO.
- Escape analysis: when an injected cross-section write dependency is passed onward,
  returned, captured, or otherwise escapes, the read-only verdict is unconfirmed, so a
  `crossSectionWriteSurfaceUnverified` advisory diagnostic is emitted instead of a
  confident penalty. The confident cross-section penalty suppresses the generic
  `writeCapableInterfaceUsedReadOnly` for that pair. Grandfathered dependencies
  (`grandfatheredDependencies`) and escape-hatch reads (`escapeHatchReadMethods`) are
  exempt from the section penalties as documented visible debt.
- New additive `conservationAnchors` key in `--format json`: per section, each canonical
  DTO (FQ-keyed, with recursive member paths) and each read/full interface (with method
  signatures + attributed surface points). Always emitted, independent of any top cap.
- New `reforge section-shape` command (Compact / Markdown / JSON): renders each section's
  resolved shape plus advisory candidates (derivable reads, missing info facts,
  cache-answerable facts, cross-section unverified).
- Behavioral, not nominal: read-method charging and cross-section read-cover are decided
  by return/call shape and escape analysis, never by name globs. All five rules are
  penalties or surcharges; advisories are zero-point.

## v0.18.1 - degraded-build detection (issue #9)

surface-score now detects when it analyzed a solution that did not compile cleanly
and would otherwise silently under-count cross-project rules (diRegistration,
crossSectionFullService, crossSectionReadInterface, methodReturnsEntityAcrossSection).
Why: a partial score read as complete corrupts baseline comparisons - and Plan C's
conservation gate compares two scores per commit, so this had to land first.

- New `BuildInspector` counts error-severity diagnostics + the unresolved-reference
  subset (CS0246/CS0234/CS0012) across all project compilations, plus a best-effort
  "appears unbuilt" filesystem probe (no `*.cs` under any project `obj/`).
- New additive `build` object in `--format json`:
  `{ degraded, compilationErrorCount, unresolvedReferenceCount, appearsUnbuilt }`.
  The existing `diagnostics` array is unchanged.
- A `degraded-build` warning is pushed into the diagnostics array (compact + markdown
  render it) and a prominent `WARNING:` line is written to stderr (never stdout).
- Diagnostic-only: no score math changed. Exit code stays 0; gating is deferred to Plan C.
