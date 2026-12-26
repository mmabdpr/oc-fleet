# Testing guide

Audience: oc-fleet contributors and reviewers writing or changing production code
and tests. This guide is normative for new and changed tests and for the
production code they exercise. It follows J.B. Rainsberger's boundary-test and
Dependency Inversion Principle (DIP) series ([sources](testing-sources.md)).
Each requirement is stated once here with the command that enforces it; detail
lives in the linked pages.

## Contents

| Topic | Where |
| --- | --- |
| Test kinds, correspondence rule, unowned types, DIP, coverage floor | this page |
| TUI and Desktop GUI interaction harnesses, coverage boundaries, host-safe plugin gates, logging tests | [testing-tui-harness.md](testing-tui-harness.md) |
| VM runner, policy, allowlist, audit, suites, board checks | [testing-vm-runner.md](testing-vm-runner.md) |
| End-to-end click-through workflows | [testing-e2e-workflow.md](testing-e2e-workflow.md) |
| Visual and layout regression, baselines, seeded fixtures | [testing-visual-regression.md](testing-visual-regression.md) |
| Coverage commands and exclusions | [COVERAGE.md](COVERAGE.md) |
| CI checks | [CONTRIBUTING.md](../CONTRIBUTING.md#ci-and-security-automation) |
| Logging budgets and gates | [LOGGING.md](LOGGING.md) |
| Primary sources | [testing-sources.md](testing-sources.md) |

The short version:

- Programmer tests give design feedback; customer tests give acceptance
  confidence. Do not ask one suite to do both jobs.
- Prefer microtests, collaboration tests, and contract tests. Keep true
  external-boundary integration tests thin.
- Do not use integrated tests to check the basic correctness of our own code.
- Do not mock types we do not own; wrap them in narrow ports and test the adapter
  at the real boundary.
- Inject collaborators at the composition root. No service locators, singletons,
  static mutable state, or inheritance-based reuse.
- One hundred percent metric coverage is a floor, not a substitute for behavior
  coverage.
- Tests assert observable outcomes derived from acceptance criteria and must
  fail when the fix is reverted, not restate the implementation.
- Real UI, end-to-end, and screenshot tests run only inside the selected assigned
  VM, never on the host.

## Programmer tests and customer tests

Tests are classified by purpose, not scope or tooling. **Programmer tests**
(microtests, collaboration tests, contract tests) give the programmers confidence
that the code does what they asked; awkward setup, hidden dependencies, and
hard-to-name assertions are design feedback. **Customer tests** give the customer
confidence that the requested features exist; they may run end to end because
their purpose is acceptance and shared understanding, and a failure usually means
a different understanding of the business problem, not a basic-correctness
defect. A suite optimized for customer confidence is too coarse and slow to drive
design, and a programmer suite does not prove the feature is the one wanted.

## Integrated tests versus integration tests

- An **integration test** exercises the integration between parts or layers and
  is legitimate at a real boundary.
- An **integrated test** is one whose result depends on more than one non-trivial
  behavior. Using integrated tests to check our own components' basic
  correctness is the integrated tests scam: it hides design problems, duplicates
  setup, localizes failures poorly, and yields slow, brittle suites that still
  miss behavior.

Programmer confidence comes from microtests, collaboration tests, and contract
tests. A few true external-boundary integration tests are healthy; a growing
integrated suite used as a safety net for our own code is not.

## The four boundary test kinds

Every new or changed test is classified as exactly one of these kinds; a file may
contain several kinds, but each test has one purpose. The pull request template
asks for the kind and the boundary rationale.

1. **State-based unit test (microtest)** — the default. Exercises one behavior of
   one subject through its public interface; inputs in, observable outcomes out.
   Collaborators are absent or simple deterministic doubles irrelevant to the
   assertion. Assert returned values or observable state, not which internal
   methods were called. Use for calculations, decisions, parsing, validation,
   state transitions, and error mapping.
2. **Collaboration test** — exercises how a client talks to its collaborators.
   The client is the subject; neighbors are stubs, expectations, spies, or
   lightweight implementations. It documents the client's side of the
   conversation (messages sent, inputs, reaction to results). It does not prove
   the supplier behaves as assumed: every stub or expectation is a claim about a
   contract and must be backed by a contract test.
3. **Contract test** — documents the semantic behavior clients rely on from a
   supplier: syntax (names, types, declared errors) and semantics (input to
   output mapping, permitted side effects, when errors are raised). Check
   semantics, not that a method exists. Run it against every implementation
   clients can receive, including production adapters and the doubles used in
   collaboration tests; a test that passes for only one implementation is an
   implementation test.
4. **True external-boundary integration test** — exercises a real third-party or
   system boundary (database driver, HTTP client, filesystem API, process
   boundary, message broker, platform SDK). Thin: it proves our adapter and our
   understanding of the external system, not our business logic. Wrap the API in
   a narrow owned port, implement an adapter, and keep the integration test at
   the adapter. Never add one merely to raise coverage.

An integrated test is not a fifth kind. If a result depends on several
non-trivial behaviors of our own code, split it until each behavior has a focused
test.

Repository conventions: C# tests live under `tests/`, plugin tests under
`plugin/test`. Tests using a double state which contract test backs the stub or
expectation. Production code that is hard to test is refactored toward injected
collaborators and narrow ports, not hidden behind coverage exclusions. Reviewers
reject a test that cannot be classified, a collaboration test whose stub has no
contract test, a mock of an unowned type, and an integrated test used for our own
basic correctness.

## The collaboration/contract correspondence rule

Maintain the correspondence by hand; no tool infers the semantics.

- A **stub** in a collaboration test corresponds to the **expected result of an
  assertion** in a contract test: if a test stubs a supplier to return a value, a
  contract test asserts the supplier returns it for the same class of input.
- An **expectation** corresponds to the **action** of a contract test: if a test
  expects a supplier to receive a message, a contract test describes what happens
  when it receives that message with those inputs.
- It works both ways: a contract test's asserted result is safe to stub, and its
  action is safe to expect.

Parameters need not match byte for byte but must come from the same equivalence
class; when unsure, match the contract test's values exactly. If you cannot name
the contract test behind a stub or expectation, you have an unverified
assumption: write the contract test or record the risk. Do not let doubles drift
from the real supplier.

Contracts are negotiated understandings, not legal weapons or permanent
commitments. When the understanding changes, update the contract test and the
collaboration tests together.

## Types we do not own, and crash-test dummies

**Do not mock types we do not own.** Third-party interfaces are wide, internally
inconsistent, or free to change. Instead: (1) define a narrow port with only the
behavior we need; (2) implement it in an adapter calling the third-party API;
(3) test the adapter with a thin integration test at the real boundary; (4) test
the rest of the system against the port with collaboration and contract tests.

For failure paths use a **crash-test dummy**: a double whose methods raise the
errors the real supplier can raise. Do not distort an in-memory supplier to
simulate failure, and prefer a purpose-built dummy over subclassing a working
double and overriding one method to throw. No single double must implement the
entire contract, but across a suite the doubles must collectively cover what
clients rely on; happy-path and failure-path doubles are disjoint and must not
contradict each other.

## Coverage is a floor, not behavior coverage

Coverage is enforced at 100% for every metric (line, statement, branch, function,
method as applicable) on hand-written product code. Commands, the documented
generated-code exclusions, and the negative proof are in
[COVERAGE.md](COVERAGE.md); the plugin boundaries and the test-only exclusions
are in [testing-tui-harness.md](testing-tui-harness.md#coverage-boundaries).

- Metric coverage proves a line executed, not that behavior is correct; a suite
  can reach 100% while asserting almost nothing. Write tests for behavior first
  and use coverage to find gaps.
- Never add an integrated test solely to raise a coverage number.
- Prefer refactoring production code for testability over adding exclusions.
  Exclusions are limited to documented generated code and unavoidable platform
  shims, never hand-written code.
- Every test follows Arrange-Act-Assert with exactly one Act; split a test that
  needs more than one Act or asserts unrelated behaviors.

## Black-box, outcome-based tests

A test must be able to fail for the defect it exists to prevent. Write it from
the acceptance criterion and the observable outcome, not from the code that
implements it. A test that restates the implementation passes before and after a
fix, and stays green when the defect returns.

An audit of recent changes found three recurring patterns:

- **Style and property checks instead of outcomes.** A fix for a panel that
  would not scroll shipped tests asserting `overflow-y`, `min-height`, and grid
  style values on a jsdom element. jsdom does not compute layout, so these tests
  cannot tell whether content scrolls. Dispatch the real wheel or key event in a
  real host and assert the scroll position or visible state instead (see
  [testing-vm-runner.md](testing-vm-runner.md) for where real-UI tests run).
- **Inputs copied from the guard.** A fix for an empty chip tested blank size
  and risk, the inputs the new guard handled. The same defect on a missing
  priority was untested and needed a second fix. Derive inputs from the
  requirement ("any chip value that is absent or blank renders no chip"), and
  cover every field it names.
- **Own-code shape.** Tests asserting render-key order, that a tool is
  registered, that a prompt contains a literal string, or that an input schema
  matches a regular expression pin how the code is written, not what a user or
  caller observes. Keep these only when the shape is itself a published
  contract, and name that contract in the test.

Checklist for every new or changed test:

1. Map every acceptance criterion to at least one test named after the outcome
   it protects (for example "task detail scrolls with a mouse wheel").
2. Write or sketch the test from the criterion before reading the
   implementation, and exercise public behavior through real rendering, real
   inputs, or the real boundary.
3. Assert results a caller or user can observe: returned values, rendered text,
   scroll position, persisted state. Do not assert style values, internal
   properties, private structure, or call order unless that shape is a
   published contract.
4. Record a red run or a reverted-fix failure for every behavior change: the
   test fails when the production change is reverted and passes with it. Ask
   which defect fails this test; if none does, rewrite it.
5. Choose inputs from the requirement's whole domain, including the
   neighbouring cases the guard does not mention.

Coverage and Arrange-Act-Assert layout do not show that a test is outcome-based;
reviewers check the criterion-to-test mapping and the red run instead. A
reviewer blocks the change request as S1 when a test restates the
implementation or private structure instead of the outcome (unless it is a
published contract), or when an acceptance criterion has no test.

### Mandatory submit evidence versus the opt-in mutation gate

Two independent checks relate to these tests, and neither proves the other:

- **Mandatory evidence on the active submit path.** `fleet_init` enables
  `tdd_enabled` by default, and in that configuration the engine's submit write
  path rejects a submission that lacks recorded test-first evidence. The worker
  records the failing test with `fleet_red` before the change, the passing run
  with `fleet_green` after it, one `fleet_tdd_map` per acceptance criterion
  (the criterion in the reason, the proving tests in the test list), and the
  revert-fails check with `fleet_tdd_revert` (the mapped tests that fail with
  the production change reverted, recorded at a commit that precedes or equals
  the submitted head). An exempt task (documentation-only, mechanical, or no
  testable behavior) records `fleet_tdd_skip` with a reason instead; skips are
  not an option for a non-exempt task. The engine honors a reasoned skip only
  when that skip is the latest test-first record, so later evidence makes an
  earlier skip insufficient. The engine enforces the mapping and revert
  evidence only when the task parses at least one acceptance criterion (one
  criterion per non-blank line of the acceptance text): a non-exempt task with
  no acceptance criteria still must record its red and green evidence, but the
  engine does not require `fleet_tdd_map` or `fleet_tdd_revert` evidence for
  it. Reviewers still check the recorded claims and the diff. The gate
  validates the recorded claims and their Git ancestry:
  `fleet_tdd_map` and `fleet_tdd_revert` record claims and do not execute the
  test command, so they are not proof that a test actually failed. Setting
  `tdd_enabled` to `false` relaxes this gate for a workspace.
- **Opt-in mutation gate.** The deterministic mutation gate described in
  [mutation-gate.md](mutation-gate.md) is off by default
  (`mutation_gate: "off"`). When a workspace sets `mutation_gate` to `fail`, a
  submit rejects a surviving mutant on added C# production lines or an
  untrustworthy verdict. It complements the recorded evidence above, does not
  replace the red run, criterion mapping, revert check, or reviewer
  verification, and is not universal enforcement.

### Why implementation-mirroring tests appear

In a sample of recent changes, a test that only restates the code (style
values, render keys, prompt text, call shape, reflection or source scans) was
most common where the process made it the cheapest way to pass. These are the
causes, with the practice that counters each one:

| Cause | Why it produces mirroring tests | Counter-practice |
| --- | --- | --- |
| At the time the sampled changes merged, coverage was the only mechanical test check (the submit gate records the criterion-to-test mapping and revert evidence as claims and does not execute tests, and the opt-in mutation gate is off by default); Arrange-Act-Assert is enforced in review | A 100% metric gate is satisfied by any test that executes a line, and review can stop at test kind and one Act without asking whether the test can fail | Treat coverage and Arrange-Act-Assert as necessary, not sufficient; add the red run and criterion mapping above, and check that each recorded test fails for the defect it names |
| Task text and design notes that prescribe implementation facts or test shapes (specific style values, render-key order, schema regexes, field scans) | Authors implement the checklist literally; the listed facts or structural checks become the tests instead of the outcome | Write acceptance criteria and test plans as observable outcomes and failure modes first, and add a structural check only for a published contract |
| Author reads the implementation before writing the test | The test is derived from the code path, so it passes by construction | Sketch the test from the criterion first, then read the code |
| Review guidance that checks test form (kind, layout, one Act) but not whether the test can fail | A well-formed test that cannot fail is approved | Ask of each test: which defect makes it fail? Require the red run |
| No fault-injection step | Nothing detects a test that survives a broken implementation | Before submitting, break the behavior (revert the fix, flip a branch, return a wrong value) and confirm a test fails |

Reflection, source-text, and prompt-text scans are legitimate guardrails when
they protect a documented architectural rule (for example, queries never reach a
write port). They are not substitutes for tests of the behavior the rule serves.

## Red/green phase

Every change that has testable behavior starts with a failing test. The phase
has three steps:

1. **Red.** Before changing production code, write the red test: a test that
   asserts the user-observed behavior named in the acceptance criteria. Run it
   and confirm it fails for the expected reason, not because of a typo or a
   missing fixture.
2. **Red evidence.** Record the red test name, the exact command that ran it,
   and the observed failure reason. The worker includes this in the submission
   alongside the green run.
3. **Green.** Make the change, then rerun the same command. The same test now
   passes, and the rest of the suite stays green.

The red test must assert what a user or caller observes: returned values,
rendered text, persisted state. A test that only asserts internals or that a mock
was called can pass without the behavior working, so it does not count as a red
test.

Exemptions apply to documentation-only changes, mechanical changes (a rename or
a formatting pass), and changes with no testable behavior. The task brief states
the exemption and its reason; without a stated exemption the red evidence is
required.

Consequences when the phase is skipped:

- The engine rejects `fleet_submit` with a stable error code when the required
  red or green evidence, or the mapping and revert evidence for a task with
  acceptance criteria, is missing or unprovable. Non-exempt tasks still need
  red and green evidence; an exempt task records `fleet_tdd_skip` with a
  reason, and the engine accepts that skip only while it is the latest
  test-first record. Setting `tdd_enabled` to false relaxes the gate for a
  workspace.
- The orchestrator rejects a worker handoff that has no red evidence unless the
  task is exempt, and sends the task back to in progress.
- A reviewer blocks the change request as S1 when red evidence is missing or the
  red test does not assert the user-observed behavior.
- A verifier fails a submission whose red evidence does not cite a failing run.

## Dependency inversion principles

High-level policy does not depend on low-level detail; both depend on
abstractions. Details are pushed toward the client and generic patterns toward
the supplier.

- **Composition roots and injection.** Entry points wire the object graph, choose
  implementations, and contain no business logic. Everything below receives
  collaborators through its interface; it does not construct services, look them
  up, or reach for global state. Push `new` up the call stack until choices
  collect at the entry point. Do not use service locators (hidden dependencies),
  singletons or static mutable state (hidden lifetime, order-dependent tests), or
  inheritance-based reuse (compose instead).
- **Narrow ports and adapters.** Depend on the narrowest abstraction the code
  needs, not a wide third-party interface; keep the port small enough that
  contract tests describe it completely.
- **Granularity ladder.** (1) Inject at the method when in doubt. (2) Promote to
  the constructor only when several methods of the class share the dependency.
  (3) Split the class rather than bundle a context object when the constructor
  list is uncomfortable, a dependency arrives by two routes, or dependency groups
  are used at different times; no grab-bag context objects. Setter injection is a
  transient refactoring step, not a destination.
- **The container is optional.** It is an emergent artifact of deduplicating the
  entry point (instantiate common objects once, extract choices into a lookup
  table, optionally externalize it). It is never called from production code. A
  hand-composed graph is healthy.
- **Inheritance extraction is a design probe,** revealing what subclasses share;
  once the abstraction is visible, replace the hierarchy with composition,
  delegation, or listeners. Do not keep inheritance whose only purpose is sharing
  code.
- **No test-only singleton setters** as a final design; the destination is an
  injected collaborator at the composition root.
- **Assertion independence.** Multiple assertions are acceptable only for one
  tightly related outcome. To check: move the assertions to the bottom (if they
  cannot all go there, there is more than one Act: split); extract them into one
  method and count the objects it uses; more than one object means unrelated
  assertions, so split; one object means try to name the concept they check, and a
  good name is a missing production abstraction while no good name means split.

## Selected VM policy and allowlist

Real UI interaction, end-to-end, and screenshot-capture tests (any test that
launches a browser, OpenCode Desktop, or a terminal TUI) run only inside the
single selected assigned Parallels test VM, never against the user's live
desktop, browser, terminal, OpenCode session, config, or `drafts.sqlite`, and
never against any VM outside the assigned allowlist. Only the three assigned VMs
may ever be contacted; use exactly one selected VM; every VM interaction goes
through the fail-closed allowlist guard, which rejects any other target before
Parallels is invoked, and every run writes a durable local audit log. The gate
fails if it is about to launch a host UI process, attach to the user's running UI,
or target a VM that is not the selected allowed VM. Do not run real UI tests
during host or unit test work. VM names and logs stay in gitignored local state;
tracked files use placeholders. The policy file, template (`selectedId`
migration), dry run, audit trail, guest attestation, and suites are documented in
[testing-vm-runner.md](testing-vm-runner.md#selected-vm-policy-and-allowlist).
Hosted CI never runs real UI suites.

### VM reuse and run lock

The VM runner queries the selected VM power state (read-only) before booting:

- A running VM is reused as-is and left running afterwards.
- A stopped VM is started, and a suspended or paused VM is resumed. The runner
  stops only a VM it started or resumed itself.
- If the start or resume command fails but a fresh read-only state query shows
  the VM running (it was started by someone else in between), the runner reuses
  it and never stops it; any other state surfaces the original failure.
- Any other or unrecognized state fails closed, naming the state.

Only one run may use the VM at a time, even across separate checkouts that
allowlist the same VM. The run takes an exclusive host-local lock keyed by the
selected VM identity (stored under the user state directory, outside any
project root) before touching the VM; a second concurrent run fails immediately
with a message that the run lock is held. A storage failure while opening the lock
file is reported separately as a lock storage error, not as contention. The lock is
released when the run ends or its process exits, so a crashed run leaves no stale
lock. The CLI receives the lock as an injected port; tests use an isolated lock.
The agent is launched after synchronous guest setup; it starts only after its own
process id is durably recorded in a run-specific file, and the launch fails if
registration does not complete. Before the agent is launched, the run persists an in-use marker beside the lock
file while holding the lock; if the marker cannot be written the agent is not
launched, and an unreadable marker makes the VM unavailable. Agent teardown runs
in its own cleanup step even when artifact collection fails unexpectedly: it
stops the recorded process only if its command line still carries the run
identifier (re-probed before every signal, including the forced kill), and the
marker is removed only after the exit is verified. A confirmed absent process or
a process id reused by an unrelated process counts as stopped; a failed process
probe, a surviving agent, or an empty or invalid record is a failure that keeps
the record and the marker. A probe that exits 1 counts as absence only when it
also wrote nothing to stderr; its stderr text is included in the failure. A
missing record is accepted only when the launch finished and reported that
registration failed after removing the agent, or when the launch was never
dispatched (no agent teardown runs and the marker was never written); after a
timed-out or otherwise ambiguous launch the guest shell may still register an
agent, so a missing record keeps the marker and the VM blocked. The
teardown is audited under its own action, with the same recovery-log fallback as
VM stop. Because the marker is persisted, a crash, a failed teardown, or an
audit failure keeps later runs out even after the lock is released: they refuse
to start until an operator checks the guest and removes the marker named in the
error. Lock errors other than contention (permission denial, directory creation) are reported
as an unavailable lock. An unsupported VM status is reported
with its sanitized text, and malformed hypervisor output is reported separately.

## UI test requirements

Each requirement is covered by a documented repository gate; real-host suites run
via the VM runner.

- **Interaction tests.** Mouse, keyboard, focus, popover, panel, and
  sorting changes need an interaction-level test on the real terminal or Desktop
  host path where practical: [harnesses](testing-tui-harness.md).
- **Click-through workflows.** Full user journeys with isolated
  deterministic fixtures, asserting visible outcomes and observable state, never
  touching user layout or `drafts.sqlite`:
  [workflows](testing-e2e-workflow.md).
- **Visual and layout regression.** UI layout or visual changes
  must add or update an automated check at representative sizes and layouts
  (narrow, popup, Inbox), capture and visually review screenshots at key states
  (empty, loading, populated, error/blocked, open menus), and use reviewed
  baselines with a documented update workflow:
  [visual regression](testing-visual-regression.md).
- **Design contracts.** Real-host tests assert board columns in one
  horizontally scrollable row (never wrapped or stacked), task detail as a modal
  overlay (never inline), and reviewed severity/size/status tokens. Baselines
  change only through an explicitly reviewed update that explains the design
  change. A UI change must fail the relevant real GUI or TUI check before the fix
  and pass afterward. The recorded gap (the plugin suite cannot launch the real
  Desktop host; screenshots are browser-fixture renders) and coverage are in
  [the contracts section](testing-visual-regression.md#structural-design-contracts).
- **No empty chips.** Card chips (size, risk, priority) are omitted entirely
  when their value is blank, and the GUI layout analyzer reports an
  `empty-chip` violation for any rendered chip element without text.
- **Glossary label gap and coverage.** Earlier checks asserted stored values and
  helpers but did not fail when visible GUI or TUI labels drifted from the
  glossary, and they had no real-host scenarios for the orchestrator open and
  return actions or the TUI help dialog. Label-source unit tests now assert the
  canonical visible text and reject deprecated aliases, the GUI layout analyzer
  rejects wrapped column header controls (`column-header-wrap`), and the
  real-host visual suite covers the orchestrator open and return actions in both
  the GUI and TUI, the TUI help dialog, and every changed baseline. The browser
  fixture enables the orchestrator actions only through the explicit
  `loop=orchestrator-open` and `loop=orchestrator-return` parameters while the
  default loop reply stays idle; the TUI fixture uses the matching
  `TUI_HOST_SCENARIO` values.
- **Selected-VM suite status.** On the current integration branch the
  selected-VM visual suite passes 139 tests, the end-to-end suite passes 685
  tests, and the full coverage suite passes all 3608 tests with 100 percent
  statement, branch, function, and line coverage. The earlier six GUI
  presentation regression cases for board-row scrolling and column-height
  behavior are fixed on the integration branch, so the end-to-end and coverage
  suites no longer carry a known failure exception. The host headless gates
  also remain at 100 percent coverage.

## Before and after screenshots for visual bugs

A task tagged `visual` (or `visual-bug`) fixes a visual or layout defect, so unit
tests alone cannot show it is fixed. Such a task needs two screenshots captured
from the selected VM, in every affected layout (sidebar, popup, Inbox):

1. Capture the **before** screenshot with the guarded VM runner on the unfixed
   build, and the **after** screenshot on the fixed build. Use the runner and
   allowlist guard described in
   [Selected VM policy and allowlist](#selected-vm-policy-and-allowlist); never
   capture from the host desktop.
2. Attach both to the task through the attachment store, with a file name that
   contains the whole word `before` or `after` (for example `before-sidebar.png`
   and `after-sidebar.png`). Matching is case-insensitive on the whole word, so
   `beforehand.png` does not count.
3. The engine fails `fleet_submit`, `fleet_finish`, and `fleet_deliver` with the
   error code `visual_evidence_missing` until both labels exist. There is no
   force bypass. Reviewers block a visual-bug change that lacks either image.
4. If the VM is unavailable, do not finish the task: block it with a
   VM-unavailable reason so the gap stays visible on the board.

### Glossary view coverage

The read-only glossary view is covered at four levels. State-based unit tests
cover the pure board projection (archived filtering, case-insensitive term
ordering, alias-to-avoid mapping, empty, loading, and error states), with a
parity contract against the shared glossary projector. Collaboration tests use
recording query and command ports to prove that opening, refreshing, and closing
the view call only the glossary query and never a term command. Contract tests
render the glossary panel in the owned view and the host adapter, asserting the
view keys, alias omission, region replacement, read-only controls, and wrapped
content at narrow widths. The guarded VM visual suite runs the real GUI in the
sidebar, popup, and Inbox layouts and the real TUI host, asserting the layout
analyzer, rendered text, and that the browser RPC journal contains only the
glossary query for the open action. The glossary baselines are committed; the
before and after VM screenshots for each layout are attached as review evidence.
The plugin's structural contracts and the visual fixture details are described
in [the visual regression guide](testing-visual-regression.md).

## Commands

| Purpose | Command | Where |
| --- | --- | --- |
| C# tests | `dotnet test tests/OcFleet.Tests -c Release` | host |
| VM runner tests | `dotnet test tests/OcFleet.VmRunner.Tests/OcFleet.VmRunner.Tests.csproj -c Release` | host |
| .NET 100% coverage gate | `bash scripts/oc-fleet-vm.sh coverage artifacts/coverage` | host or CI |
| Validate VM policy | `bash scripts/oc-fleet-vm.sh run --suite e2e --dry-run` | host |
| Plugin host-safe gates | `npm ci`, `npm run typecheck`, `lint`, `lint:boundaries`, `format:check`, `test`, `test:jsx:headless`, `test:guard:coverage`, `test:harness:coverage`, `test:logging:coverage`, `build:gui` in `plugin/` ([full list](testing-tui-harness.md#host-safe-plugin-gates)) | host |
| Click-through and interaction suites | `bash scripts/oc-fleet-vm.sh run --suite e2e` | VM only |
| Visual gate | `bash scripts/oc-fleet-vm.sh run --suite visual` | VM only |
| Full plugin coverage | `bash scripts/oc-fleet-vm.sh run --suite coverage` | VM only |
| Reviewed baseline update | `bash scripts/oc-fleet-vm.sh run --update-baselines --review-note "..."` | VM only |
| Board app checks | `bash scripts/oc-fleet-vm.sh run --suite board` | VM only |

## Continuous integration checks

Pull requests are gated by `.NET (ubuntu-latest)`, `Plugin`, `Pull request
title`, CodeQL, and dependency review. macOS .NET coverage runs in the separate
`CI macOS` workflow on pushes to `dev` and `main` and nightly, with a 15-minute
timeout, and does not gate pull requests. A repository administrator must remove
the macOS check from the required status checks on the forge, because a stale
required check blocks pull requests. See [CONTRIBUTING.md](../CONTRIBUTING.md#ci-and-security-automation) for the full list. Hosted
plugin CI runs only the headless suites (`test:jsx:headless`,
`test:coverage:headless`).
