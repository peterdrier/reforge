# Reforge

Reforge measures technical debt in a C# solution. It opens the solution with Roslyn, scores each assembly on how much public surface, coupling and implementation complexity it carries, and reports the result as a number you can compare between two commits or chart over a repo's history. It also answers semantic questions about the code (references, callers, implementations) for AI coding assistants.

## Install

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```bash
dotnet tool install --global Reforge     # upgrade: dotnet tool update --global Reforge
```

Make sure `~/.dotnet/tools` (Linux/macOS) or `%USERPROFILE%\.dotnet\tools` (Windows) is on your `PATH`. Every command takes `--solution <path>`; without it, Reforge searches upward from the current directory for a `.slnx` or `.sln`.

## Score a PR

Score the PR's base, then score its head against that result with `--baseline`:

```bash
git worktree add ../base "$(git merge-base origin/main HEAD)"
dotnet restore ../base/MyApp.slnx
reforge surface-score --solution ../base/MyApp.slnx --format json > base.json
reforge surface-score --solution MyApp.slnx --baseline base.json
```

```
surface-score: surface=1283 implementationShape=11875 total=13158 tests=0 (not in total) types=154 groups=1 config=(defaults)
corpus: loc=18328 files=83 classes=147 interfaces=1 methods=598 cognitive avg=7.79 p95=32 max=156 (MethodBehaviourAnalyzer.AnalyzeAsync) maxClassLoc=1795 (SurfaceScoreEngine)
...
vs baseline (base.json): verdict=regressed improvement=False surface 1282->1283 (+1) implementationShape 11846->11875 (+29)
```

- Lower is better. The two axes are compared separately, never netted against each other.
- The verdict is one of `improved`, `neutral`, `regressed` or `traded`. `traded` means surface went down while implementation shape went up; it is listed under "Suspicious improvements", not counted as progress.
- Score both trees with the same Reforge build, so the delta reflects the code and not a rule change.
- After the totals, the report lists each section's points by rule and its top offenders with file and line (`--top <n>`, `--all`).
- `--format markdown` renders the report as Markdown; `--format json` is the input for `--baseline` and for tooling.

This repo scores its own PRs this way: see [`.github/workflows/self-score.yml`](.github/workflows/self-score.yml) and [`scripts/self-score-report.py`](scripts/self-score-report.py), which posts the delta as a PR comment.

## Track history

`snapshot --by-assembly` writes one CSV row per section plus a `(solution)` rollup, stamped with the commit SHA and date. `--append` adds the rows to a history file.

```bash
reforge snapshot --by-assembly --append history.csv
```

Run it once per commit to build a time series. For example, the last commit of each day since the repo started:

```bash
day=$(git log --reverse --format=%cs | head -1)
while [ "$day" \< "$(date +%F)" ]; do
  sha=$(git rev-list -1 --first-parent --before="$day 23:59:59" main)
  git checkout -q "$sha" && dotnet restore -v q MyApp.slnx
  reforge snapshot --by-assembly --solution MyApp.slnx --append ../history.csv
  day=$(date -I -d "$day + 1 day")
done
```

A few of the 49 columns, from the repo's test solution:

```
commit_date,commit,section,loc_prod,cognitive_avg,exported_write_methods,tokens_prod,score_surface,score_implementation,score_total
2026-11-13T03:00:09+01:00,181d4fb5...,Gate,1284,2.10,16,22885,692,951,1643
2026-11-13T03:00:09+01:00,181d4fb5...,Services,1223,1.85,27,20822,1216,1018,2234
2026-11-13T03:00:09+01:00,181d4fb5...,(solution),4585,1.17,85,76909,4565,2487,7052
```

- Columns cover size (LOC, files, classes, methods), complexity (cognitive and cyclomatic), exported vs internal surface split by read/write, tokens, the score, and tests and coverage.
- `--no-score` leaves the score columns empty and roughly halves the run time.
- `--coverage <file>` attributes a Cobertura or dotCover DetailedXML report to each section.
- `--format json` prints the rows as JSON, each with its top files by reach (`--top-files <n>`).
- `--append` refuses a file whose header does not match the current schema. The `reforge_version` and `config_hash` columns tell rows scored under different rules apart.

Without `--by-assembly`, `snapshot` writes a single solution-wide row.

## What the score measures

A **section** is an assembly. Every non-test project is one; `X.Contracts` folds into `X`. Nothing needs configuring.

The score has two axes, reported per section and summed into `total`:

- **Surface**: what the assembly exports, meaning declarations that are `public` all the way out. Exported methods are charged by behaviour (writes cost more than reads), with an extra charge when no other production assembly uses them. Public DTO, interface and parameter shapes are charged too.
- **Coupling** (on the surface axis): cross-section use of repositories and services, project references a section's code actually uses, and project references it never uses.
- **Implementation shape**: size and complexity, whatever the visibility. Each method pays a flat charge plus its cognitive complexity, taxed above a threshold. Sections and classes pay for size measured in tokens. Flag and mode parameters that switch a method's behaviour are charged.

Alongside the score, each section reports size metrics, an exported/internal census, a test value (`testTotal`, never part of `total`) and, with `--coverage`, coverage. None of these feed the main score.

Useful `surface-score` options:

- `--explain` adds a one-line description of every rule that fired.
- `--group <section>` and `--list-groups` narrow the report or list sections.
- `--count-tokens` uses Anthropic's `count_tokens` API (`ANTHROPIC_API_KEY`) for exact token counts; otherwise tokens are estimated. Counts are cached (`--token-cache`).
- `reforge.surface-score.json`, found upward from the solution or passed with `--config`, can override rule weights (0 disables a rule) and classifications. It is optional.
- A solution that does not compile cleanly is not scored: Reforge exits with code 2. `--allow-degraded` scores it anyway and marks the result degraded.

`reforge section-shape` renders the same sections as an architecture report (interfaces, DTO anchors, cross-section use).

## Semantic queries

Roslyn-backed lookups that find what grep misses (interface dispatch, `nameof()`, attribute arguments). Symbols can be a simple name, a qualified name, or `Type.Member`; an ambiguous name lists its candidates.

| Command | Purpose |
|---------|---------|
| `references <symbol>` | All references to a symbol |
| `callers <method>` | Direct callers |
| `call-chain <method>` | Transitive callers |
| `implementations <interface>` | Types implementing an interface or abstract class |
| `inheritors <type>` | Types deriving from a type |
| `members <type>` | Members with types, visibility and modifiers |
| `dependencies <class>` | Types a class depends on |
| `injected <type>` | Classes that inject a type via constructor |
| `usages <type>` | Where a type is used, by kind |
| `parameters --name X --type Y` | Parameters matching name and/or type |
| `audit-surface <type>` | Per-method caller counts and body shape |
| `audit-downstream <class>` | Per-method outbound calls, DbSet reads/writes and IO |
| `misplaced` | Methods working mostly on another section's data |
| `cycles` | Circular file dependencies |
| `health` | Types ranked by refactoring risk |

Also available: `dbset-usage`, `ownership-violations`, `service-map`, `audit-auth`, `audit-cache`, `audit-immutable`, `audit-ef`. Run `reforge --help` for the full list.

Global options: `--format compact|json|markdown`, `--limit <n>`.

For repeated queries, `reforge serve` keeps the workspace loaded and later commands relay to it (about 200 ms instead of seconds). `reforge stop` shuts it down; it also stops after 5 idle minutes (`--idle-timeout`).

`reforge install` registers Reforge as a Claude Code skill; `reforge skill` prints the usage guide.

## Development

```bash
git clone https://github.com/peterdrier/reforge.git && cd reforge
dotnet build Reforge.slnx
dotnet test
dotnet run --project src/Reforge -- surface-score --solution test/SampleSolution/SampleSolution.slnx
```

To install a local build: `dotnet pack src/Reforge -o src/Reforge/nupkg && dotnet tool install --global --add-source src/Reforge/nupkg Reforge`.

## License

[GNU Affero General Public License v3.0](LICENSE)
