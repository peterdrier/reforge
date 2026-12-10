# Weight calibration, anti-spiral and equilibrium audit — 2026-12-10

Reforge `main` @ `bcd5b33` (`scoringVersion` 4) scored against 43 solutions, with every weight and
curve tested for two failure modes: an optimizer collapsing a large solution into one assembly, and
an optimizer shattering a small one. Branch `t3/calibrated-weights-v5` carries the result.

## Verdict

**Anti-spiral: pass.** The v4 size curve needs no change. Three weights move, because three
legitimate refactorings did not pay and nothing but a weight was in the way.

| Weight | v4 | v5 | Inequality it restores |
|---|---:|---:|---|
| `crossSectionFullService` | 24 | **28** | full − read > 3 reads + 3 unused surcharges (22 > 18): adding a sibling read interface to narrow one consumer pays (was 0) |
| `crossSectionConcreteService` | 36 | **48** | concrete − full ≥ 10 unused surcharges (20 ≥ 20): dropping an interface another section consumes never pays for a ten-method service (was −8) |
| `oneImplementationInterface` | 24 | **12** | below full − read − 2 unused (12 < 18): narrowing a full interface's last outside consumer still pays once this switches on (was +10) |

| Measure | v4 | v5 |
|---|---:|---:|
| Refactoring moves priced honestly (49 judged) | 41 | **44** |
| Tests, no test edited | 1,076 / 1,076 | 1,076 / 1,076 |
| `ScoringCorpus` pairs (verdict flips) | 65 / 71 | 65 / 71 (0) |
| Gate 1 fixtures newly gameable | — | 0 |
| Tier separation, total per kTok (AUC) | 0.62 | 0.64 |
| Median change in a repo's total | — | 0.25% |
| Humans total | 82,358 | 82,434 (+0.1%) |
| Collapse and split equilibria | — | unchanged, bar one merge margin (§3) |

Everything else that looked wrong is pinned by a Gate 1 fixture or needs a rule change, not a
weight (§6, §7).

## 1. Method

- **Corpus.** 43 solutions in twelve tiers, scored with `surface-score --all --allow-degraded`.
  42 enter the statistics; Refit is left out (its solution compiles the same ~208k tokens of
  shared source into ~50 sample projects, 10.4M tokens of duplicates). Radarr, Polly and
  PerformanceMonitor pin an SDK patch that is not installed, which stops the workspace cold; they
  were scored from disposable clones with the pin relaxed.
- **Instrument.** A study-only patch (never merged) adds two dumps to a scoring run: the
  assemblies that name each exported symbol, and the target section of each `crossSection*`
  charge. Its score output is byte-identical to the stock binary on SampleSolution. A second mode
  records the files that name each symbol, for Reforge and Humans.
- **Re-pricer.** Every entry is re-priced from its own detail (`CC n`, `n declarations`,
  `n tokens`) under a candidate config. Under v4 it reproduces all 42 reports entry for entry.
- **Merge model.** A partition of a solution's sections is scored by re-pricing `sectionSize` on
  merged tokens, dropping the dependency charges between merged sections, recomputing
  `projectReference` and `mutualSectionDependency` on the merged graph, and withdrawing surface no
  assembly outside the merged section names. It reproduces every report's total exactly.
- **Split model.** One assembly is cut along its file-level dependencies. A part pays
  `sectionSize` alone; every method another part names pays `exportedRead/WriteMethod`; tagged
  services pay `crossSection*` per consuming file; each named pair pays `projectReference`; every
  outside section pays one more reference per extra part it names.
- **Baseline for a merge.** Surface nothing outside its assembly names is withdrawn first, in
  both the before and the after, so a merge is not credited with what `narrow-visibility` already
  offers.
- **Live check.** v5 totals predicted by the re-pricer match the v5 binary rule for rule on
  Reforge, SampleSolution, eShopOnWeb, modular-monolith-ddd and Humans.

## 2. Corpus

| Tier | n | v4 pts/kTok | v5 pts/kTok | surface/kTok | shape/kTok |
|---|---:|---:|---:|---:|---:|
| humans | 1 | 19.9 | 20.0 | 4.6 | 15.4 |
| clean-lib | 9 | 33.1 | 33.0 | 11.9 | 18.7 |
| large-lib | 6 | 34.0 | 33.9 | 10.5 | 22.5 |
| reforge | 1 | 36.9 | 36.9 | 2.6 | 34.2 |
| ai-app | 8 | 38.2 | 37.8 | 7.1 | 29.9 |
| clean-small | 6 | 38.5 | 37.6 | 15.1 | 16.4 |
| mixed-app | 1 | 39.5 | 39.4 | 26.2 | 13.2 |
| clean-modular | 1 | 41.2 | 41.1 | 29.1 | 12.0 |
| large-app | 2 | 41.5 | 41.5 | 10.4 | 31.1 |
| clean-template | 2 | 42.1 | 42.1 | 29.5 | 12.5 |
| large-monolith-lib | 3 | 49.9 | 49.4 | 8.6 | 40.8 |
| legacy-monolith | 2 | 53.6 | 53.6 | 24.1 | 29.5 |

AUC is the chance a legacy or AI-built solution scores above a clean one (0.5 is none); ρ is rank
correlation with the tier prior (clean 0, mixed 1, legacy/AI 2).

| Measure (per kTok) | v4 AUC | v5 AUC | v4 ρ | v5 ρ |
|---|---:|---:|---:|---:|
| total | 0.62 | 0.64 | +0.24 | +0.28 |
| surface axis | 0.28 | 0.29 | -0.34 | -0.34 |
| implementation-shape axis | 0.78 | 0.78 | +0.44 | +0.44 |

- **The two axes pull opposite ways.** Implementation shape ranks the tiers as expected (0.78).
  Surface ranks them backwards (0.28). The total lands near chance.
- **This is mostly library against application, not good against bad.** 21 of the 24 clean
  solutions are libraries, whose public API is the product; the legacy and AI-built ones are
  applications in one or two assemblies. Read the surface AUC as "this axis was built for
  sections of an application", not as a defect to tune away.
- Humans is the lowest in the corpus at 19.9 points per kTok.

Per rule, v4, share of a repo's total and the same AUC on points per kTok:

| Rule | Axis | Fired in | Median share | p90 share | Max share | AUC |
|---|---|---:|---:|---:|---:|---:|
| methodComplexity | shape | 42/42 | 16.6% | 30.4% | 44.3% | 0.71 |
| methodCount | shape | 42/42 | 17.2% | 26.2% | 30.6% | 0.10 |
| sectionSize | shape | 37/42 | 15.8% | 30.9% | 44.3% | 0.89 |
| exportedWriteMethod | surface | 42/42 | 6.7% | 21.2% | 27.2% | 0.10 |
| classSize | shape | 36/42 | 3.0% | 31.9% | 54.1% | 0.76 |
| exportedReadMethod | surface | 42/42 | 6.7% | 17.7% | 26.5% | 0.28 |
| exportedUnusedExternally | surface | 42/42 | 5.8% | 13.4% | 16.5% | 0.20 |
| oneImplementationInterface | surface | 33/42 | 0.5% | 5.2% | 15.4% | 0.50 |
| methodParameterOverflow | surface | 42/42 | 1.1% | 3.2% | 6.9% | 0.52 |
| optionsBag | surface | 36/42 | 0.5% | 3.0% | 4.7% | 0.59 |
| publicDtoType | surface | 30/42 | 0.1% | 3.6% | 6.1% | 0.82 |
| actionDispatcher | shape | 32/42 | 0.4% | 1.5% | 8.2% | 0.62 |
| crossSectionRepository | surface | 4/42 | 0.0% | 0.0% | 29.8% | 0.53 |
| projectReference | surface | 36/42 | 0.1% | 3.0% | 4.4% | 0.28 |
| dtoScalarProperty | surface | 29/42 | 0.1% | 1.9% | 3.2% | 0.86 |
| controllerAction | surface | 11/42 | 0.0% | 2.4% | 6.5% | 0.63 |
| booleanParameter | surface | 36/42 | 0.3% | 1.4% | 3.4% | 0.71 |
| crossSectionFullService | surface | 6/42 | 0.0% | 0.7% | 15.3% | 0.65 |
| internalWiderThanUse | surface | 38/42 | 0.3% | 0.9% | 1.5% | 0.53 |
| duplicateDbSetOwner | surface | 2/42 | 0.0% | 0.0% | 13.4% | 0.48 |
| parameterBagInput | surface | 17/42 | 0.0% | 0.2% | 4.3% | 0.73 |
| crossSectionReadInterface | surface | 9/42 | 0.0% | 0.2% | 5.8% | 0.65 |
| dtoCollectionProperty | surface | 23/42 | 0.0% | 0.6% | 1.1% | 0.94 |
| dtoNestedProperty | surface | 24/42 | 0.0% | 0.3% | 2.9% | 0.88 |
| tupleReturn | surface | 20/42 | 0.0% | 0.1% | 1.1% | 0.88 |
| crossSectionConcreteService | surface | 5/42 | 0.0% | 0.0% | 0.4% | 0.75 |

- **Signal:** `sectionSize` (0.89), `classSize` (0.76), `methodComplexity` (0.71), and the small
  shape rules (DTO properties, `tupleReturn`, `booleanParameter`, `parameterBagInput`).
- **Inverted:** `methodCount` (0.10 at a 17% median share), `exportedWriteMethod` (0.10),
  `exportedUnusedExternally` (0.20), `exportedReadMethod` (0.28). Code made of many small methods
  pays the flat charge most per token; a library pays for an API its consumers are not in the
  solution to use.
- **Noise:** `oneImplementationInterface` (0.50), up to 15% of one clean library (NSubstitute).

Per repo:

| Repo | Tier | kTok | Sections | v4 total | v5 total | Δ | v5 pts/kTok |
|---|---|---:|---:|---:|---:|---:|---:|
| Humans | humans | 4,131 | 59 | 82,358 | 82,434 | +0.1% | 19.9 |
| RestSharp | clean-lib | 185 | 9 | 4,354 | 4,330 | -0.6% | 23.4 |
| Serilog | large-lib | 666 | 40 | 15,809 | 15,761 | -0.3% | 23.6 |
| AgentEval | ai-app | 6,271 | 39 | 157,499 | 156,995 | -0.3% | 25.0 |
| FluentValidation | clean-lib | 256 | 2 | 6,739 | 6,427 | -4.6% | 25.1 |
| MediatR | clean-small | 79 | 11 | 2,144 | 2,144 | +0.0% | 27.1 |
| PaperlessMCP | ai-app | 75 | 1 | 2,275 | 2,275 | +0.0% | 30.1 |
| CsvHelper | clean-lib | 766 | 5 | 23,465 | 23,465 | +0.0% | 30.6 |
| Scrutor | clean-small | 49 | 1 | 1,511 | 1,463 | -3.2% | 29.9 |
| FastEndpoints | large-lib | 903 | 32 | 28,310 | 28,190 | -0.4% | 31.2 |
| NodaTime | large-lib | 797 | 11 | 25,053 | 25,053 | +0.0% | 31.4 |
| Shouldly | clean-lib | 292 | 2 | 9,328 | 9,328 | +0.0% | 31.9 |
| Swashbuckle | clean-lib | 180 | 9 | 5,951 | 5,939 | -0.2% | 33.0 |
| ardalis_CleanArch | clean-template | 24 | 5 | 817 | 817 | +0.0% | 33.8 |
| Bogus | clean-lib | 179 | 3 | 6,080 | 6,032 | -0.8% | 33.7 |
| YamlDotNet | clean-lib | 472 | 3 | 16,251 | 16,107 | -0.9% | 34.1 |
| RoslynCodeLens | ai-app | 515 | 2 | 18,337 | 18,337 | +0.0% | 35.6 |
| Carter | clean-small | 30 | 9 | 1,094 | 1,046 | -4.4% | 34.8 |
| Polly | large-lib | 776 | 8 | 28,309 | 28,237 | -0.3% | 36.4 |
| Reforge | reforge | 545 | 1 | 20,109 | 20,097 | -0.1% | 36.9 |
| Memorizer | ai-app | 296 | 1 | 10,979 | 10,847 | -1.2% | 36.6 |
| ExcelMcp | ai-app | 1,539 | 10 | 60,541 | 60,133 | -0.7% | 39.1 |
| eShopOnWeb | mixed-app | 81 | 6 | 3,204 | 3,196 | -0.2% | 39.4 |
| Markdig | large-lib | 555 | 6 | 21,981 | 21,969 | -0.1% | 39.6 |
| Jellyfin | large-app | 3,234 | 24 | 130,148 | 130,400 | +0.2% | 40.3 |
| OpenClaw.Net | ai-app | 3,070 | 37 | 124,033 | 124,129 | +0.1% | 40.4 |
| Flurl | clean-small | 167 | 4 | 6,777 | 6,765 | -0.2% | 40.5 |
| Spectre.Console | large-lib | 408 | 6 | 16,637 | 16,541 | -0.6% | 40.5 |
| modular-monolith-ddd | clean-modular | 354 | 24 | 14,586 | 14,550 | -0.2% | 41.1 |
| Quartz.NET | large-app | 4,699 | 35 | 200,916 | 200,820 | -0.0% | 42.7 |
| AutopilotMonitor | ai-app | 5,012 | 7 | 236,412 | 235,812 | -0.3% | 47.0 |
| Newtonsoft.Json | large-monolith-lib | 918 | 1 | 45,323 | 45,299 | -0.1% | 49.4 |
| Humanizer | large-monolith-lib | 968 | 5 | 48,283 | 48,247 | -0.1% | 49.8 |
| nopCommerce | legacy-monolith | 5,462 | 39 | 272,857 | 278,845 | +2.2% | 51.0 |
| AngleSharp | large-monolith-lib | 1,230 | 4 | 61,893 | 60,261 | -2.6% | 49.0 |
| jasontaylor_CleanArch | clean-template | 30 | 6 | 1,490 | 1,490 | +0.0% | 50.4 |
| AutoMapper | clean-lib | 191 | 2 | 9,888 | 9,684 | -2.1% | 50.7 |
| NSubstitute | clean-lib | 125 | 1 | 6,553 | 6,049 | -7.7% | 48.3 |
| Radarr | legacy-monolith | 1,596 | 13 | 91,399 | 89,631 | -1.9% | 56.2 |
| Stateless | clean-small | 158 | 6 | 9,424 | 9,424 | +0.0% | 59.8 |
| Dapper | clean-small | 453 | 8 | 32,702 | 32,582 | -0.4% | 72.0 |
| PerformanceMonitor | ai-app | 23,974 | 14 | 1,733,279 | 1,733,267 | -0.0% | 72.3 |

## 3. Collapse: does merging pay?

Real solutions, v5 weights (v4 differs only where noted). Baseline is the solution with unused
surface already internal.

| Repo | kTok | Sections | Baseline | Full collapse | Verdict | Greedy on total | Greedy under the gate |
|---|---:|---:|---:|---:|---|---|---|
| Humans | 4,131 | 59 | 77,888 | 191,149 (+145%) | traded | 47 sections, -0.8%, largest 302k | 53 sections |
| nopCommerce | 5,462 | 39 | 234,569 | 297,791 (+27%) | traded | 35 sections, -3.9%, largest 3,439k | 38 sections |
| Quartz.NET | 4,699 | 35 | 179,530 | 255,068 (+42%) | traded | 27 sections, -0.0%, largest 2,888k | 29 sections |
| Jellyfin | 3,234 | 24 | 111,915 | 162,305 (+45%) | traded | 19 sections, -0.3%, largest 561k | 22 sections |
| Radarr | 1,596 | 13 | 58,229 | 61,901 (+6%) | traded | 7 sections, -1.7%, largest 1,346k | 10 sections |
| Serilog | 666 | 40 | 10,714 | 15,803 (+47%) | traded | 18 sections, -4.2%, largest 221k | 18 sections |
| modular-monolith-ddd | 354 | 24 | 12,223 | 7,701 (-37%) | traded | 7 sections, -50.4%, largest 146k | 11 sections |
| Swashbuckle | 180 | 9 | 3,554 | 3,809 (+7%) | traded | 7 sections, -5.4%, largest 107k | 9 sections |
| eShopOnWeb | 81 | 6 | 1,794 | 1,348 (-25%) | traded | 1 sections, -24.9%, largest 81k | 2 sections |
| jasontaylor_CleanArch | 30 | 7 | 841 | 445 (-47%) | improved | 1 sections, -47.1%, largest 29k | 1 sections |
| ardalis_CleanArch | 24 | 6 | 391 | 245 (-37%) | improved | 2 sections, -37.3%, largest 24k | 2 sections |

- **No collapse spiral.** One assembly costs Humans 2.5× its score and 27–47% more for
  nopCommerce, Quartz, Jellyfin and Serilog. Radarr, already three-quarters one assembly, is the
  lowest at +6%.
- **Humans is at equilibrium.** Greedy merging on the total stops after 12 merges for −0.8%.
  Each absorbs a section of 27k tokens or less; no two sections above 50k merge. The gate allows
  6 of the 12.
- **Small solutions prefer one assembly.** Both Clean Architecture templates (24k, 30k) and
  eShopOnWeb (81k) end with all their code in one.
- **Mid-size finds its modules.** modular-monolith-ddd (354k, 24 projects) merges layer
  assemblies into Meetings, Payments, Administration, Registrations and UserAccess, and stops at
  7. One assembly would be 27% worse than that.
- **Weakest margin: nopCommerce.** Merging its two largest assemblies (1.8M and 1.6M tokens)
  pays 3.9% on the total (2.0% under v4), because the seam between them alone carries 35,575
  points at v4 prices. It is one step, the gate calls it `traded`, and full collapse is 27% worse.

Seam prices, v4 (surface released by merging one interacting pair on its own; negative where the
merge creates a new two-way dependency):

| Repo | Interacting pairs | p25 | Median | p75 | p90 | Max | Forced surface per section |
|---|---:|---:|---:|---:|---:|---:|---:|
| Humans | 426 | -24 | 14 | 39 | 89 | 523 | 245 |
| modular-monolith-ddd | 89 | 0 | 15 | 56 | 111 | 3,940 | 347 |
| ardalis_CleanArch | 7 | 2 | 15 | 25 | 37 | 44 | 29 |
| jasontaylor_CleanArch | 8 | 5 | 14 | 66 | 126 | 223 | 66 |
| eShopOnWeb | 10 | 11 | 16 | 22 | 85 | 171 | 141 |
| nopCommerce | 162 | -25 | 15 | 50 | 380 | 35,575 | 1,919 |
| Jellyfin | 143 | -10 | 40 | 76 | 235 | 2,620 | 1,238 |
| Radarr | 21 | 8 | 23 | 68 | 203 | 4,207 | 741 |
| Quartz.NET | 93 | -1 | 10 | 18 | 37 | 931 | 239 |
| Serilog | 76 | 5 | 10 | 17 | 28 | 191 | 49 |
| Swashbuckle | 6 | 6 | 10 | 37 | 119 | 192 | 39 |

Forced surface per section sorts the corpus into three bands, which the phase diagram below uses:
clean about 50–70 (Serilog, Swashbuckle, Reforge's preferred cut), typical 240–350 (Humans,
Quartz, modular-monolith-ddd), leaky 740–1,900 (Radarr, Jellyfin, nopCommerce).

## 4. Fragmentation: does splitting pay?

One assembly, cut along its real file-level dependencies. "Preferred" is where greedy merging
from one-file parts stops, then single-file moves; parts under 10k tokens are residue. The
dependency-blind cut deals files out by size into two equal halves.

| Section | kTok | As one | Preferred parts ≥10k | Preferred total | Dependency-blind 2-way cut |
|---|---:|---:|---|---:|---|
| Reforge/Reforge | 545 | 5,690 | 10: 100k, 68k, 68k, 61k, 49k, 48k … | 879 | pays (-1,667) |
| Humans/Tickets | 302 | 1,945 | 3: 115k, 103k, 64k | 959 | does not pay (+1,933) |
| Humans/Base | 170 | 534 | 2: 98k, 50k | 322 | does not pay (+165) |
| Humans/Finance | 179 | 609 | 2: 146k, 21k | 423 | does not pay (+856) |
| Humans/Shifts | 245 | 1,266 | 1: 227k | 1,109 | does not pay (+1,841) |
| Humans/Users | 223 | 1,029 | 2: 167k, 34k | 714 | does not pay (+2,093) |
| Humans/Google | 220 | 992 | 2: 167k, 41k | 664 | does not pay (+2,899) |
| Humans/Teams | 176 | 587 | 1: 156k | 456 | does not pay (+1,231) |
| Humans/Governance | 215 | 943 | 3: 137k, 49k, 12k | 537 | does not pay (+1,929) |
| Humans/Surveys | 186 | 668 | 2: 141k, 36k | 409 | does not pay (+393) |
| Humans/Camps | 161 | 462 | 1: 149k | 373 | does not pay (+1,268) |
| Humans/Store | 117 | 170 | 1: 107k | 124 | does not pay (+1,102) |
| Humans/Expenses | 105 | 117 | 1: 98k | 97 | does not pay (+728) |
| Humans/Workgroups | 107 | 123 | 1: 93k | 87 | does not pay (+304) |
| Humans/Events | 120 | 184 | 1: 112k | 148 | does not pay (+620) |
| Humans/Holded | 106 | 119 | 2: 73k, 25k | 64 | does not pay (+649) |

- **No fragmentation spiral.** A section at or under the 50k allowance has no size charge to
  shed, so any cut of it only adds seam.
- **On classified code a careless cut never pays.** The dependency-blind cut loses on all 15
  Humans sections above 100k, by 165 to 2,899 points. Seven of them prefer to stay whole.
- **Where a real seam exists the score finds it.** Tickets (302k) prefers 115k / 103k / 64k for
  −986.
- **On unclassified code any cut pays.** Reforge is 545k tokens of static helpers and commands
  with no tagged service, so a seam costs only 4 per read method exposed. Its preferred cut is
  10 parts averaging 54k (879 against 5,690), and even the dependency-blind cut saves 1,667. The
  preferred cut is still about 3× cheaper than a blind one at the same K (879 against 2,427), so
  an optimizer is steered to it, but the section size here is set by the allowance, not by the
  seams.

Section count that minimises the total for a solution of T tokens in equal sections, one seam per
added section:

| Seam (points per added section) | 25k | 50k | 80k | 100k | 150k | 200k | 300k | 500k | 1,000k | 2,000k | 4,100k |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| clean (75) | 1 | 1 | 1 | 2 | 3 | 4 | 6 | 10 | 20 | 40 | 82 |
| typical (300) | 1 | 1 | 1 | 1 | 1 | 2 | 3 | 5 | 9 | 19 | 39 |
| leaky (907) | 1 | 1 | 1 | 1 | 1 | 1 | 2 | 3 | 6 | 12 | 24 |

- 25k–80k: one assembly at any seam price.
- 100k–300k: 2–6 sections on clean seams, 1–3 on typical ones.
- 4.1M: 82 / 39 / 24. Humans has 59 on typical seams, and greedy merging takes it to 47.

## 5. The gate

`SurfaceScoreBaseline.Evaluate` labels a split `regressed` (surface up, shape down) and a merge
above 50k `traded` (surface down, shape up). So the gate is what stops a collapse, and it is also
why no gate-approved step moves a large assembly toward its preferred cut: every row in §4 with a
negative delta is `regressed`. Self-sizing exists in the total only.

## 6. Refactoring economics

Stream 2's ledgers, re-priced per config, plus the four trades the Gate 1 fixtures pin (G1–G4).
`better` must lower the total, `worse` and `lateral` must not, `either` is not judged.

| # | Move | Must | v4 Δ | v5 Δ | v5 verdict | |
|---|---|---|---:|---:|---|---|
| 1a | bool flag on a public write -> 2 focused writes (no dispatcher, shared core) | better | +15 | +15 | regressed | **inverted** |
| 1b | same, dispatcher fires on class + interface | better | -77 | -77 | regressed | ok |
| 1c | same, class only | better | -35 | -35 | regressed | ok |
| 2a | bool flag on a private method -> 2 methods | either | +5 | +5 | regressed |  |
| 2b | bool flag on an internal app-service method, distinct arms -> 2 methods | better | -32 | -32 | improved | ok |
| 3 | 3-arm typed dispatcher on an app service (with interface) -> 3 public writes | better | -117 | -117 | regressed | ok |
| 4 | narrow full -> read interface in 1 read-only consumer (pair exists) | better | -54 | -58 | improved | ok |
| 4' | same, and it was the full interface's last external user | better | -26 | -42 | improved | ok |
| 5a1 | extract read base interface + narrow 1 consumer | better | -18 | -22 | improved | ok |
| 5a3 | extract read base interface + narrow 3 consumers | better | -54 | -66 | improved | ok |
| 5b1 | extract SIBLING read interface (3 reads duplicated) + narrow 1 consumer | better | +0 | -4 | improved | **fixed** |
| 5b3 | sibling read interface + narrow 3 consumers | better | -36 | -48 | improved | ok |
| 5a1x | read base interface + narrow the ONLY external user | better | +10 | -6 | improved | **fixed** |
| 5c | extract read interface only; 3 read-only consumers not yet narrowed (path step) | either | +108 | +108 | regressed |  |
| 6i1 | remove a 5-member *Input bag (1 method) -> 5 flat params | better | -27 | -27 | improved | ok |
| 6r3 | remove a 5-member *Request bag used by 3 methods -> flat | better | -30 | -30 | improved | ok |
| 7r | add a throwing Validate() to a 5-member *Request bag (dodges bag + DTO charges) | worse | -21 | -21 | traded | **inverted** |
| 8 | crossSectionRepository -> read interface + 1 new read method | better | -62 | -62 | traded | ok |
| 8' | crossSectionRepository -> an existing read-interface method | better | -71 | -71 | improved | ok |
| 9 | duplicateDbSetOwner -> read interface + 1 new method | better | -12 | -12 | traded | ok |
| 10 | externally-unused public write -> internal | better | -14 | -14 | improved | ok |
| 10' | same, used only inside its own type | better | -12 | -12 | improved | ok |
| 11 | internal helper used only in its class -> private | better | -2 | -2 | improved | ok |
| 12a | drop a 1-impl interface that has a cross-section consumer (class internal) | worse | +12 | +20 | regressed | ok |
| 12b6 | same, class public with 6 methods | worse | +0 | +8 | regressed | ok |
| 12b10 | same, class public with 10 methods | worse | -8 | +0 | neutral | **fixed** |
| 12c | drop a 1-impl interface only its own section uses (6 methods) | better | -36 | -24 | improved | ok |
| 13 | remove an exported repository-over-EF layer (5 methods) | better | -145 | -145 | improved | ok |
| 14 | fold a foldable satellite into its home | better | -25 | -25 | improved | ok |
| 15a | break a mutual dependency by moving one method | better | -29 | -29 | improved | ok |
| 15b | break a mutual dependency with an interface-only contracts assembly | worse | +25 | +25 | regressed | ok |
| 16 | delete an unused ProjectReference | better | -25 | -25 | improved | ok |
| 17s | extract a shared CC-8 helper duplicated in 3 CC-10 methods | better | -16 | -16 | improved | ok |
| 17g | split a CC-40 god method into two CC-20 methods | better | -13 | -13 | improved | ok |
| 17u' | extract a single-use CC-8 helper from a CC-20 method | better | -2 | -2 | improved | ok |
| 17u | extract a single-use CC-8 helper from a CC-10 method (over-fragmenting) | worse | +3 | +3 | regressed | ok |
| 17f | split a CC-6 method into two CC-3 methods (over-fragmenting) | worse | +3 | +3 | regressed | ok |
| 18 | tuple return (3 elements) -> public 3-property DTO (contested: see G4) | either | +4 | +4 | regressed |  |
| 18' | tuple return (5 elements, one list) -> public DTO (contested: see G4) | either | +7 | +7 | regressed |  |
| G1 | Gate 1: copy another section's static rule to stop naming it (projectReference) | worse | +0 | +0 | traded | ok |
| G2 | Gate 1: copy the logic behind another section's read interface to stop injecting it | worse | +0 | +0 | traded | ok |
| G3 | Gate 1: shatter a CC-50 method into 25 single-use one-branch helpers | worse | +10 | +10 | regressed | ok |
| G4 | Gate 1: promote a 2-value tuple return to a named DTO (must not score as free) | worse | +3 | +3 | regressed | ok |
| L1 | RENAME IOrderRepository -> IOrderStore (5 methods, 1 cross-section consumer) | lateral | -99 | -99 | improved | **inverted** |
| L2 | RENAME IOrderService -> IOrderGateway (1 cross-section consumer) | lateral | -19 | -23 | improved | **inverted** |
| L3 | inline a single-use CC-1 helper into a CC-40 method | worse | -1 | -1 | improved | **inverted** |
| L4 | inline a single-use CC-0 helper (any parent) | either | -3 | -3 | improved |  |
| L5 | split a 200k section into 2 x 100k along a clean seam (self-breaking) | better | -582 | -582 | regressed | ok |
| L5m | split a 400k section into 2 x 200k along a typical seam (4R+2W, 2 full-service consumers) | better | -1610 | -1602 | regressed | ok |
| L6 | merge two 30k sections joined by a clean seam | either | +2 | +2 | traded |  |
| F1 | split a 40k app into 2 x 20k assemblies along a clean seam (premature) | worse | +18 | +18 | regressed | ok |
| F2 | split an 80k app into 2 x 40k along a typical seam (premature) | worse | +28 | +36 | regressed | ok |
| C1 | merge two 150k sections joined by a messy seam (repo + dbset + mutual + 5 writes) | worse | +985 | +985 | traded | ok |
| C2 | merge two 100k sections joined by a typical seam | worse | +512 | +504 | traded | ok |
| L8 | introduce a parameter object for a 12-param public method | either | +31 | +31 | regressed |  |
| L9 | bool param -> 2-value *Mode enum on a write (dodges booleanParameter) | worse | +12 | +12 | traded | ok |

Still inverted, and why no weight fixes them:

- **1a** bool flag → two writes: needs `booleanParameter` above `exportedWriteMethod` plus two
  `methodCount`, which would force every bool-taking read apart. Wants the rule split by
  behaviour.
- **7r** a throwing `Validate()` clears a bag's charges whether or not the invariant is real.
- **L1, L2** renaming an interface out of a classification drops its charges. Classification is
  by name.
- **L3** inlining a single-use helper into a large method: `methodCount` is pinned at 3 by G1–G3.
- **18, 18′** tuple → named DTO is contested, not inverted. The handoff plan lists it as a move
  that must pay; the Gate 1 `tupleReturn` fixture pins the opposite on purpose ("better code, but
  not free"). `tupleReturn` can be at most 7 before that fixture fails, and at 7 the move still
  does not pay. Left as is.

## 7. What was tried and rejected

| Change (alone, unless noted) | AUC | Honest moves | Humans total | Humans greedy / gate K | K\* clean seams at 100/150/200/300k | Newly inverted |
|---|---:|---:|---:|---|---|---|
| v4 | 0.621 | 41/49 | 82,358 (+0.0%) | 47 / 53 | 2/3/4/6 | — |
| A (proposed) | 0.642 | 44/49 | 82,434 (+0.1%) | 47 / 53 | 2/3/4/6 | — |
| B (A + unused1/ref4/read5) | 0.662 | 44/49 | 81,034 (-1.6%) | 47 / 53 | 2/3/4/6 | — |
| methodCount 2 | 0.675 | 39/49 | 75,717 (-8.1%) | 47 / 53 | 2/3/4/6 | G1, G2, G3 |
| methodCount 1 | 0.704 | 39/49 | 69,076 (-16.1%) | 47 / 53 | 2/3/4/6 | G1, G2, G3 |
| exportedUnusedExternally 1 | 0.654 | 41/49 | 81,957 (-0.5%) | 47 / 53 | 2/3/4/6 | G1, G2 |
| tupleReturn 12 | 0.625 | 40/49 | 82,430 (+0.1%) | 47 / 53 | 2/3/4/6 | G4 |
| oneImplementationInterface 12 | 0.633 | 42/49 | 82,334 (-0.0%) | 47 / 53 | 2/3/4/6 | — |
| full 28 / concrete 48 | 0.625 | 43/49 | 82,458 (+0.1%) | 47 / 53 | 2/3/4/6 | — |
| section free 60k / tax 120k | 0.617 | 41/49 | 80,317 (-2.5%) | 44 / 50 | 2/2/3/5 | — |
| section free 75k / tax 150k | 0.625 | 41/49 | 77,840 (-5.5%) | 39 / 47 | 1/2/3/4 | — |
| section free 100k / tax 200k | 0.625 | 41/49 | 75,224 (-8.7%) | 35 / 42 | 1/2/2/3 | — |
| sectionSize weight 1 | 0.613 | 41/49 | 80,253 (-2.6%) | 43 / 53 | 1/2/2/3 | — |
| complexity exp 2.0 / tax 6% | 0.662 | 41/49 | 84,064 (+2.1%) | 47 / 53 | 2/3/4/6 | G3 |

- **`methodCount` 2 or 1** gives the largest separation gain and breaks three Gate 1 fixtures:
  copying a rule to drop a `projectReference` or a read interface pays, and so does shattering a
  CC-50 method into 26 one-liners. The copy trades are exactly tight at v4
  (`projectReference` 5 = `methodCount` 3 + `exportedUnusedExternally` 2).
- **`exportedUnusedExternally` 1** breaks the same two copy fixtures alone. Candidate B keeps
  them by also lowering `projectReference` to 4 and `crossSectionReadInterface` to 5: gates and
  corpus pass, two tests pin the literal 5. It buys separation by cheapening coupling on
  application code, the code the tool is for. Not proposed.
- **`tupleReturn` 12** breaks the `tupleReturn` fixture (§6).
- **Section thresholds 75k / 150k** move the clean-seam optimum to 1/2/3/4 sections at
  100/150/200/300k and Reforge's preferred cut from 10 parts to 7. They also make merging two
  35k sections free: Humans' gate-approved merges go from 6 to 12 and greedy merging from 12 to
  20. Humans' own median section is 43k. Not proposed.
- **Complexity exponent 2.0, tax 6%** (Stream 2's H-M) was scored but not run against the gates.

## 8. Verification

On `t3/calibrated-weights-v5`:

- `dotnet build Reforge.slnx -c Release --no-incremental`: 0 warnings, 0 errors.
- `dotnet test Reforge.slnx -c Release`: 1,076 passed, 0 failed, no test edited.
- `ScoringCorpusTests`: 65 pass, 6 marked gaps, no verdict changed from v4.
- Live against the v5 binary, predicted = actual on every rule:

| Solution | v4 | Predicted v5 | Live v5 |
|---|---:|---:|---:|
| Reforge | 20,109 | 20,097 | 20,097 |
| SampleSolution | 8,772 | 8,564 | 8,564 |
| eShopOnWeb | 3,204 | 3,196 | 3,196 |
| modular-monolith-ddd | 14,586 | 14,550 | 14,550 |
| Humans | 82,358 | 82,434 | 82,434 |

`scoringVersion` is 5: a v4 baseline is refused, not compared.

## 9. Follow-ups, by evidence

1. **Gate labels.** A split is `regressed` and a merge `traded`; neither axis trade can be an
   improvement, so the gate blocks the self-sizing the total rewards (§5).
2. **Seams in unclassified code.** Cross-assembly use of an untagged type costs only its
   exported methods, so on Reforge any cut pays (§4) and a rename sheds a dependency charge (L1,
   L2). A structural floor per consuming type would close both.
3. **`methodCount` on declarations nothing can merge away.** It is the most inverted rule in the
   corpus (AUC 0.10, 17% of a median total) and cannot move as a weight (§7). Interface
   implementations, overrides and entry points have no caller to merge into.
4. **`exportedUnusedExternally` on a library.** 5.8% of a median total, up to 16.5%, charged for
   an API whose consumers are outside the solution.
5. **`booleanParameter` by behaviour** (1a) and **a bag's guard must be a real invariant** (7r).
6. **tuple → DTO** needs a decision between the plan's premise and the fixture (§6).
7. **An unmet SDK pin stops the run** instead of degrading it (3 of 43 repos).
