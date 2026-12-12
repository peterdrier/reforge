# Reforge

Reforge measures technical debt in a C# solution. It opens the solution with Roslyn and scores each assembly on three things: how much it makes public, how tightly it is tied to other code, and how big and complex its insides are. The result is a number. You can compare it between two commits or chart it over a repo's history. Reforge also answers questions about the code (references, callers, implementations) for AI coding assistants.

## Install

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```bash
dotnet tool install --global Reforge     # upgrade: dotnet tool update --global Reforge
```

Make sure `~/.dotnet/tools` (Linux/macOS) or `%USERPROFILE%\.dotnet\tools` (Windows) is on your `PATH`. Every command takes `--solution <path>`. If you leave it out, Reforge looks in the current directory, then in each parent, for a `.slnx` or `.sln`.

## Score a PR

Score the PR's base first. Then score its head and pass in the base result with `--baseline`:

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

- Lower is better. A change usually counts as `improved` when one axis falls and neither rises. The verdict also allows two bounded trades, identified by `tradeReason`.
- A `cleanSplit` can add boundary declarations costing at most a quarter of the shape removed. A `couplingFix` can add method count and complexity costing at most a quarter of the dependency points removed. Section or class growth cannot qualify as the added code in a coupling fix.
- Other surface reductions that increase implementation shape are `traded` and appear under "Suspicious improvements". Equal scores are `neutral`. Other increases are `regressed`.
- Score both trees with the same build and effective settings. Use a full solution JSON baseline, without `--group`. An incompatible scoring version, configuration fingerprint, library mode or scope yields a diagnostic, no comparison and exit 1. The current score is still available. Rescore older baselines for scoring version 7.
- After the totals, the report lists each section's points by rule, then its worst offenders with file and line (`--top <n>`, `--all`).
- `--format markdown` prints the report as Markdown. `--format json` is what `--baseline` and other tools read.

This repo scores its own PRs this way. See [`.github/workflows/self-score.yml`](.github/workflows/self-score.yml) and [`scripts/self-score-report.py`](scripts/self-score-report.py). The script posts the change in score as a PR comment.

## Track history

`snapshot --by-assembly` writes one CSV row per section, plus a `(solution)` row for the whole solution. Each row carries the commit SHA and date. `--append` adds the rows to a history file.

```bash
reforge snapshot --by-assembly --append history.csv
```

Each row also records the build it was taken from: `load_failures`, `projects_loaded` and `projects_total` (C# projects the solution file lists), `compile_errors`, `unresolved_refs` and `clean`. A tree that did not restore loses every type it cannot resolve, so its numbers look better than they are. `snapshot` therefore refuses an unclean build like `surface-score` does: exit 2, the causes on stderr, and no row. `--allow-degraded` writes the rows anyway with `clean=false`.

[`scripts/history.ps1`](scripts/history.ps1) builds a history: weekly for a year (`-Weeks`), then monthly back to the first commit (`-Since`). It works in a separate git worktree, restores and builds each sampled commit (`nuget`/`msbuild` for packages.config and non-SDK projects, `dotnet` otherwise), checks every exit code, and runs the snapshot only on a build that succeeded. A failed restore, build or refused snapshot goes to `<output>-skipped.csv` with the reason. Re-running skips commits it has already done.

```powershell
./scripts/history.ps1 -Repo C:\src\MyApp -Solution MyApp.sln -Output C:\history\myapp.csv
```

A few of the 54 columns, from the repo's test solution:

```
commit_date,commit,section,loc_prod,cognitive_avg,exported_write_methods,tokens_prod,score_surface,score_implementation,score_total
2026-11-13T03:00:09+01:00,181d4fb5...,Gate,1284,2.10,16,22885,692,951,1643
2026-11-13T03:00:09+01:00,181d4fb5...,Services,1223,1.85,27,20822,1216,1018,2234
2026-11-13T03:00:09+01:00,181d4fb5...,(solution),4585,1.17,85,76909,4565,2487,7052
```

- Columns cover size (LOC, files, classes, methods), complexity (cognitive and cyclomatic), exported and internal surface split into reads and writes, tokens, the score, and tests and coverage.
- `--no-score` leaves the score columns empty and cuts the run time roughly in half.
- `--coverage <file>` reads a Cobertura or dotCover DetailedXML report and splits its coverage by section.
- `--format json` prints the rows as JSON. Each row lists its top files by reach (`--top-files <n>`).
- `--append` will not write to a file whose header does not match the current schema. The `reforge_version` and `config_hash` columns show which rows were scored under different rules.

Without `--by-assembly`, `snapshot` writes one row for the whole solution.

`reforge history` does the same on any platform, without PowerShell:

```bash
reforge history --solution MyApp.slnx --output history.csv --jobs 4 --html trend.html
```

- `--jobs <n>` builds several commits at once, each in its own worktree.
- `--html <file>` writes a self-contained trend report.
- `--blame <base>..<head>` lists the commits that raised the score and writes no CSV. If commits are skipped, check `status`, `comparedBase` and `comparedHead` in JSON. Fewer than two scores (`inconclusive`) or a change of scoring settings (`policyChanged`) yields no overall delta and exit 2. Policy changes are listed separately. HTML score charts start at the latest uninterrupted run with the same version and configuration.

## What the score measures

A **section** is an assembly. Every non-test project is one, except a satellite: a project that only publishes interfaces another project implements counts as part of that project. There is nothing to set up.

The score has two axes. Each is reported per section, and the two add up to `total`:

- **Surface**: what the assembly exports. That means declarations that are `public` all the way out. Exported methods are charged by what they do (writes cost more than reads). They cost extra when no other production assembly uses them. Public DTO, interface and parameter shapes are charged too.
- **Coupling** (on the surface axis): use of repositories and services across sections, other sections a project's code names, project references it never uses, pairs of sections that name each other, and satellite projects that could be merged into their home.
- **Implementation shape**: size and complexity, public or not. Each method pays a flat charge plus its cognitive complexity, which is taxed above a threshold. Sections and classes pay for their size, measured in tokens. Flag and mode parameters that switch what a method does are charged too.

Next to the score, each section also reports size metrics, a count of what is exported and what is internal, a test value (`testTotal`, never part of `total`) and, with `--coverage`, coverage. None of these count toward the main score.

Handy `surface-score` options:

- `--explain` adds a one-line description of each rule that fired.
- `--group <section>` narrows the report. `--list-groups` lists the sections.
- `--count-tokens` gets exact token counts from Anthropic's `count_tokens` API (`ANTHROPIC_API_KEY`). Without it, tokens are estimated. Counts are cached (`--token-cache`).
- `--library` scores a package rather than an application: `exportedUnusedExternally` is not charged, since the consumers of a library's public API are outside the solution. `"libraryMode": true` in the config does the same. A baseline scored in the other mode is refused.
- `reforge.surface-score.json` is an optional config file. Reforge looks for it upward from the solution, or you can pass it with `--config`. It can change rule weights (0 turns a rule off) and classifications.
- A solution that does not load or compile cleanly is not scored. Reforge exits with code 2. `--allow-degraded` scores it anyway and marks the result as degraded. `snapshot`, `section-shape` and `health` apply the same rule; query commands such as `references` and `callers` still run on a partial load.

`reforge section-shape` shows the same sections as an architecture report (interfaces, DTO anchors, cross-section use).

## Commands

`reforge <command> --help` describes every option.

### Semantic queries

These lookups use Roslyn, so they find what grep misses (interface dispatch, `nameof()`, attribute arguments). A symbol can be a simple name, a qualified name, or `Type.Member`. If a name matches more than one symbol, Reforge lists the candidates.

When two projects declare the same fully qualified name, use a project path relative to the solution, e.g. `reforge members src/Beta/Beta.csproj::Common.Page`. A unique project stem such as `Beta::Common.Page` also works. This syntax works in transforms too.

When two referenced libraries declare the same name, use the assembly qualifier shown in the candidate list. In a solution targeting multiple frameworks, `reforge implementations System.IDisposable` searches across core libraries. Use `System.Runtime::System.IDisposable` to select that assembly.

Symbol resolution failures exit 1 and set MCP `isError`. JSON includes `status` of `notFound` with suggestions or `ambiguous` with source candidates. A resolved symbol with no results exits 0.

| Command | What it finds |
|---------|---------|
| `references <symbol>` | All references to a symbol |
| `callers <method>` | Direct callers |
| `call-chain <method>` | Callers, their callers, and so on up |
| `implementations <interface>` | Types that implement an interface or abstract class |
| `inheritors <type>` | Types that derive from a type |
| `members <type>` | Members with types, visibility and modifiers |
| `dependencies <class>` | Types a class depends on |
| `injected <type>` | Classes that take a type in their constructor |
| `usages <type>` | Where a type is used, by kind |
| `parameters --name X --type Y` | Parameters that match a name, a type, or both |

### Service ownership

| Command | What it finds |
|---------|---------|
| `dbset-usage <class>` | DbSets a service reaches through its DbContext |
| `ownership-violations --owner X --tables Y` | Services that access tables they don't own |
| `service-map` | Each service's DbSet accesses and injected interfaces |

### Code health

| Command | What it does |
|---------|---------|
| `health` | Ranks types by how risky they are to refactor |
| `snapshot` | One row of code-health metrics (see [Track history](#track-history)) |
| `cycles` | Files that depend on each other in a loop |
| `history` | Snapshots past commits into a CSV (see [Track history](#track-history)) |

### Audits and scoring

| Command | What it does |
|---------|---------|
| `surface-score` | Scores the solution (see [Score a PR](#score-a-pr)) |
| `section-shape` | Each section's architecture: interfaces, DTO anchors, cross-section use |
| `misplaced` | Methods that work mostly on another section's data |
| `audit-surface <type>` | For each method: caller count and body shape |
| `audit-downstream <class>` | For each method: the calls it makes, DbSet reads/writes and IO |
| `audit-auth` | Controller actions missing security attributes |
| `audit-cache` | `SaveChangesAsync` calls without a cache eviction |
| `audit-immutable --types X` | Mutations of append-only entities |
| `audit-ef` | EF Core LINQ patterns that fail at runtime |

### Mechanical transforms

Each transform prints a diff and writes nothing. With `--apply` it writes the files, but only if the edited solution compiles with no error the original lacked. A write that fails part-way is rolled back.

An incomplete project load allows a preview with a warning and blocks writes. This also applies when a solution filter excludes C# projects that could contain callers. Use the full solution for those edits. Project pruning skips conditional references it cannot verify. Review the diff and run the relevant builds and tests after applying edits, including other shipping configurations.

| Command | What it changes |
|---------|---------|
| `rename <symbol> <new-name>` | Renames a symbol and every reference to it |
| `narrow-visibility <symbol>` | Makes a type or member internal or private |
| `prune-project-ref` | Removes unused ProjectReferences |
| `remove-parameter <method> <parameter>` | Removes an unused parameter from the declarations and every call |
| `narrow-interface <type> <from-interface> --to X` | Retypes a class's dependency to a narrower interface |
| `extract-interface <type> --name X` | Extracts an interface from a class into a new file |
| `inject <type> <dependency>` | Adds a constructor-injected field |
| `move-method <method> --to X` | Moves a static method and rewrites every call |

### Hot server, MCP and setup

| Command | What it does |
|---------|---------|
| `serve` | Keeps the workspace loaded; later commands hand off to it and take about 200 ms instead of seconds. Stops after 5 idle minutes (`--idle-timeout`) |
| `stop` | Shuts the hot server down |
| `mcp` | MCP server over stdio. Serves the queries, ownership, health and audit commands as tools from a hot workspace that reloads incrementally as files change. Transforms, `history`, setup and server commands are not served |
| `install` | Installs Reforge as a Claude Code skill |
| `skill` | Prints the usage guide |
| `request` | Logs a feature request |

```bash
claude mcp add reforge -- reforge mcp --solution /abs/path/Solution.slnx
```

The CLI reuses a server only for the same solution or filter and build configuration. Restart older servers after upgrading to protocol 3. TCP and MCP refresh pending file changes before running a query and report failed reloads. After repairing a failed reload, save the corrected file and retry.

Servers in the same directory keep separate endpoints under `.reforge-ports/`. Use the same `--solution` and `REFORGE_CONFIGURATION` when stopping a server. Add `.reforge-ports/` to your project's ignore file.

### Options

- `--solution <path>` and `--format compact|json` work everywhere a solution is read. `markdown` is for `surface-score` and `section-shape`.
- `--limit <n>` is not global. The semantic query, service ownership and audit commands (including `misplaced`), `health` and `history --blame` accept it. `snapshot`, `cycles`, `surface-score`, `section-shape`, the transforms, and the server and setup commands reject it.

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
