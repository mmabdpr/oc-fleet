# Deterministic mutation gate for changed files

This note defines the opt-in deterministic mutation gate for changed C#
production files and records why it is bounded and disabled by default. The
gate is available behind the `mutation_gate` engine setting (`off` by default,
`fail` to reject a submit on a surviving mutant or an untrustworthy verdict); it
is not a default submit gate.

## Decision

A deterministic mutation gate for changed C# production files is **feasible**
and is implemented as an **opt-in** gate. It is **not** a default submit gate.

The engine already has the three ingredients the gate needs:

- a base-to-head added-line diff read path used by the glossary alias check,
- write-port decorators composed at the engine composition root for the
  glossary alias and visual-evidence gates, and
- a fixed C# test command, `dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release`,
  that CI already narrows with `FullyQualifiedName~` filters.

The cost that makes a default gate premature is runtime and false-positive
handling, not architecture. A bounded form (two compiled mutants per file, six
per task, bounded attempts, fixed operators, isolated fixture copy, fixed test
filter, hard timeouts) is predictable enough to ship behind an explicit
opt-in setting. Making it mandatory on every submit waits until its runtime
budget and equivalent-mutant behavior are measured on real changes.

## Candidate designs

| Design | How it works | Assessment |
| --- | --- | --- |
| Fixed-operator seeded source mutants on added executable lines | Read the base-to-head diff, pick changed C# production lines, apply a fixed small set of textual operators, run a fixed filtered `dotnet test` command in an isolated fixture copy, and reject when a mutant survives. | Recommended. No new dependency, deterministic by construction, bounded by file and task caps, and runs only on lines the change actually added. |
| Roslyn syntax-tree mutation | Parse the fixture with the C# compiler API, rewrite syntax nodes, and emit mutated assemblies. | More precise than text operators and safer against reformatting, but adds a compiler-workspace dependency, a second build pipeline, and more code to own and test. Useful later if text operators prove too noisy. |
| Fault-injection hooks in production code | Inject failing `IGit`, `IFileSystem`, `IClock`, or process implementations and assert changed behavior recovers. | Good for failure-path tests at owned ports, but it is not a changed-line test-quality gate: it needs test-specific doubles, does not tell which added lines are unasserted, and cannot be applied uniformly to arbitrary changed files. |
| Off-the-shelf mutation framework | Wrap an external mutation runner over the test project. | Whole-project or whole-solution cost, extra toolchain and configuration surface, and runtime not tied to the changed-file cap. Conflicts with the narrow-port, fixed-command approach used elsewhere in the engine. |
| Diff-scoped test selection without mutation | Run only tests mapped to the changed files. | Cheap and useful, but selection alone does not reject an implementation-mirroring test that passes and never exercises the changed behavior. |

## Evidence from the existing code

### Changed-file selection

`src/OcFleet.Core/GlossaryAliasCheck.cs` already contains the diff read shape
the gate can mirror:

- `IGlossaryDiffSource.AddedLines(taskId, head)` returns added lines per file
  or `null` when the diff cannot be read.
- `GitGlossaryDiffSource` runs
  `git -c core.quotepath=off diff --unified=0 --no-color --no-ext-diff <base>...<head>`
  against `FleetBoard.ResolveBaseRef()`, caps output at `4 * 1024 * 1024`
  bytes (`DefaultMaxBytes`), and returns `null` on a git failure or oversized
  diff.
- `GitDiffAddedLines.Parse` returns `AddedFileLines(Path, Lines)` in diff
  order.

The mutation gate uses its own narrow read port of the same shape, with the
same base-branch comparison and output cap, so unowned git stays behind an
adapter. Unlike the glossary alias gate, which reports a skipped scan when the
diff is `null`, the opt-in mutation gate must fail closed with
`mutation_gate_unavailable` when the diff cannot be read.

### Submit write path and gate composition

`src/OcFleet.Core/FleetBoard.Lifecycle.cs` implements `FleetBoard.Submit`: it
verifies the worktree is clean, records the submission, and does not execute
worker-supplied commands. `TddSubmitGate` evaluates recorded `tdd_*` claims
only when `_config.TddEnabled` is set.

`src/OcFleet.Engine/Program.cs` composes the gates in `FleetBoardSource.Open`:

```text
GlossaryAliasBoardWritePort(
    VisualEvidenceBoardWritePort(
        MutationBoardWritePort(
            FleetBoardWriteAdapter(board),
            mutationGate),
        new VisualEvidenceGate(new FleetBoardVisualEvidenceSource(board))),
    aliasGate)
```

`MutationBoardWritePort` is a separate decorator in the same chain. It gates
only `Submit`, passes `Block` and all other commands through unchanged, and
stays a separate class from `GlossaryAliasBoardWritePort` and
`VisualEvidenceBoardWritePort` so each gate keeps its own policy, error code,
and test suite.

### Test-first contract and independence

`src/OcFleet.Core/TddRecords.cs` defines `TddRecordRequest` and `TddRules`.
The engine stores worker claims about red, green, skip, map, and revert runs;
the recorded `Command` is free-form text and `tdd_map`/`tdd_revert` records
are worker mapping claims checked by `TddSubmitGate` at submit.

The mutation gate must stay independent of `TddRules`, `TddSubmitGate`, and
`tdd_*` mapping or revert records. It never executes `TddRecordRequest.Command`
or passes any worker-supplied string to a process. Its test filter uses only
engine-resolved mapped test classes at the pinned commit for the changed
production file; submitted test names are recorded for review but never read
by the gate.

### Fixed test command

`docs/TESTING.md` lists the host C# command as
`dotnet test tests/OcFleet.Tests -c Release`. CI and repository docs invoke the
test project directly with a filter, for example:

```text
dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-build \
  --filter "FullyQualifiedName~OcFleet.Tests.ArchitectureTests"
```

The test project `tests/OcFleet.Tests/OcFleet.Tests.csproj` has roughly 160
test source files and about 3,900 `[Fact]` and `[Theory]` declarations. The
existing process port `IProcessRunner` in `src/OcFleet.Core/ProcessRunner.cs`
runs a named executable with an argument list, a timeout
(default 120,000 ms), and returns `ProcessResult(ExitCode, StdOut, StdErr,
TimedOut)`; the engine already wraps it in `IEngineProcessPort`. The mutation
gate can use a narrow test-process port over the same boundary instead of a
shell command string.

## Gate shape

### Opt-in setting and trigger

The engine setting `mutation_gate` accepts `off` and `fail` and defaults to
`off`; absent or unrecognized values keep the gate off. Off performs no diff
read, no fixture copy, and no process run. The setting is additive: it does not
change the red/green TDD contract, the mapping or revert records,
`docs/TESTING.md`, agent prompts, or project rules. When enabled in fail mode,
`Submit` is rejected with `mutation_survived` or `mutation_gate_unavailable`
before the inner write.

### Candidate file selection and pinned head

The gate first resolves the task branch commit through
`IMutationDiffSource.ResolveHead(taskId, suppliedHead)`: a missing task branch
or a supplied head that differs from the task branch commit makes the gate
unavailable. The resolved SHA is the one pinned input for the diff, the test
map, and the fixture copy; a later worktree change cannot move it.

Use the base-to-pinned-head diff in diff order. Only files under `src/**/*.cs`
are candidates, so tests, docs, plugin and app sources, and other non-C# files
are never considered. Among those candidates, skip:

- generated code: paths under `obj/` or `bin/`, and files ending in `.g.cs`,
  `.Designer.cs`, or `.generated.cs`;
- added lines that are blank, comments, `using` or `namespace` directives,
  attributes, or brace/structural-only lines;
- added lines that contain no operator from the fixed operator set.

Every candidate file is mapped to its test classes at the pinned SHA before
any process starts. If no candidate file has an applicable added line, the
gate passes without running tests or touching a fixture.

### Mutants

Operators are fixed and ordered, for example:

- relational: `<` to `<=`, `<=` to `<`, `>` to `>=`, `>=` to `>`, `==` to `!=`,
  `!=` to `==`;
- logical: `&&` to `||`, `||` to `&&`;
- boolean literals: `true` to `false`, `false` to `true`;
- negation: remove `!` before a boolean expression when the result still
  compiles.

Selection is deterministic: walk added lines in diff order, consider operators
in fixed order, and bound attempts at **6 per file** and **18 per task**. Bare
`<` and `>` are mutated only when whitespace or a line edge sits on both
sides, so generic type arguments such as `List<int>` are not selected. The
gate separately caps **compiled mutants** at **2 per file** and **6 per task**;
a discarded mutant does not consume the compiled cap, while the attempt caps
keep discard-heavy runs bounded. There is no random seed, clock input, or
filesystem-order dependence; the same diff and head always produce the same
mutants. The files and counts are reported so a reviewer knows what was
sampled.

Each selected mutant changes only the added line in an isolated fixture copy
of the pinned commit. The live worktree is never edited. The fixture is
materialized from the pinned commit, not from uncommitted files in the
checkout, and its directory is deleted before its registration is pruned on
every exit path.

### Baseline and mutant runs

1. Materialize the fixture copy at the pinned head SHA.
2. Run the fixed build once, then run the fixed test command for each distinct
   file filter. The baseline must be green and must run at least one test; a
   failing build, a zero-match filter, or a red test run stops the gate with
   `mutation_gate_unavailable` rather than classifying mutants against a
   failing or empty suite.
3. For each selected mutant: apply it in the fixture, run the fixed build and
   its file's mapped test command, restore the original line, and classify the
   result:
   - build exit zero and test exit non-zero: mutant killed; continue;
   - build exit non-zero (compile failure): discard the mutant as
     non-compiling, not as a kill and not as a survival; continue;
   - build exit zero and test exit zero: mutant survived; stop and reject
     with `mutation_survived`;
   - timeout or missing `dotnet` executable: stop and reject with
     `mutation_gate_unavailable`.
4. If no mutant was killed and at least one mutant was discarded, reject with
   `mutation_gate_unavailable` because the run produced no kill evidence.
5. Delete the fixture copy and report elapsed time and mutant counts.

### Fixed command and safe mapped test names

The engine owns the full command shape, matching the build-then-test pattern
in `docs/COVERAGE.md`:

```text
dotnet build tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release
dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-build \
  --filter <filter> -- RunConfiguration.TreatNoTestsAsError=true
```

Both processes are started directly with an argument list, never through a
shell. The explicit build step makes a compile failure distinguishable from a
test failure without parsing free-form output. The fixed
`RunConfiguration.TreatNoTestsAsError=true` argument makes a filter that
matches no test fail instead of exiting zero, so a zero-match baseline is
`mutation_gate_unavailable` rather than false evidence.

The `<filter>` value is built only from engine-resolved mapped test names for
each changed production file at the pinned head, each validated against a
strict grammar such as `^[A-Za-z_][A-Za-z0-9_.]{0,255}$`, and combined as
`FullyQualifiedName~<name>` joined with `|`. A name that fails validation, a
map read failure, or a changed production file with no mapped test class
yields `mutation_gate_unavailable`; it never falls back to free-form input. No
worker-supplied command, submitted test list, test command string, or `tdd_*`
record payload enters the process arguments. Submitted tests remain recorded on
the task for review, but the gate never reads them.

### Test class mapping rule

The engine-owned map port `IMutationTestMap` reads
`tests/OcFleet.Tests` at the pinned commit with `git ls-tree` and `git show`;
unowned git stays behind the adapter. The map rule is fixed:

- the **stem** is the production source file name before its first dot, so
  `src/Foo.Bar.cs` has stem `Foo`;
- take classes named `STEMTests`, `STEMCoverageTests`, and
  `STEMIntegrationTests` under `tests/OcFleet.Tests` only; a class whose name
  merely contains the stem (for example `RootGateTests` for stem `Gate`) does
  not match;
- emit each matching class as `Namespace.Class` with a trailing dot (global
  namespace classes emit `Class.`), deduplicated in declaration order.

The baseline runs each distinct mapped file filter once, and each mutant runs
its own file's filter. Files without a matching test class (for example
`src/OcFleet.Engine/Program.cs`) cannot be mapped, so in fail mode they block
submit with `mutation_gate_unavailable`; keep that limit in mind when enabling
the gate on a workspace. A missing or unreadable test tree or test blob is
also unavailable.

### Integration point and ports

`MutationBoardWritePort` implements `IBoardWritePort` beside
`GlossaryAliasBoardWritePort` and `VisualEvidenceBoardWritePort` in the engine
composition root. It gates `Submit` only and passes every other command through.
The CLI submit command is not gated; the decorator is wired only in the engine
composition root.

The gate sits behind four narrow ports, wired at the composition root:

- `IMutationDiffSource` / `GitMutationDiffSource`: resolves the task branch
  commit (`ResolveHead`) and reads base-to-pinned-head candidate files and
  added lines with a unified-0 parser that keeps added line numbers (same
  base-branch comparison and output cap as the glossary diff source, with a
  missing branch, mismatched supplied head, or `null` diff mapped to
  `mutation_gate_unavailable`);
- `IMutationTestMap` / `GitMutationTestMap`: reads `tests/OcFleet.Tests` at the
  pinned commit with `ls-tree` and `show` and applies the fixed class mapping
  rule; a `null` or empty result maps to `mutation_gate_unavailable`;
- `IMutationFixturePort` / `IMutationFixture` / `GitWorktreeMutationFixture`: a
  detached git worktree at the pinned head that applies and restores one line
  and removes the worktree on dispose; failed cleanup deletes the directory
  before pruning the worktree registration;
- `IMutationTestProcess` / `DotnetMutationTestProcess`: runs the fixed build and
  filtered test commands through `IProcessRunner` with explicit argument lists,
  per-run timeouts, the fixed zero-test error argument, and no shell.

### Error codes

- `mutation_survived`: a seeded mutant compiled and the fixed mapped test run
  passed. The message names the task, the file, the added line, the operator
  change, and the mapped test names used, so the worker can add or strengthen a
  behavior test.
- `mutation_gate_unavailable`: the gate could not produce a trustworthy
  verdict. Causes include an unreadable or oversized diff, an unresolved task
  branch head or mismatched supplied head, an unreadable test map or no mapped
  test class for a candidate file, a missing `dotnet` toolchain, a failed
  fixture copy or cleanup, a red or zero-match baseline, an unsafe mapped test
  name, all-discarded run evidence, per-run timeout, or the task wall-clock
  cap. In opt-in fail mode this rejects rather than silently skipping.

## Runtime and false-positive cost

The cost is bounded by the caps and one shared wall-clock budget, not by suite
size:

- baseline: one fixture build and one filtered test run per distinct mapped
  file filter, each process timeout 180 s;
- mutants: up to 2 compiled mutants per file and 6 compiled mutants per task,
  with at most 6 attempts per file and 18 attempts per task; each mutant is a
  single-line edit, rebuild, and filtered test run, each process timeout 60 s;
- task wall-clock cap: 540 s measured from the first git read, leaving margin
  under the 600 s submit deadline.

Each process timeout is clamped to `min(step timeout, remaining task budget)`,
where the remaining budget is measured from that first git read. A baseline
build, baseline test, or mutant process therefore cannot start another full
step once the shared 540 s cap is close, and a cold restore that runs long
times out as `mutation_gate_unavailable`. With a warm incremental build
estimated at 20–30 s per mutant, a typical six-mutant task is about
`30 s + 6 × 20–30 s = 150–210 s` (2.5–3.5 minutes); a one-file task with two
mutants is roughly 1–2 minutes. These are targets to measure before any
default enablement. For scale, the `.NET` job in `.github/workflows/ci.yml`
allows 30 minutes and the `.NET` job in `.github/workflows/ci-macos.yml`
allows 15 minutes; both restore, format, build the solution, and run the full
suite with coverage and benchmark gates through the same `--filter` invocation
pattern, while the mutation gate runs only filtered mapped tests on one
fixture. Any timeout maps to `mutation_gate_unavailable`, so a slow host
cannot hang a submit.

False-positive cost comes from equivalent mutants (for example a boundary
operator on a condition whose surrounding code makes the branch unreachable),
from an incomplete file-to-test mapping, and from textual operators that can
match code inside raw or verbatim strings or block comments whose continuation
lines lack a leading `*`; those mutants normally fail to compile and are
discarded, or survive as noise if the text change compiles. The design limits
it by:

- running only on added executable lines, never on untouched code;
- using a small fixed operator set, bare angle brackets only with whitespace or
  line edges on both sides, and compiled caps of two per file and six per task;
- bounding attempts at six per file and eighteen per task so discarded
  compile failures cannot extend a run;
- discarding non-compiling mutants without spending the compiled cap, and
  rejecting an all-discarded run as unavailable so it cannot pass as evidence;
- requiring a green, non-empty baseline before any mutant run;
- requiring engine-resolved mapped test classes at the pinned commit for every
  candidate file and failing unavailable rather than trusting submitted names
  or reporting a false survivor;
- keeping the gate off by default and opt-in per workspace.

## Seeded implementation-mirroring-test example

A behavior-breaking mutant on a new line must be killed by a behavior test and
survive an implementation-mirroring test.

Production fixture file, added line:

```csharp
public static class AttemptBudget
{
    public static bool CanRetry(int attempt) => attempt < 3;
}
```

Selected mutant: `<` to `<=` on the added line, producing
`attempt <= 3`.

Implementation-mirroring test (restates the implementation's comparison and
never tests the excluded boundary):

```csharp
[Theory]
[InlineData(0)]
[InlineData(1)]
[InlineData(2)]
public void CanRetryMirrorsTheImplementationComparison(int attempt)
{
    var expected = attempt < 3;
    Assert.Equal(expected, AttemptBudget.CanRetry(attempt));
}
```

All three inputs return `true` in both the original and the mutant, so the
mutant survives. The gate rejects the submit with `mutation_survived` naming
the fixture file, added line, `<` to `<=`, and the mapped test.

Behavior test derived from the requirement (only three attempts are allowed):

```csharp
[Theory]
[InlineData(0, true)]
[InlineData(1, true)]
[InlineData(2, true)]
[InlineData(3, false)]
public void CanRetryAllowsThreeAttemptsAndRejectsTheFourth(int attempt, bool expected)
{
    Assert.Equal(expected, AttemptBudget.CanRetry(attempt));
}
```

The mutant returns `true` for attempt 3 while the test expects `false`, so the
mutant is killed and the gate allows the submit.

## Limits and rollout

- Covers C# production files under `src/**/*.cs` tested by the fixed
  `tests/OcFleet.Tests/OcFleet.Tests.csproj` command. It does not cover the
  plugin JavaScript/TypeScript gates, VM or UI suites, or other test projects.
- A changed file with no matching `StemTests`, `StemCoverageTests`, or
  `StemIntegrationTests` class under `tests/OcFleet.Tests` (for example
  `src/OcFleet.Engine/Program.cs`) blocks Submit in fail mode with
  `mutation_gate_unavailable`. Keep the gate off where a changed file has no
  mapped test class, or add the matching test class first.
- The gate trusts only the task branch commit resolved at the start of the
  run; a supplied head that differs from that commit, or a cold restore that
  times out, fails closed as `mutation_gate_unavailable`.
- Uses a fixed small operator set on added lines only; it cannot detect missing
  tests for untouched code or prove that every added branch is covered.
- Cannot distinguish a true equivalent mutant from an untested behavior, so a
  survivor is an actionable prompt to add a behavior test or record why the
  mutant is equivalent; it is not a proof of a test gap by itself. Textual
  operators do not parse multi-line raw or verbatim strings or block comments
  whose continuation lines lack a leading `*`, so such text can produce
  doomed mutants that are discarded or noisy survivors.
- Submitted test names remain recorded on the task for review but the gate
  never reads them; only engine-resolved mapped classes at the pinned commit
  enter the filter.
- Remains independent of `TddRules`, `TddSubmitGate`, `tdd_map`, and
  `tdd_revert`; it complements, and does not replace, the red run, criterion
  mapping, and revert evidence.
- Does not edit agent prompts, `docs/TESTING.md`, the submit mapping or revert
  contract, or project rules.
- The CLI submit command is outside the gate; only the engine write-port chain
  gates `Submit`.
- Rollout: rebuild and install the engine, then set `mutation_gate` to `fail` in
  a workspace to enable the gate. Revert by setting it back to `off`; no data
  migration is needed. The configuration schema, plugin acceptance mirror, and
  shared acceptance vectors carry the setting so the engine and plugin agree
  on accepted values.
- The gate stays opt-in until measured runtime on changed files is within the
  cap.
