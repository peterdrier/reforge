# Multi-repo calibration — 2026-12-10

Reforge 0.36.0 (`main` 30f7764) and this branch (unified `IsTestProject`) run against ten public
solutions plus Humans. Goal: find where scores and sections stop meaning what they mean on Humans.

**Setup.** Windows 11, SDK 11.0.100 (FluentValidation pinned 10.0.401 by `global.json`), shallow
clones, `dotnet build -c Debug` first. Commands: `surface-score`, `snapshot --by-assembly`,
`section-shape` (all `--allow-degraded`) and `misplaced`, `--format json`. Token figures are the
keyless estimate throughout (`requests=0`). The machine was shared with other sessions, so times are
upper bounds.

## 1. Build and load reliability

| Repo | Shape | Projects loaded | `dotnet build` | Reforge build state |
|---|---|---|---|---|
| ardalis/CleanArchitecture | Clean Architecture template | 9/9 | ok, 12 s | clean |
| jasontaylordev/CleanArchitecture | Clean Architecture template | 13/13 | ok, 19 s | clean |
| dotnet-architecture/eShopOnWeb | layered web app + Blazor WASM | 10/10 | ok, 17 s | degraded: 5 errors (Blazor `App` unresolved), 6 load "failures" (5 NuGet audit warnings, 1 `.dcproj`) |
| jbogard/MediatR | library + 9 example hosts | 14/14 | ok, 8 s | degraded: 0 errors, 0 unresolved, 2 load "failures" (package TFM warnings) |
| FluentValidation | library | 4/4 | ok, 9 s | clean |
| AutoMapper | library | 6/6 | ok, 6 s | degraded: 0 errors, 0 unresolved, 2 load "failures" (package TFM warnings) |
| serilog/serilog | library family + samples | 72/72 | failed, 26 s (NativeAOT linker, one sample) | degraded: 1 error (Blazor `App`), 1 unresolved |
| Humanizr/Humanizer | library + in-solution source generator | 13/13 | ok on 3rd try (NU190x warn-as-error, then Nerdbank.GitVersioning on a shallow clone) | degraded: 250 errors, all generator output missing |
| Swashbuckle.AspNetCore | library family + 26 test web sites | 43/43 | ok, 16 s | degraded: 128 errors, 81 unresolved (`artifacts/obj` AssemblyInfo without `System`) |
| kgrzybek/modular-monolith-with-ddd | modular monolith, DDD | 47/47, 2 load failures | failed (NU1902 warn-as-error; MSBuild.Sdk.SqlProj rejects SDK 11) | degraded: 242 errors, 88 unresolved |
| Humans | modular monolith | 130/130 | as checked out | degraded: 20 errors, all in the `docs` project |

Every command exited 0 on every repo (with `--allow-degraded`). Only 3 of 10 OSS repos load clean.

- **Warnings counted as load failures.** `WorkspaceHelper` counts every
  `WorkspaceDiagnosticKind.Failure`, and MSBuildWorkspace reports NuGet audit (NU190x) and package
  TFM-support warnings at that kind ("Msbuild failed when processing the file … with message:
  Package 'X' has a known … vulnerability"). MediatR and AutoMapper are degraded by nothing else,
  so `snapshot` refuses to write a clean row for a solution that compiles with zero errors.
- **Blazor WebAssembly components unresolved.** eShop `BlazorAdmin/Program.cs` and serilog's
  `BrowserConsole` sample both fail on `App` (CS0246): the Razor-generated component type is not in
  the workspace compilation.
- **In-solution generator newer than Reforge's Roslyn.** Humanizer's generator compiles against
  Microsoft.CodeAnalysis 5.6.0; Reforge hosts 5.3.0. Every one of the 250 errors names a generated
  type (`LocaleNumberFormattingOverrides`, `CollectionFormatterRegistryRegistrations`), consistent
  with the generator failing to load. Likely, not proven (no CS8032 captured).
- **`appearsUnbuilt` misreads the artifacts layout.** jasontaylor, Humanizer and Swashbuckle set
  `UseArtifactsOutput`; all three report `appearsUnbuilt: true` after a successful build because no
  `obj/` sits beside the project. Only the warning wording depends on it.

## 2. Wall-clock

Seconds per command, baseline binary, run one at a time.

| Repo | prod LOC | surface-score | snapshot | section-shape | misplaced |
|---|---:|---:|---:|---:|---:|
| ardalis | 1,513 | 7.7 | 7.5 | 5.2 | 5.0 |
| jasontaylor | 1,929 | 7.6 | 8.1 | 6.2 | 6.5 |
| eShopOnWeb | 5,300 | 10.5 | 10.9 | 4.8 | 7.3 |
| MediatR | 4,651 | 9.5 | 10.3 | 6.6 | 6.9 |
| FluentValidation | 11,671 | 7.5 | 7.6 | 5.8 | 4.1 |
| AutoMapper | 10,172 | 15.9 | 15.7 | 7.7 | 7.8 |
| serilog | 53,605 | 57.5 | 68.9 | 38.5 | 45.4 |
| Humanizer | 71,838 | 48.3 | 49.2 | 23.9 | 24.1 |
| Swashbuckle | 15,741 | 42.4 | 38.1 | 27.4 | 23.3 |
| modular-monolith | 24,534 | 18.8 | 17.7 | 10.5 | 13.5 |
| Humans | 206,210 | 128 | 195 | 70 | 74 |

- Workspace open is a ~5 s floor: the two 1.5–2 kLOC templates take 5–8 s per command.
- Time tracks project count more than LOC: Swashbuckle (43 projects, 16 kLOC) takes 42 s,
  FluentValidation (4 projects, 12 kLOC) 7.5 s.
- `snapshot` costs the same as `surface-score` (it scores); `section-shape` and `misplaced` run at
  50–70% of that.
- Humans times overlap heavy load from other sessions; the "after" runs below were up to 55% slower
  than the same commands here for the same reason. Compare times within a column, not across runs.

## 3. Classification and sections

### 3.1 `IsTestProject`, before and after

Before, two predicates: `SolutionClassifier` and `SolutionWalker` matched `Test` anywhere in the
name; `FileDependencyGraph` and `SnapshotAnalyzer` matched `Test` or `Spec`. After, one predicate in
`SolutionClassifier`, used by all four:

1. unconditional literal `<IsTestProject>true` → test;
2. a test framework or test SDK package (`Microsoft.NET.Test.Sdk`, xUnit v2/v3, NUnit, MSTest,
   TUnit, `MSTest.Sdk`) → test, even under `<IsTestProject>false` (fixture libraries);
3. unconditional literal `<IsTestProject>false` → production;
4. otherwise a whole test word in the name: `Test`/`Tests`/`Spec`/`Specs` as a PascalCase word or
   dotted segment. `Contest`, `Latest`, `Attestation`, `Specification` and `Testing` are not.

The project file is read rather than metadata references, which in an ad-hoc workspace are the
test host's own.

Applied to all 396 `.csproj` files on disk across the eleven repos:

| Decided by | Projects |
|---|---:|
| name | 336 |
| framework package | 58 |
| `<IsTestProject>true` | 2 |

- **One project changes, and the change is a fix:** `Swashbuckle.AspNetCore.ApiTesting`, a shipped
  NuGet package under `src/`, was test by name (`Contains("Test")`) and is now production.
- The `Test`-vs-`Test|Spec` split between passes touched one corpus project, Humanizer's
  `Specialized` docs sample, which is outside `Humanizer.slnx`.
- Humans: 0 of 130 projects change. Its 62 test projects are all reached by name: the xUnit
  packages come from `Directory.Build.props`, which the predicate does not read.

Swashbuckle, baseline → branch:

| Measure | Before | After |
|---|---:|---:|
| total | 8,468 | 8,994 (+526, +6.2%) |
| surface / implementationShape | 4,810 / 3,658 | 5,049 / 3,945 |
| types / prod LOC | 402 / 15,741 | 427 / 16,653 |
| sections | 33 | 34 (`Swashbuckle.AspNetCore.ApiTesting`, 526) |
| test projects / test LOC | 18 / 45,606 | 16 / 43,782 |
| unattributed test projects | 8 | 4 |

`misplaced` is unchanged on Swashbuckle. The other nine repos, `surface-score`:

| Repo | Before | After |
|---|---:|---:|
| ardalis | 1,383 | 1,383 |
| jasontaylor | 1,271 | 1,271 |
| eShopOnWeb | 3,196 | 3,196 |
| MediatR | 2,256 | 2,256 |
| FluentValidation | 6,443 | 6,443 |
| AutoMapper | 9,488 | 9,488 |
| serilog | 18,294 | 18,294 |
| modular-monolith | 14,604 | 14,604 |
| Humanizer | 55,731 | 55,706 |

All identical (totals, rules, tests, LOC) except Humanizer, whose tree changed between runs, not
the binary: Nerdbank.GitVersioning began failing design-time evaluation of `Humanizer.csproj` on
the shallow clone (1 load failure, 36,827 errors, 4 files dropped). Re-run on the same tree, the
baseline binary also gives 55,706. So 36,827 errors moved the score 0.04%: the error count says
nothing about how far off a degraded score is.

### 3.2 Test fixtures outside the rule

28 projects sit under a `test/` or `tests/` directory with no test word and no framework package:
Swashbuckle's 26 `test/WebSites/*` hosts, `MediatR.Benchmarks`, and modular-monolith's
`CompanyName.MyMeetings.SUT`. Both rules score them as production. On Swashbuckle they are 26 of 34
sections and fill all five `topFiles` slots of the solution snapshot row
(`test/WebSites/TodoApp/Program.cs`, reach 112). No production project in the corpus lives under a
test directory.

### 3.3 Multi-targeted projects counted once per target

MSBuildWorkspace loads a project once per target framework. `SurfaceScoreEngine.ProjectReferences`
dedupes by `FilePath` and `SolutionClassifier` by assembly and type; four passes do not:
`SolutionWalker.ProductionDocumentsAsync`, `TestMass` (both passes), `FileDependencyGraph`'s test
branch and `SnapshotAnalyzer`'s class and method distributions.

| Repo | Test `.csproj` | Test projects reported | Test LOC reported | Test LOC on disk |
|---|---:|---:|---:|---:|
| AutoMapper | 4 | 8 | 135,158 | 48,507 |
| Humanizer | 5 | 9 | 298,508 | 78,855 |
| serilog | 33 | 100 | 95,736 | — |
| MediatR | 2 | 5 | 20,636 | — |
| FluentValidation | 2 | 4 | 32,417 | — |
| Swashbuckle | 8 | 18 | 45,606 | — |

Humans, eShop, jasontaylor and modular-monolith are single-target and their counts match.

- AutoMapper reports test LOC at 1,329% of production; on disk it is ~480%. Test score (1,689) is
  inflated by the same factor.
- `misplaced` prints Humanizer's one finding (`TransformersBenchmarks.AllTransforms`) three times,
  once per target, and `verdictCounts` triples with it.

### 3.4 Satellite detection

| Repo | Satellite → home | Verdict |
|---|---|---|
| Humans | 8 × `Humans.X.Contracts` → `Humans.X` | correct |
| ardalis | `UseCases` → `Infrastructure` | wrong: application layer |
| jasontaylor | `Application` → `Infrastructure` | wrong: application layer |
| modular-monolith | 4 × `Modules.X.Domain` → `X.Infrastructure` / `X.Application` | wrong: domain layer |
| MediatR | `MediatR.Contracts` → `MediatR.Examples` | wrong home: a sample implements most of it |
| Swashbuckle | `Swagger` → `SwaggerGen` | debatable: contracts plus middleware, shipped separately |

6 of 8 OSS rows fold a core layer into its adapter. Clean Architecture and DDD put ports
(`IApplicationDbContext`, `IRepository<T>`) in the core and implement them in Infrastructure, which
is exactly the structural signature the rule looks for. Each row charges `foldableSatellite` 25 and
folds the core into the infrastructure section, so section totals for those repos describe merged
layers.

### 3.5 Non-Humans shapes

- **Single-assembly libraries** (FluentValidation, AutoMapper) have 1–2 sections, so cross-section
  rules are idle and `sectionSize` takes 21% (FluentValidation) and 7% (AutoMapper) of the total.
- **Samples are sections.** MediatR: 9 of 11 sections are `Examples.*`; serilog: 40 sections
  including every sample host. Scores for these repos mostly price demo code.
- **Unattributed test projects** in layered repos: modular-monolith 17 of 19, eShop 4 of 4,
  jasontaylor 4 of 6, ardalis 3 of 3. Their test score is 0, so `testSize` is idle there.

## 4. Rule calibration

| Repo | total | pts/kLOC | top rules (share of total) |
|---|---:|---:|---|
| ardalis | 1,383 | 914 | exportedReadMethod 31%, exportedWriteMethod 19%, exportedUnusedExternally 19% |
| jasontaylor | 1,271 | 659 | methodCount 27%, exportedWriteMethod 25%, exportedReadMethod 15% |
| eShopOnWeb | 3,196 | 603 | methodCount 27%, exportedWriteMethod 22%, exportedUnusedExternally 9% |
| MediatR | 2,256 | 485 | methodCount 31%, methodComplexity 22%, exportedWriteMethod 16% |
| FluentValidation | 6,443 | 552 | methodCount 22%, sectionSize 21%, exportedReadMethod 16% |
| AutoMapper | 9,488 | 933 | methodCount 23%, exportedWriteMethod 18%, exportedUnusedExternally 15% |
| serilog | 18,294 | 341 | methodCount 25%, methodComplexity 23%, exportedWriteMethod 18% |
| Humanizer | 55,731 | 776 | classSize 29%, sectionSize 24%, methodCount 18% |
| Swashbuckle | 8,468 | 538 | exportedWriteMethod 27%, methodCount 21%, methodComplexity 20% |
| modular-monolith | 14,604 | 595 | crossSectionRepository 29%, methodCount 27%, exportedWriteMethod 11% |
| Humans | 79,369 | 385 | methodComplexity 29%, methodCount 25%, sectionSize 13% |

- **Source-generator output is priced as surface.** ardalis: 13 of the top 25 symbols, 402 points
  (29% of its 1,383), sit in `obj/**/*.g.cs` from Vogen and Mediator (`TryParse` 63, `Publish` 56,
  `Send` 54), charged by `exportedReadMethod`, `exportedWriteMethod`, `exportedUnusedExternally` and
  `methodParameterOverflow`. The implementation-shape axis already skips generated declarations
  (`GeneratedPartialScoringTests`); the surface axis does not.
- **One file can own a repo.** Humanizer's `HumanizerSourceGenerator` (`CanonicalLocaleAuthoring.cs`)
  scores 15,293, 27% of the repo, almost all `classSize`.
- **`crossSectionRepository` dominates DDD modules** (modular-monolith 4,200, 29%), inflated by the
  wrong Domain → Infrastructure folds above.
- Points per kLOC spread 341–933 with Humans at 385; the extremes are explained by the issues above
  (generated surface in ardalis, multi-target test mass and one-section libraries in AutoMapper), not
  by code that is two and a half times worse.

## 5. TokenEstimator

| Repo | prod tokens (est.) | tokens / prod LOC |
|---|---:|---:|
| modular-monolith | 366,346 | 14.9 |
| jasontaylor / eShop | 29,589 / 81,175 | 15.3 |
| Swashbuckle | 243,328 | 15.5 |
| Humanizer | 1,145,775 | 15.9 |
| serilog | 917,551 | 17.1 |
| ardalis | 26,363 | 17.4 |
| MediatR | 83,136 | 17.9 |
| AutoMapper | 191,152 | 18.8 |
| Humans | 4,131,228 | 20.0 |
| FluentValidation | 256,267 | 22.0 |

- Every figure is the linear model fitted on 3,396 Humans files; no run here had a key, so its
  2%/10% error bound is unverified off Humans.
- OSS code runs 15–22 tokens per LOC against Humans' 20; FluentValidation's XML-doc density puts it
  highest. Nothing here shows the estimate wrong, and nothing shows it right.

## 6. Recommendations, ranked by evidence

**Day 1 PM — mechanical, evidence on several repos, no design question open:**

1. **Stop counting MSBuild warnings as load failures.** 2 of 10 repos (MediatR, AutoMapper) are
   degraded with zero errors and every project loaded; 5 of eShop's 6 load failures are NuGet audit
   warnings. Count a load failure only for a project that is missing or failed to evaluate, and
   print the rest as warnings.
2. **Dedupe multi-targeted projects by `FilePath`** in `SolutionWalker`, `TestMass`,
   `FileDependencyGraph` (test branch) and `SnapshotAnalyzer`, as `ProjectReferences` already does.
   6 of 10 repos over-count test projects 1.8–3× and test LOC up to 3.8×; `misplaced` repeats rows.
3. **Skip generated declarations on the surface axis**, as implementation shape does. 29% of
   ardalis is Vogen/Mediator output.

**Day 2 — needs a design decision first:**

4. **Satellites in layered code.** 6 of 8 OSS satellite rows fold a core layer into its adapter;
   one more picks a sample as home. Candidate: a satellite declares no behaviour-bearing classes (Humans
   `Contracts` projects hold interfaces and DTOs; `Application`/`Domain` hold handlers and entities).
   Verify against Humans' 8 before changing.
5. **Treat a project under `test/` or `tests/` as test at the name tier.** Exactly 28 corpus
   projects would move, all fixtures or benchmarks; no production project lives there.
6. **Check `artifacts/obj` in `AppearsUnbuilt`** (3 repos misreported).
7. **Report generator load failures and bump Roslyn.** Humanizer's generator targets 5.6.0 vs our
   5.3.0; 250 errors follow.
8. **Blazor WASM components** (`App` unresolved in 2 repos): find out whether a workspace property
   enables the Razor generator for them.
9. **Verify TokenEstimator off Humans** with `count_tokens` on ~200 files from FluentValidation,
   serilog and modular-monolith.
10. **Attribute tests in layered repos** (17 of 19 unattributed in modular-monolith): attribute a
    test project to the section of the production project it references most.
