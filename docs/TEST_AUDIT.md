# Test audit: boundary-kind classification

This audit inventories every test file and test group under `tests/OcFleet.Tests`
and `plugin/test`, classifies each by the boundary kinds defined in
[TESTING.md](TESTING.md), and records a prioritized migration plan for tests
that are integrated in the sense used there: a test whose result depends on more
than one non-trivial behavior of our own code.

- Baseline: `dev` at `f43c594`, the merged tree measured for this revision.
- Scope: 63 .NET test files — files that declare at least one `[Fact]` or
  `[Theory]`, including the four shared board-port contract suites under
  `tests/OcFleet.Tests/Contracts`; the raw directory count of 70 includes seven
  declaration-free support files. Plugin scope is 35 test files, excluding the
  three shared contract modules whose contract cases are included in the 1,263
  plugin cases, plus setup/support files.
- Verification: measured on this revision. `dotnet test --list-tests` lists
  2,090 cases; the plugin node suite runs 1,016 cases and the JSX suite 247
  cases. .NET inventory counts are declaration counts (`[Fact]` plus
  `[Theory]`); plugin inventory counts are run cases, with shared contract
  registrations counted on the contract rows and one-off contract-module cases
  on the invoking host row where that row reports them.
- This audit records test inventory and migration status; it changes no
  production code. Migration slices may edit tests while preserving every
  observable assertion, and the inventory counts are reconciled against the
  tree on each revision.
- Follow-up owners are named by task title and scope, not by board identifier.
  The board link is intentionally kept off the tracked file because tracked
  files must not carry board or process metadata.

## How to read the tables

The four boundary kinds come from [TESTING.md](TESTING.md):

- **Unit** — one behavior of one subject through its public interface, with no
  collaborators or with deterministic doubles whose behavior is irrelevant.
- **Collaboration** — the client side of a conversation with a collaborator
  replaced by a stub, expectation, spy, or lightweight implementation.
- **Contract** — the semantic behavior that clients rely on from a supplier,
  exercised against every implementation clients can receive.
- **Boundary** — a thin true external-boundary integration test at a real
  filesystem, process, database, network, clock, or platform boundary.

**Integrated** is not a fifth kind. In the tables it marks a test or cluster
that currently depends on several non-trivial behaviors and is therefore a
migration candidate. Many files mix kinds; the kind column reflects the
dominant purpose per group, and the note column calls out exceptions.

Test counts are declaration counts (facts plus theory declarations) for .NET and
run cases for the plugin, as noted above. A file with several test classes is
listed once and its groups are named in the group column.

## Summary

| Area | Files | Cases | Dominant kinds | Integrated clusters |
| --- | --- | --- | --- | --- |
| .NET tests | 63 | 2,090 | unit, collaboration, contract, thin boundary | 5 |
| Plugin tests | 35 | 1,263 (1,016 node + 247 JSX) | unit, collaboration, contract, thin boundary | 1 |

The .NET integrated-cluster figure counts the open register: A1, A3, A5, A6,
A8. The plugin figure counts A20. A13 is a deferred consolidation of
contract-classified tests and is not an integrated cluster.

The .NET suite is mostly healthy microtests, collaboration tests, contract
tests, and thin boundary tests. The remaining integrated coverage sits in
board lifecycle and delivery, and spans `LifecycleCoverageTests`,
`BoardSmokeTests`, `BehaviorTests`, and `DeliveryCoverageTests`; the register
below itemizes it. The plugin suite is mostly
focused collaboration and unit tests; the remaining integrated cluster is the
task detail render sweep and shell smokes in `gui.test.tsx`.

## Completed migrations

Each completed slice removed or shrank an integrated test and landed its
replacement. The assertions that remain at a real boundary are thin.

- **Engine multi-root (A11).** `MultiRootEngineTests` keeps one true-process
  boundary test, `OneEnginePingsEachRootWithoutRestart`, that asserts a ping and
  version for each root and one return to the first root. The status counts and
  cross-root routing are covered by
  `EngineTests.Host_RoutesStatusAndBoardTasksToTheirOwnRootEngines` and
  `EngineTests.Dispatch_Status_ReportsBoardCountsFromItsOwnRoot`; tool output,
  context, and top-level-root behavior are covered by the `Dispatch_Tool_*`,
  `Dispatch_Context_*`, and host routing tests.
- **Engine attachment round-trips (A15).** `EngineCoverageTests` no longer opens
  a board database for attachments. `EngineTests` collaboration tests
  (`Dispatch_AttachFile_*`, `Dispatch_Attachments_*`,
  `Dispatch_OpenAttachment_*`, `Dispatch_RemoveAttachment_*`, and
  `Dispatch_Show_*`) assert the decoded content, metadata, ids, and actor
  forwarded to the board port; `TaskCommandAdapter_*` and
  `DetailReadAdapter_*` contract tests pin the two thin adapters.
  `AttachmentFileStoreTests` keeps real filesystem byte storage as its boundary.
- **Plugin lifecycle composition (A16).** `server-boundary-lifecycle.test.ts`
  now has focused collaboration tests for surface registration, readiness
  logging through the injected pid and loading-log path, tool delegation through
  the session and engine ports with injected-clock timing, guard decisions
  (including normal tools for fleet agents), tick admission with persisted loop
  storage, cleanup, and unload refusal, plus the single composition smoke.
- **Plugin RPC and tool mega-tests (A17, A19).** Both files are split by method,
  outcome, and failure mode, and every original assertion survives in a focused
  test: RPC per-call outcomes in `server-boundary-rpc.test.ts`, and tool
  root-resolution and engine-failure outcomes in `server-boundary-tool.test.ts`.
- **Plugin tick decision policy (A18).** `loop-policy.ts` isolates the pure
  admission decision loop: attempt limit, carried and reset compaction failure,
  rotation-versus-compaction transitions, next-decision requests, and the
  maintenance compaction check. `loop-policy.test.ts` covers every branch with
  state-based unit tables. `server-boundary-tick.test.ts` converts the listed
  decision, rotation, archive, and lease scenarios into one-Act collaboration
  tests through fake ports. The real filesystem maintenance lease stays at the
  thin boundary, with adapter cases for exclusion, handoff, and failure
  semantics. The multi-instance orchestration tests are removed.
- **Plugin GUI helper aggregates (A21).** `gui-controller.test.ts` splits the
  header-line helpers (`countsLine`, `loadLine`, `tickLine`) and the delivery
  metadata field groups into separate tests. `ui-actions.test.ts` splits the
  refine test by field and abort path. The refine field-list test stays single
  because the field list itself is the behavior.
- **Plugin GUI bridge and registration (A20).** `gui.test.tsx` splits the IPC
  bridge wiring and surface registration into one-Act collaboration tests:
  bridge token provision, per-method forwarding including tick defaults, pause
  inbox clearing and failure logging, panel-list closed/open, and the command,
  menu item, and titlebar titles.
- **Plugin GUI setup actions, board render, and rules panel (A20, partial).**
  `gui.test.tsx` splits the setup action sweep and multi-region board render
  into one-Act collaboration tests over the fake shell, bridge, and dialog ports
  plus region-scoped render microtests for the header, lanes, card fields,
  loading states, and board controls. The rules panel render is split into
  empty, error/loading, and populated must/should field microtests; panel
  refresh/add/close/backdrop/archive/task-link actions and board rules
  open/refresh/add/archive are one-Act collaboration tests. Board task-detail
  link navigation, trail return, refresh, close, and task-action flows are also
  one-Act collaboration tests. The task-detail render sweep and remaining shell
  smokes stay under A20.
- **Attachment board round-trips (A14).** `AttachmentTests` drives board
  attach/list/open/remove through `RecordingAttachmentStore`, one behavior per
  command; restart and schema-upgrade cases remain real database and filesystem
  boundary tests.
- **Board smoke duplicates (A2).** `BoardSmokeTests` keeps only the
  initialize-to-status customer smoke (A1); the five duplicated lifecycle flows
  are removed. Dependency readiness, capacity admission, backlog promotion, and
  review rework stay covered by their focused tests, and
  `BoardQueryCoverageTests.ReadAdapterShowReturnsExactlyTheDirectChildren` is
  the read-model contract test for the direct-children projection.
- **Sync Now orchestration cluster (A12).** The seven integrated `Now*` flows in
  `SyncCoverageTests` are replaced by a state-based `SyncRules` unit table
  covering baseline presence, conflict reasons, export eligibility and ordering,
  case-insensitive provider matching, and hash column mapping and defaults, plus
  one-Act collaboration tests that assert persisted sync store state for
  import-mode skip and warnings, export-new eligibility, stale-link marking,
  merged-delivery remote-done pull, conflict detection, cancelled-task export,
  linked-task mapped-status export, and baseline persistence. A read-model
  conflict test covers remote-done without delivery. The six focused `Now*`
  guards and the provider CLI boundary remain.
- **Garbage collection (A10).** `IntegrationCoverageTests` no longer drives
  `GarbageCollect` through seven integrated flows. Eight state-based unit cases
  pin the pure `GcPlanner` decision table: clean removal, dirty skip, dirty with
  force, missing-directory clear, dry run, removal failure, task-deleted
  tolerance, and conventional branch fallback. One collaboration Act asserts
  the exact git and filesystem port messages and clear effects, and one thin
  real-git boundary test proves worktree and branch removal adapter semantics.
- **Submit lifecycle cluster (A4).** The two integrated `Submit*` flows in
  `LifecycleCoverageTests` are replaced by a pure `SubmitRules` decision helper
  covering every guard and branch (not Doing, missing worktree directory,
  failed status, dirty status, head mismatch, matching or blank supplied head,
  empty actual head, and no-worktree head presence), a state-based
  `SubmitRulesTests` unit table for every code, message, and trimming branch,
  two one-Act collaboration tests over fake git and filesystem ports (a clean
  submit persists `Review`, the head, the cleared owner-session-lease, and the
  `submitted` event; a rejected submit leaves state and events unchanged), and
  one thin true-boundary real-git test that rejects a dirty temporary worktree.
  The old multi-outcome integrated Submit tests are removed.
- **Finish-guard decisions (A1/A5 partial).** `LifecycleCoverageTests` no longer
  drives the finish guards through four multi-Act flows. A pure `FinishRules`
  helper owns the status, delivery/no-diff, approval/degraded-review,
  verification, force/trivial-risk, clean-worktree, and moved-head decisions;
  an eight-declaration state-based `FinishRulesTests` table pins every code and
  message, one-Act board collaboration tests cover each guard and the
  degraded, verified, and forced outcomes, and thin real-git boundary tests
  keep dirty, moved, and no-HEAD worktree behavior. A1 still needs the
  claim-through-worktree collaboration; A5 still needs the review/verification
  and archive splits.
- **Conflict-resolver cluster (A9).** `IntegrationCoverageTests` no longer
  drives conflict handling through broad integrated flows. A pure
  `ConflictResolverFactory` builds the exact resolver task request (title, body,
  acceptance, touches, size, risk, priority, parent, readiness, actor), the
  merge-conflict blocked reason, the task and parent branch fallbacks, the
  conflict-blocked parent predicate, and the parent-completion decision;
  state-based unit tables pin every branch and exact output. Conflict reporting
  and resolver creation are one-Act fake-git collaboration tests through the
  board store, with separate one-Act tests for listed and unknown conflict
  files; parent completion, parent-branch fallback, failed merge-base, empty
  sha, and non-conflict-parent preservation are one-Act collaboration tests.
  The fake-git boundary collaboration behavior remains thin.
- **Real-git conflict and promote flow (A7).** The duplicate real-git conflict
  test in `IntegrationTests` is removed; conflict reporting and resolver
  creation stay covered by the fake-git collaboration tests in
  `IntegrationCoverageTests` and the `ConflictResolverFactory` unit tables.
  `IntegrationTests` keeps the two thin real-git dirty-promotion boundary tests,
  `UnrelatedDirtyFilesDoNotBlockPromotion` and
  `OverlappingDirtyFilesBlockPromotionWithoutDataLoss`.

## Open migration register

Each entry below is still open. It is classified as integrated coverage under
R-0003: a migration candidate, not a fifth boundary kind, whose replacement
slices are state-based unit, collaboration, and contract tests. Each entry
names the coupled non-trivial behaviors, the replacement coverage that already
exists, the smallest replacement slice, and the owning follow-up. A1, A3, A5,
A6, A8 depend on the five C# port slices; A20 has its seams and its remaining
slice is in progress. A1 and A5 have partial slices landed: the pure finish
guards and their unit, collaboration, and thin boundary replacements.

| Item | Prerequisite | State |
| --- | --- | --- |
| A1, A3, A5, A6, A8 | *Complete the git port and remove static git access*; *Extract board store port and move board construction to composition roots*; *Add a process port for quota, delivery, and sync*; *Add a filesystem port for file-backed Core state*; *Unify the clock port and remove remaining singleton defaults* | git, store, process, and filesystem ports landed; clock port in progress; A1/A5 finish-guard slices landed, remaining migrations open |
| A20 | *Extract plugin engine process, clock, and environment ports*; *Extract plugin filesystem ports for loading log and version lookup*; *Extract plugin server, session-state, and loop ports* | landed; migration remaining |

The port chain runs in order: the git, store, and process ports are landed;
*Add a filesystem port for file-backed Core state* is landed; *Unify the clock
port and remove remaining singleton defaults* is in progress. The filesystem and
clock ports depend on the process port. The umbrella migration stays open: five
items still wait on the remaining C# port slices, and the remaining plugin
cluster has its seams and its remaining slice is in progress.

### A1 (partial) — `BoardSmokeTests.CanInitializeClaimSubmitReviewAndFinish`

- Coupled behaviors: store initialization and schema creation, task addition,
  claim and worktree provisioning, submit head validation, review recording,
  finish policy, and status aggregation.
- Existing replacement: `FleetInitializerCoverageTests` (initialization),
  `FleetBoardCoverageTests` (add/claim state), `BoardReviewTests` (review
  state), `BoardRendererCoverageTests` (status rendering), the
  `SubmitRulesTests` unit table plus submit collaboration and boundary tests,
  and the `FinishRulesTests` unit table plus one-Act finish collaboration and
  thin real-git worktree boundary tests.
- Smallest slice: a collaboration test for claim through an injected worktree
  and git port. Keep one initialize-to-status customer smoke.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*; prerequisite: *Add a process port for quota, delivery, and
  sync* (landed), with the filesystem port landed and the clock port in
  progress; see the register table.

### A3 — `LifecycleCoverageTests` claim cluster (`ClaimNext*`, `ClaimTask*`)

- Tests: the thirteen `ClaimNext*` integrated flows; the three `ClaimTask*`
  cases (requested lease, cancelled dependency, active dependency) are
  collaboration-classified and stay.
- Coupled behaviors: backlog promotion by acceptance, fixed and automatic
  capacity, retry and lease accounting, worktree provisioning, and event
  logging.
- Existing replacement: `FleetCapacityTests`, `CapacityTests`,
  `FleetBoardCoverageTests` claim state.
- Smallest slice: a pure claim-eligibility unit over a board snapshot, plus a
  collaboration test that verifies the claim command sends provision and lease
  messages through injected ports. Keep one real-git claim adapter test.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*; prerequisite: *Add a process port for quota, delivery, and
  sync* — the git, store, process, and filesystem ports have landed, and the
  clock port depends on the process port.

### A5 (partial) — `LifecycleCoverageTests` review/finish cluster (`Finish*`, review,
verification, archive)

- Tests: the finish-policy unit table (8 declarations), the 23 `Finish*`
  declarations, `RecordReview*`, `RecordVerification*`, and
  `ArchiveSucceedsAfterANoDiffFinish` (a no-diff finish followed by an archive
  assertion).
- Coupled behaviors: review verdicts, verification results, finish policy
  (delivery merged, no-diff, force, degraded review), archive and recovery, and
  lease handling. Finish policy is now isolated in `FinishRules`; review and
  verification state flows remain integrated.
- Existing replacement: `BoardReviewTests` covers review scheduling and
  archive/restore rules; `DeliveryTests` covers delivery state. The
  `FinishRulesTests` unit table pins every finish guard and message, one-Act
  board collaboration tests cover the guard wiring and the degraded, verified,
  and forced outcomes, and thin real-git tests keep dirty, moved, and no-HEAD
  worktree behavior.
- Smallest remaining slice: split the review and verification state flows into
  pure decision unit tables plus one-Act collaboration tests, then keep the
  archive/no-diff collaboration.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*; prerequisite: *Add a process port for quota, delivery, and
  sync* (landed), with the git and store ports and the shared contract suites
  (landed); see the register table.

### A6 — `BehaviorTests` lifecycle flows

- Tests: `BlockedReviewCanBeReworkedAndFinished`,
  `RefineCanRenameTaskWithoutPromotingIt`, `ObsoleteWorkIsCancelledNotBlocked`,
  verify head, parallel claims, partial and stale worktrees, claim rescan,
  worktree path rejection, plus quota/cache units.
- Coupled behaviors: claim/lease, worktree provisioning and recovery, git
  state, review and verify policy, and quota selection.
- Existing replacement: `FleetBoardCoverageTests`, `LifecycleCoverageTests`
  (itself a target), and the quota units in `FleetCapacityTests`.
- Smallest slice: worktree-recovery and stale-worktree decision units, a
  collaboration test for claim rescan through the worktree port, and keep one
  real-git stale-worktree smoke.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*; prerequisite: *Add a process port for quota, delivery, and
  sync* (landed) for worktree recovery, alongside the git and store ports; see
  the register table.

### A8 — `DeliveryCoverageTests` deliver, stacked-delivery, merge, and refresh clusters

- Tests: the `Deliver*` group (86 declarations); the multi-outcome
  `MergeDelivery*` cases (26 declarations), including
  `MergeDeliveryRetargetsDeliveredChildToConfiguredBase`,
  `MergeDeliveryRecordsChildRetargetFailuresWithoutFailingTheMerge`,
  `MergeDeliveryRefreshesAnExternallyClosedStackParentBeforeTheMergeGuard`, and
  `MergeDeliveryFailsWhenTheStackParentRefreshFails`; and the `RefreshDelivery*`
  cases (49 declarations), whose multi-outcome provider-mapping, persistence,
  and stack-retarget scenarios remain, including
  `RefreshDeliveryGithubCollectsChecksAndReviews`,
  `RefreshDeliveryGithubPreservesAFleetReviewAtTheSameHead`,
  `RefreshDeliveryRetargetsAStackedChildAfterItsParentMerges`, and
  `RefreshDeliveryKeepsTheStackWhenTheRetargetProviderEditFails`.
- Coupled behaviors: delivery-base and stack-order selection, delivery state
  persistence, provider command composition, rebase and retarget planning,
  review/merge state; for merge, the merge guard, squash-subject rewriting,
  child retarget/rebase, failure recording, and finish policy; for refresh,
  provider check/review collection, fleet-review preservation, base-branch
  resolution, stack-parent retarget after the parent merges, and record
  persistence.
- Existing replacement: `DeliveryTests` covers commit messages, base/stack
  order, and state round-trip; `FakeDeliveryProcess` collaboration exists for
  the process port; `SystemDeliveryProcessAdaptsGitAndProviderCommands` is the
  adapter contract; `RecordDeliveryReview*` and `DeliveryStore*` cover record
  validation and persistence.
- Smallest slice: pure retarget and stack-planner units (extend the existing
  base/stack-order tests), a merge-policy unit table over a delivery record and
  remote state (one row per guard and outcome), and a refresh-mapping unit table
  over provider payloads (checks, reviews, base resolution) before any provider
  process runs. Then a collaboration test for `Deliver`, `MergeDelivery`, and
  `RefreshDelivery` through the fake process plus an in-memory store. Keep the
  system adapter contract and one real-git retarget.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*; prerequisite: *Add reusable contract-test suites and
  crash-test doubles for shared ports* (landed), *Add a process port for quota,
  delivery, and sync* (landed), with the git and store ports landed; see the
  register table.

### A20 — Plugin render/wiring tests

- Tests: `gui.test.tsx` task detail render sweep and remaining shell smokes;
  bridge wiring, surface registration, the setup action sweep, board render,
  rules panel render/actions, and board rules/task-detail interactions are
  migrated to one-Act collaboration tests and region-scoped render microtests
  (see Completed migrations). The `tui.test.tsx` populated-panel render is split
  into region-scoped microtests.
- Coupled behaviors: the remaining task detail render sweep, and rendered
  regions in the remaining GUI shell smokes.
- Existing replacement: `gui-ipc`, `gui-controller`, `tui-view`, `tui-panel`,
  `tui.test.tsx` region-scoped render and interaction wiring, the `gui.test.tsx`
  bridge and registration collaboration tests, and the split `gui.test.tsx`
  setup-action collaboration, board render, board interaction, rules panel, and
  board task-detail interaction tests cover the individual behaviors.
- Smallest slice: region-scoped render microtests for the remaining task detail
  GUI render, and one shell smoke per surface.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*; prerequisites: *Extract plugin engine process, clock, and
  environment ports*, *Extract plugin filesystem ports for loading log and
  version lookup*, and *Extract plugin server, session-state, and loop ports*
  (all landed; the migration itself remains).

## Deferred consolidation

- **A13 — `EngineTests.BoardAdapter_*` (39 tests).** These are per-member
  forwarding tests over a real SQLite board and are contract-classified, not
  integrated. Collapsing them behind one board-port contract suite is a
  de-duplication slice, not a migration blocker, and no prerequisite remains.

## .NET inventory

Counts are `[Fact]` plus `[Theory]` declarations per file, measured with
`rg -c '^\s*\[(Fact|Theory)'`; `dotnet test --list-tests` expands the theories
and contract subclasses into the 2,090 cases in the summary.

| File | Group / class | Count | Kind(s) | Note |
| --- | --- | --- | --- | --- |
| `AgentPromptTests.cs` | prompt content contract; install script | 10 | Contract / Boundary | Five prompt-boundary declarations plus five install-script boundary runs against a temporary home: prompt linking, staging and backup location outside plugin discovery, copy-failure and swap-failure restore/cleanup, and startup stale-staging sweep. |
| `AllocationTests.cs` | allocation and disposal guards | 3 | Unit | Path sampling, bounded output, touch globs, dispose. |
| `ArchitectureGuardrailTests.cs` | CQRS dependency-direction guard | 12 | Contract | Reads production types and pins handler dependencies to query, command, and coordination ports. |
| `ArchitectureTests.cs` | project graph and DIP guards | 11 | Contract | Project references, static state, singleton allowlist, sealed classes, the git port wiring, and the wall-clock adapter path pin. |
| `AttachmentFileStoreTests.cs` | filesystem adapter | 53 | Boundary | Real temporary filesystem: symlinks, oversize, integrity. Keep thin. |
| `AttachmentTests.cs` | validation; board commands; restart and upgrade | 60 | Unit / Collaboration / Boundary | Validation helpers are unit; attach/list/open/remove and cleanup run through a recording store (collaboration); restart and legacy-schema upgrade use a real database and filesystem (boundary). |
| `BehaviorTests.cs` | lifecycle flows; status/list read models; quota and cache | 17 | Integrated / Unit | Eleven integrated lifecycle flows (A6), including refine-without-promotion and cancelled-not-blocked; three status/list read-model units; three quota/cache units. |
| `BoardCommandCoverageTests.cs` | board write command slice | 36 | Collaboration / Contract / Unit | Recording write port plus the real write adapter; read-only port shape units. |
| `BoardQueryCoverageTests.cs` | board read query slice | 21 | Collaboration / Contract / Unit | Fake read port plus the real read adapter, including the exact direct-children projection; read-only port shape units. |
| `BoardRendererCoverageTests.cs` | text/markdown/html render | 10 | Unit | Board as fixture only. |
| `BoardReviewTests.cs` (`BoardReviewAndArchiveTests`) | review schedule, archive/restore | 4 | Unit | File store as fixture. |
| `BoardSmokeTests.cs` | board lifecycle smoke | 1 | Integrated | A1 initialize-to-status customer smoke. |
| `BoardStoreTests.cs` | store, probe, source, status source | 11 | Unit / Boundary | Real SQLite and temporary roots; status source read-port collaboration. |
| `BoardSyncTests.cs` | plan/import/export/conflict | 16 | Collaboration | Fake kanban provider plus sync store. Focused. |
| `CapacityTests.cs` | capacity arithmetic | 7 | Unit | Weights, auto capacity, disk pause, unknown facts. |
| `CliDispatchCoverageTests.cs` | CLI dispatch read/write split | 4 | Collaboration / Contract | Recording query and command ports plus the real composition root. |
| `CliTests.cs` | parser, dispatch, adapters | 96 | Unit / Collaboration / Boundary | Parser and rendering units; command-to-port collaborations with fakes; five real `System*` and adapter boundary tests. |
| `Contracts/*.cs` | shared board-port contract suites | 17 | Contract / Boundary | Four suites that run the same cases against each real adapter and its fake or crash-test double; 31 observed cases. |
| `CoreHelpersCoverageTests.cs` | root, config, initializer, design factory, file stores | 63 | Unit / Collaboration / Boundary | Root helpers, config loading, initialization through real fixtures, EF design factory, and the file-backed archives and review stores. |
| `DaemonDispatchCoverageTests.cs` | daemon dispatch read/write split | 5 | Collaboration / Contract | Recording board and tick ports plus the real status query adapter, including `BoardStatusSourceKeepsPauseStateFromQueryResult`. |
| `DaemonTests.cs` | dispatch, parse, heartbeat, adapters | 107 | Unit / Collaboration / Boundary | Request handling and parsing units; fake process, filesystem, clock, signals, and tick runner; real environment, clock, filesystem, signal, process, handle, and store adapters. |
| `DeliveryCoverageTests.cs` | delivery store; adapter; deliver, merge, refresh | 176 | Unit / Collaboration / Integrated | Delivery store units and thin adapter cases; `Deliver*` is 86 declarations, `MergeDelivery*` 26, `RefreshDelivery*` 49, and `RecordDelivery*` 7, with the multi-outcome cases in A8. |
| `DeliveryQueryCoverageTests.cs` | delivery read and command split | 20 | Unit / Collaboration / Contract | Read-only port shape, recording handlers, and the real delivery adapter. |
| `DeliveryTests.cs` | commit message, base/stack order, state | 29 | Unit / Boundary | Subject and reference formatting, pure ordering, state round-trip, and thin real-git subject extraction. |
| `EngineCoverageTests.cs` | pause, resume, status, loop, ticker | 7 | Unit | Loop preflight and pause state. |
| `EngineCqrsCoverageTests.cs` | engine dispatch read/write split | 4 | Collaboration / Contract | Recording query and command ports plus the real composition root. |
| `EngineTests.cs` | host, dispatch, adapters | 322 | Unit / Collaboration / Contract / Boundary | `Host_*` 19, `Dispatch_*` 191, `BoardAdapter_*` 39, the thin attachment and detail adapters 5, `ProgramMain*` 3, and 65 remaining adapter contract and boundary cases. |
| `EngineVisibilityTests.cs` | engine field visibility | 2 | Unit | Fields omitted until populated. |
| `FileSystemPortTests.cs` | filesystem port slice: adapter, collaborators, and guard | 23 | Contract / Collaboration / Unit | Ten real-filesystem adapter contract cases for `SystemFleetFileSystem`; eleven collaboration cases drive the ticker, the loop, a board query, the board integration path, config save/load, quota probe, board probe, attachment write/read, and delivery write through `RecordingFileSystem`; two state-based unit guards pin the file-backed stores and prove the guard rejects direct filesystem calls. |
| `FleetBoardCoverageTests.cs` | board write/read | 34 | Unit | Add/update/refine/dependencies/list/get on a real SQLite fixture. |
| `FleetCapacityTests.cs` | capacity decisions; real OS facts | 35 | Unit / Boundary | Thirty-four pure decisions plus `DetectMapsRealMemoryAndDriveFreeSpace`. |
| `FleetConfigTests.cs` | config load/defaults/round-trip | 2 | Unit | No model identifiers. |
| `FleetDbContextSentinelTests.cs` | EF model mapping | 1 | Contract | Sentinel raw insert verifies the mapping. |
| `FleetLoopTests.cs` | loop decisions, pause, backoff, rotation | 9 | Unit | Temporary pause/state files as fixture. |
| `FleetPostmortemsCoverageTests.cs` | postmortem store | 9 | Unit | Persistence and missing-record behavior. |
| `FleetQuotaCoverageTests.cs` | quota decisions | 15 | Unit / Collaboration | Includes fake process probes. |
| `FleetRulesCoverageTests.cs` | rule store | 9 | Unit | Add/list/scope/archive/corrupt file. |
| `FleetSyncModelsTests.cs` | sync models | 8 | Unit | Serialization and mapping. |
| `FleetSyncStoreTests.cs` | sync store | 14 | Unit | Real file fixture. |
| `FleetValuesTests.cs` | value objects | 19 | Unit | Pure. |
| `GitPortTests.cs` | injected git port and real adapter | 21 | Collaboration / Contract | Board, capacity, and board-source graphs use the injected port; the real adapter runs against a temporary repository. |
| `IntegrationCoverageTests.cs` | planning, resolver, GC planner | 52 | Collaboration / Unit / Boundary | Thirty-one `Integrate*` planning collaboration declarations with fake git, five one-Act `MergeOne*` collaboration declarations, six pure conflict-resolver factory unit tables, eight pure GC-planner units, one GC collaboration Act, and one thin real-git GC boundary case; 31 + 5 + 6 + 8 + 1 + 1 = 52. |
| `IntegrationTests.cs` | dirty-promotion boundary | 2 | Boundary | Thin real-git boundary tests: unrelated dirty files and overlapping dirty files. Keep thin. |
| `LifecycleCoverageTests.cs` | claim, submit, finish, review, projections | 79 | Integrated / Collaboration / Unit / Boundary | `ClaimNext*` 14 (13 integrated in A3 plus the fixed-capacity admission collaboration), `ClaimTask*` 3 collaborations, `SubmitRulesTests` unit table 5 (submit guards and head branches), two `Submit*` collaboration tests and one thin real-git dirty-worktree boundary test, `FinishRulesTests` unit table 8 (finish guards and exact codes/messages), `Finish*` 23 (11 one-Act finish-guard and outcome collaboration/boundary tests plus the retained no-diff, projection, and refusal collaboration set; A5 partial), and review/verification/archive, status/list projections, recovery, and lifecycle guards. |
| `LoopCoverageTests.cs` | loop decisions, ports, real files | 43 | Unit / Collaboration / Boundary | Clock, pause, decide, backoff, and status units; session and process-port collaborations; real pause/lease files and legacy producer spawn. |
| `MetricsCoverageTests.cs` | stats aggregation | 4 | Unit | Real SQLite fixture. |
| `MultiRootEngineTests.cs` | multi-root engine process | 1 | Boundary | Real engine process; asserts a ping/version for each root only. Keep thin. |
| `NullableConfigurationTests.cs` | nullable reference type guard | 26 | Contract | Reads build files, source, and editorconfig so the setting cannot regress. |
| `PersistenceCoverageTests.cs` | schema, model, round-trips, upgrade, models | 23 | Boundary / Unit | EF/SQLite boundary plus model serialization units. |
| `PostmortemTests.cs` | postmortem store | 2 | Unit | Add/update/close, missing record. |
| `ProcessRunnerTests.cs` | process adapter | 23 | Boundary | Real commands, streams, timeout/kill, truncation, shell, path lookup. Keep thin. |
| `PublicDeliveryTests.cs` | redaction and section structure | 21 | Unit / Contract | No real provider or model values. |
| `QuotaVisibilityTests.cs` | quota visibility | 2 | Unit | Serialization. |
| `RuleReviewTests.cs` | rule review store | 2 | Unit | Persistence. |
| `RuleTests.cs` | rule store | 2 | Unit | Persistence and corrupt file. |
| `SyncCommandCoverageTests.cs` | sync read and command split | 9 | Unit / Collaboration / Boundary | Read-only port shape, recording stores and providers, real file-backed write store. |
| `SyncCoverageTests.cs` | plan, status, enable; `SyncRules` units; `Now*` collaboration | 37 | Unit / Collaboration | `Plan*`, `Enable*`, and `Status*` 15; `SyncRulesTests` unit table 7 (baseline, conflicts, export eligibility and ordering, provider match, hashes); one-Act `Now*` collaboration tests 8 asserting persisted store state; six focused `Now*` guards; the disable event. |
| `SyncProvidersCoverageTests.cs` | provider selection, CLI arguments, parsing | 70 | Unit / Collaboration / Boundary | Sixty-nine fake-CLI, git, and clock cases plus `SystemPortsDelegateToRealProcesses`. |
| `TestClock.cs` | deterministic clock helper | 1 | Unit | State-based unit pinning that the fixed test clock advances by the slept duration; the clock is support for deadline loops. |
| `TickerTests.cs` | file lease | 3 | Boundary | Exclusive, takeover, stale. Keep thin. |

## Plugin inventory

Counts are run cases. One-off tests declared in a contract module are counted on
the invoking host row; the `engine.test.ts` (4) and `loading-log.test.ts` (7)
rows reflect that, so they report 45 (41 own plus 4) and 14 (7 own plus 7),
while their contract rows hold the 42 and 44 shared registrations. Where the
host row reports only its own tests, the module one-offs stay on the contract
row: `session-client.ts` reports 56 including its 12 one-off failure contracts,
and `server-boundary-lifecycle.test.ts` reports only its own 16. Each case is
counted once.

| File | Group / describe | Count | Kind(s) | Note |
| --- | --- | --- | --- | --- |
| `contracts/engine-ports.ts` | clock, ids, environment, and process port contracts (run via `engine.test.ts`) | 42 | Contract / Boundary | Real clock and environment; thin real-process cwd, env, stdin, and exit checks. |
| `contracts/filesystem.ts` | filesystem adapter contracts (run via `loading-log.test.ts`) | 44 | Contract / Boundary | Real temporary filesystem; the in-memory fake is support, not a contract subject. |
| `contracts/session-client.ts` | session-client and id adapter contracts (run via `server-boundary-lifecycle.test.ts`) | 56 | Contract | Fake session host; host failures reach the caller. The 12 failure contracts are one-off tests declared in this module and included in this count. |
| `attachments-ui-actions.test.ts` | attachment model and commands | 52 | Unit / Collaboration | Model derivation units and command collaborations through fake ports. |
| `attachments.test.ts` | attachment tool contract | 6 | Contract | Narrow inputs and typed RPC through a fake engine. |
| `attachments-ui.test.tsx` | GUI attachment ports, board wiring, picker, detail | 64 | Collaboration / Unit / Boundary | Shell host and call-port doubles; browser picker state machine; render assertions are unit and the local reader group uses a real temporary file. |
| `boundary-guard.test.ts` | source-module classification guard | 13 | Contract | Shared manifest, list overlap, and the exported ESLint rule against look-alike specifiers. |
| `coverage-merge.test.ts` | coverage merge and gate | 8 | Unit | Merge precedence, missing file, threshold. |
| `engine-ensure.test.ts` | engine ensure/restart | 5 | Collaboration | Version/protocol mismatch, restart, incompatibility. |
| `engine.test.ts` | process port and JSON-RPC client | 45 | Collaboration / Contract | Fake child, stream, spawner; real filesystem for candidate resolution. Includes four one-off tests declared in the engine-port contract module; the shared contract suite registrations are counted on the contract row. |
| `fleet-guard.test.ts` | command guard | 9 | Unit | Direct, absolute, wrapped commands; depth; identity. |
| `fleet-state.test.ts` | board error classification | 5 | Unit | Missing board and error states. |
| `gui-board.test.ts` | lanes, spinner, navigation, reset | 9 | Unit | Pure helpers. |
| `gui-controller.test.ts` | controller helpers, detail, refresh, rules, setup | 76 | Unit / Collaboration | Fake ports; header-line and delivery-metadata tests are split by helper and field group. |
| `gui-ipc.test.ts` | IPC bridge and schema | 12 | Collaboration / Contract | Injected HTTP and timer port; schema validation. |
| `gui.test.tsx` | GUI shell | 111 | Collaboration / Unit / Integrated | Bridge wiring and panel/command/menu/titlebar registration, setup actions, board render, rules panel render/actions, and board rules/task-detail interactions are split into one-Act collaboration and region-scoped render microtests; the remaining task detail render sweep and shell smokes are integrated (A20). |
| `harness.test.tsx` | harness verification | 1 | Unit | Solid/DOM test harness. |
| `loading-log.test.ts` | JSONL append/rotate/redaction | 14 | Boundary / Unit | Real filesystem and sanitization units. Includes seven one-off tests declared in the filesystem contract module; the shared contract suite registrations are counted on the contract row. |
| `loop-policy.test.ts` | tick decision state, attempt limit, compaction carry/reset, rotation transitions | 7 | Unit | State-based unit tables for the pure tick policy; no collaborators. |
| `loop-session.test.ts` | session migration, parent selection, eligibility | 50 | Unit / Collaboration | Fake session operations. |
| `plugin-version.test.ts` | package metadata and version formatting | 9 | Unit / Contract | No model identifiers. |
| `rpc.test.ts` | RPC wire schema | 6 | Contract | Methods, required/closed fields, replies. |
| `server-boundary-lifecycle.test.ts` | registration, tool delegation, guard, readiness, tick admission, cleanup, composition | 16 | Collaboration | One behavior per surface, including both guard allow paths; the single composition smoke stays. The imported shared contract suite is counted on the contract row. |
| `server-boundary-rpc.test.ts` | per-method and per-outcome RPC | 23 | Collaboration | Ping, ensure, call log/board/list/counts/status, pause/resume, and loop outcomes. |
| `server-boundary-tick.test.ts` | preflight, pause, compaction, rotation, errors, timer, lease | 91 | Collaboration / Boundary | Listed decision, rotation, archive, and lease-wiring scenarios are one-Act collaboration tests through fake ports; real filesystem maintenance lease adapter cases are thin boundary tests. |
| `server-boundary-tool.test.ts` | root resolution, engine failures, ticker, pause, tick | 17 | Collaboration | One test per failure mode plus focused tick and pause tests. |
| `server-boundary.test.ts` | RPC/tool read-write separation | 79 | Contract / Collaboration | Classifies each RPC method and proves query tools mutate no board or session state. |
| `tui-controller.test.ts` | dialog tracker, route, dispatch, action API | 58 | Unit / Collaboration | Fake ports. |
| `tui-format.test.ts` | clamp, bars, sparkline, percent, time, truncate | 20 | Unit | Pure formatting. |
| `tui-keys.test.ts` | command keys | 37 | Collaboration | Fake actions. |
| `tui-panel.test.ts` | panel actions, selection, scroll | 12 | Unit / Collaboration | Focused. |
| `tui-parity.test.ts` | cross-surface parity | 8 | Contract | Shared format and model behavior. |
| `tui-view.test.ts` | header, pause, tick, capacity, detail, footer | 76 | Unit | View models. |
| `tui.test.tsx` | board shell, detail, interaction wiring, host wiring | 71 | Unit / Collaboration / Integrated | The populated-panel render is split into region-scoped microtests; A20 remains open for the remaining GUI task detail render sweep and shell smoke pieces. |
| `ui-actions.test.ts` | task actions, menus, rules | 51 | Unit / Collaboration | Fake action API; refine tests split by field and abort path. |
| `ui-model.test.ts` | detail, delivery, sync, loop, quota, stats | 50 | Unit | View models. |
| `ui-parity.test.ts` | command registry, sync fields, detail sections | 6 | Contract | Cross-surface parity. |
| `version-label.test.ts` | placeholders, trim, zero | 4 | Unit | Pure formatting. |
| `setup.ts` | test setup | — | Infrastructure | Not a test. |
| `support/server-boundary.ts` | shared support | — | Infrastructure | Fake ports and host helpers. |

## Prioritized migration plan

The order is chosen so that each slice adds focused coverage before any
integrated test is reduced. Each slice must keep the full coverage gates green.
Only the open items remain here.

### P0 — board lifecycle, delivery, and sync

1. A1, A3, A5, A6, A8: claim, finish, worktree recovery, and delivery units
   plus collaboration tests through the ported seams; keep two or three real-git
   adapter tests. The git, store, process, and filesystem ports are in place;
   the clock port follows them.

### P1 — plugin and GUI

2. A20 (partial): region-scoped render microtests for the remaining task
   detail GUI render and one shell smoke per surface; bridge/registration
   collaboration tests, setup-action/board-render splits, and the rules-panel
   render/action split are landed.

### P2 — consolidation

3. A13: the board port contract suite replaces the per-member adapter
   forwarding cluster.

### Sequencing constraints

- The C# port slices have landed the git, store, process, and filesystem ports.
  The clock port remains; it depends on the process port, and A1, A3, A5, A6,
  A8 wait on that chain.
- The three plugin port slices have landed, so A20 has its seams.
- The contract-suite task has landed, so A8 and A13 have contract-backed
  doubles.

## Coverage preservation (R-0001)

Coverage is enforced at 100% line, branch, method, statement, function, and
line as applicable, for the .NET assemblies and the plugin. Migration must not
lower it.

Protocol for every slice:

1. Write the replacement unit, collaboration, or contract tests first.
2. Run the full gates and confirm the replacement exercises the same lines and
   branches the integrated test exercised:

   ```sh
   dotnet restore --locked-mode
   dotnet build OcFleet.slnx -c Release --no-restore
   dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-build \
     --collect:"XPlat Code Coverage" \
     --results-directory artifacts/coverage
   python3 scripts/check_dotnet_coverage.py artifacts/coverage
   ```

   ```sh
   cd plugin
   npm run typecheck
   npm run lint
   npm run format:check
   npm run test:coverage
   npm run test:jsx
   npm run build:gui
   ```

3. Only then delete or shrink the integrated test.
4. No coverage exclusion, ignore pragma, lowered threshold, or skipped test may
   be introduced to make a migration pass. If coverage drops, the replacement
   slice is incomplete.
5. If the production seam a replacement needs does not exist, land the
   prerequisite port task first; do not keep the integrated test as the design.

Metric coverage is a floor, not behavior coverage. A slice is done only when
each claimed behavior also has its own assertion.

## Follow-up ownership map

| Owner (task title) | Scope | State |
| --- | --- | --- |
| *Migrate remaining integrated tests to unit, collaboration, and contract tests* | Executes the open A1, A3, A5, A6, A8, and A20 slices in the priority order above. | Umbrella; thirteen completed migrations cover fourteen items (A2, A4, A7, A9, A10, A11, A12, A14, A15, A16, A17, A18, A19, A21), and the A1/A5 finish-guard slice is partial. |
| *Complete the git port and remove static git access* | Provides the injectable git seam needed by P0. | Landed. |
| *Extract board store port and move board construction to composition roots* | Provides the board store seam and composition roots needed by P0. | Landed. |
| *Add a process port for quota, delivery, and sync* | Provides the process seam needed by P0. | Landed. |
| *Add a filesystem port for file-backed Core state* | Provides the file-backed Core seam needed by P0. | Landed. |
| *Unify the clock port and remove remaining singleton defaults* | Provides the clock seam needed by P0. | In progress. |
| *Extract plugin engine process, clock, and environment ports* | Provides the injectable plugin process and environment seams needed by P1. | Landed. |
| *Extract plugin filesystem ports for loading log and version lookup* | Provides the injectable plugin filesystem seam needed by P1. | Landed. |
| *Extract plugin server, session-state, and loop ports* | Provides the injectable plugin session and loop seams needed by P1. | Landed. |
| *Add reusable contract-test suites and crash-test doubles for shared ports* | Backs collaboration doubles with contract tests; enables A8 and A13. | Landed. |
| *Add DIP and test-boundary architecture guardrails* | Prevents new integrated tests from entering CI. | Landed. |
| *Extract board read models and query handlers* | Supplies the read-side projections used by A12. | Landed; A12 migrated. |

One row remains: *Unify the clock port and remove remaining singleton defaults*,
in progress, and it depends on the landed process port.

The board holds the dependency edges and identifiers for these owners. They are
omitted here deliberately so that this tracked file stays free of board
metadata.

## Maintenance

- Re-run the inventory when a test file or shared contract group is added,
  removed, or split.
- Every new test group, including a shared contract group under
  `plugin/test/contracts/`, must be classified here in the same pull request
  that adds it, listed against the suite that invokes it.
- An integrated test that gains a replacement moves from the register to a
  short retained-boundary note; do not leave a stale entry.
- Retained boundary tests stay thin: adapter semantics only, never business
  logic. If a boundary test starts asserting our own policy, it becomes an
  integrated test and requires an entry in the register.

## Out of scope

This audit does not change production code, tests, coverage thresholds, or CI
configuration. Any behavior that a migration exposes as untestable without a
seam is recorded as a prerequisite above, not fixed here.
