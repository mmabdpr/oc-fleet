# Test audit: boundary-kind classification

This audit inventories every test file and test group under `tests/OcFleet.Tests`
and `plugin/test`, classifies each by the boundary kinds defined in
[TESTING.md](TESTING.md), and records a prioritized migration plan for tests
that are integrated in the sense used there: a test whose result depends on more
than one non-trivial behavior of our own code.

- Baseline: `dev` after the engine multi-root and attachment migration and the
  plugin lifecycle, RPC/tool, and GUI-helper splits recorded below.
- Scope: 57 .NET test files, the shared board-port contract suites under
  `tests/OcFleet.Tests/Contracts`, and 34 plugin test files, plus the plugin
  shared contract groups and setup/support files.
- Verification: the counts below are carried from a full green run on the
  baseline this register was written against; a documentation-only change does
  not re-measure them. `dotnet test` reported 1,880 cases; the plugin node
  suite reported 1,004 cases and the JSX suite 169 cases. Summary cases are run
  cases; inventory counts are declaration counts.
- This audit changes no production or test code. It is a documentation change
  only.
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

Test counts are declaration counts (facts plus theory declarations) or run
cases as noted. A file with several test classes is listed once and its groups
are named in the group column.

## Summary

| Area | Files | Cases | Dominant kinds | Integrated clusters |
| --- | --- | --- | --- | --- |
| .NET tests | 57 | 1,880 | unit, collaboration, contract, thin boundary | 10 |
| Plugin tests | 34 | 1,173 (1,004 node + 169 JSX) | unit, collaboration, contract, thin boundary | 2 |

The .NET suite is mostly healthy microtests, collaboration tests, contract
tests, and thin boundary tests. The remaining integrated coverage sits in
board lifecycle, integration planning, delivery, and sync, and spans
`LifecycleCoverageTests`, `BoardSmokeTests`, `BehaviorTests`, `IntegrationTests`,
`IntegrationCoverageTests`, `DeliveryCoverageTests`, and the `Now*` cluster in
`SyncCoverageTests`; the register below itemizes it. The plugin suite is mostly
focused collaboration and unit tests; the remaining integrated clusters are the
tick decision scenarios in `server-boundary-tick.test.ts` and the GUI/TUI render
and wiring tests.

## Completed migrations

Each completed slice removed or shrank an integrated test and landed its
replacement. The assertions that remain at a real boundary are thin.

- **Engine multi-root (A11).** `MultiRootEngineTests` keeps one true-process
  boundary test, `OneEnginePingsEachRootWithoutRestart`, that asserts a ping and
  version for each root and one return to the first root. The status counts,
  task lists, tool output, context, and top-level-root assertions moved to
  `EngineTests.Host_RoutesStatusAndBoardTasksToTheirOwnRootEngines` and
  `EngineTests.Dispatch_Status_ReportsBoardCountsFromItsOwnRoot`.
- **Engine attachment round-trips (A15).** `EngineCoverageTests` no longer opens
  a board database for attachments. `EngineTests` collaboration tests
  (`Dispatch_AttachFile_*`, `Dispatch_Attachments_*`,
  `Dispatch_OpenAttachment_*`, `Dispatch_RemoveAttachment_*`, and
  `Dispatch_Show_*`) assert the decoded content, metadata, ids, and actor
  forwarded to the board port; `TaskCommandAdapter_*` and
  `DetailReadAdapter_*` contract tests pin the two thin adapters.
  `AttachmentFileStoreTests` keeps real filesystem byte storage as its boundary.
- **Plugin lifecycle composition (A16).** `server-boundary-lifecycle.test.ts`
  now has one test per surface registration, tool delegation, guard decision,
  readiness announcement, tick admission, cleanup, and unload refusal, plus the
  single composition smoke.
- **Plugin RPC and tool mega-tests (A17, A19).** Both files are split by method,
  outcome, and failure mode, and every original assertion survives in a focused
  test: RPC per-call outcomes in `server-boundary-rpc.test.ts`, and tool
  root-resolution and engine-failure outcomes in `server-boundary-tool.test.ts`.
- **Plugin GUI helper aggregates (A21).** `gui-controller.test.ts` splits the
  header-line helpers (`countsLine`, `loadLine`, `tickLine`) and the delivery
  metadata field groups into separate tests. `ui-actions.test.ts` splits the
  refine test by field and abort path. The refine field-list test stays single
  because the field list itself is the behavior.
- **Attachment board round-trips (A14).** `AttachmentTests` drives board
  attach/list/open/remove through `RecordingAttachmentStore`, one behavior per
  command; restart and schema-upgrade cases remain real database and filesystem
  boundary tests.

## Open migration register

Each entry below is still open. It names the coupled non-trivial behaviors, the
replacement coverage that already exists, the smallest replacement slice, and
the owning follow-up. A1–A10 depend on the five C# port slices; A12, A18, and
A20 have their seams and are waiting for their own slice.

| Item | Prerequisite | State |
| --- | --- | --- |
| A1–A10 | *Complete the git port and remove static git access*; *Extract board store port and move board construction to composition roots*; *Add a process port for quota, delivery, and sync*; *Add a filesystem port for file-backed Core state*; *Unify the clock port and remove remaining singleton defaults* | git, store, and process ports landed; filesystem and clock ports pending |
| A12 | *Extract board read models and query handlers* | landed; migration remaining |
| A18, A20 | *Extract plugin engine process, clock, and environment ports*; *Extract plugin filesystem ports for loading log and version lookup*; *Extract plugin server, session-state, and loop ports* | landed; migration remaining |

The port chain runs in order: the git, store, and process ports are landed; then
*Add a filesystem port for file-backed Core state*, then *Unify the clock port
and remove remaining singleton defaults*. The filesystem and clock ports depend
on the process port. The umbrella migration stays open: ten items still wait on
the remaining C# port slices, and the other three have their seams and need
their own slice.

### A1 — `BoardSmokeTests.CanInitializeClaimSubmitReviewAndFinish`

- Coupled behaviors: store initialization and schema creation, task addition,
  claim and worktree provisioning, submit head validation, review recording,
  finish policy, and status aggregation.
- Existing replacement: `FleetInitializerCoverageTests` (initialization),
  `FleetBoardCoverageTests` (add/claim state), `BoardReviewTests` (review
  state), `BoardRendererCoverageTests` (status rendering). No pure finish-policy
  or submit-policy unit exists.
- Smallest slice: add state-based unit tests for the finish and submit
  decisions, then a collaboration test for claim through an injected worktree
  and git port. Keep one initialize-to-status customer smoke.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*; prerequisite: *Add a process port for quota, delivery, and
  sync* (landed), with the filesystem and clock ports still pending; see the
  register table.

### A2 — remaining `BoardSmokeTests`

- Tests: `DependencyAndReviewReworkAreEnforced`,
  `FixedCapacityCapsConcurrentClaims`, `BacklogWithAcceptanceIsActionable`,
  `BacklogWithoutAcceptanceReasonsAboutRefinement`, `DetailIncludesDirectChildren`.
- Coupled behaviors: dependency readiness, review rework loop, capacity
  admission, backlog promotion, and detail projection.
- Existing replacement: dependency and backlog assertions exist in
  `FleetBoardCoverageTests`; capacity arithmetic exists in `CapacityTests` and
  `FleetCapacityTests`.
- Smallest slice: extract the readiness/admission predicates into named units,
  collaboration-test claim against a fake capacity and worktree port, and keep
  the detail assertion as a board read-model contract test.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*; prerequisite: *Add a process port for quota, delivery, and
  sync* (landed) for the claim/lease seam, alongside the git and store ports;
  see the register table.

### A3 — `LifecycleCoverageTests` claim cluster (`ClaimNext*`)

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
  sync* — the git, store, and process ports have landed, and the filesystem and
  clock ports depend on the process port.

### A4 — `LifecycleCoverageTests` submit cluster (`Submit*`)

- Coupled behaviors: clean-worktree detection, HEAD and commit validation,
  parent/child bookkeeping, and state persistence.
- Existing replacement: board state tests cover persistence; there is no pure
  submit-policy unit.
- Smallest slice: a state-based unit for the submit decision (clean tree, head
  presence, parent linkage), plus a collaboration test for the worktree status
  port. Keep one thin git adapter test for a real dirty tree.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*; prerequisite: *Add a process port for quota, delivery, and
  sync* (landed) alongside the git and store ports; see the register table.

### A5 — `LifecycleCoverageTests` review/finish cluster (`Finish*`, review,
verification, archive)

- Tests: the `Finish*` group (16 declarations), `RecordReview*`,
  `RecordVerification*`, and `ArchiveSucceedsAfterANoDiffFinish` (a no-diff
  finish followed by an archive assertion).
- Coupled behaviors: review verdicts, verification results, finish policy
  (delivery merged, no-diff, force, degraded review), archive and recovery, and
  lease handling.
- Existing replacement: `BoardReviewTests` covers review scheduling and
  archive/restore rules; `DeliveryTests` covers delivery state. Finish policy
  itself has no isolated unit.
- Smallest slice: a finish-policy unit table over a board snapshot (each row one
  decision), a collaboration test for verification recording, and a thin
  delivery-state adapter contract test.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*; prerequisite: *Add a process port for quota, delivery, and
  sync* (landed), with the git and store ports and the shared contract suites
  (landed); see the register table.

### A6 — `BehaviorTests` lifecycle flows

- Tests: review rework, verify head, parallel claims, partial and stale
  worktrees, claim rescan, worktree path rejection, plus quota/cache units.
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

### A7 — `IntegrationTests` real-git merge and promote

- Tests: `ConflictBlocksTheTaskAndCreatesAReadyResolver`,
  `UnrelatedDirtyFilesDoNotBlockPromotion`,
  `OverlappingDirtyFilesBlockPromotionWithoutDataLoss`.
- Coupled behaviors: integrate and promote planning, conflict detection,
  resolver task creation, dirty-file overlap policy, and real git merge
  behavior.
- Existing replacement: `IntegrationCoverageTests` already exercises the same
  planning with a fake git port; no isolated resolver-factory or overlap-policy
  unit exists.
- Smallest slice: resolver-factory and dirty-overlap policy units, then a
  fake-git collaboration test for the promote command. Keep one real-git
  merge/promote smoke for the adapter contract.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*; prerequisite: *Add a process port for quota, delivery, and
  sync* (landed), with the git and store ports and the shared contract suites
  (landed); see the register table.

### A8 — `DeliveryCoverageTests` deliver, stacked-delivery, merge, and refresh clusters

- Tests: the `Deliver*` group (77 declarations); the multi-outcome
  `MergeDelivery*` cases (24 declarations), including
  `MergeDeliveryRetargetsDeliveredChildToConfiguredBase`,
  `MergeDeliveryRecordsChildRetargetFailuresWithoutFailingTheMerge`,
  `MergeDeliveryRefreshesAnExternallyClosedStackParentBeforeTheMergeGuard`, and
  `MergeDeliveryFailsWhenTheStackParentRefreshFails`; and the multi-outcome
  `RefreshDelivery*` cases (24 declarations), including
  `RefreshDeliveryGithubCollectsChecksAndReviews` and
  `RefreshDeliveryGithubPreservesAFleetReviewAtTheSameHead`.
- Coupled behaviors: delivery-base and stack-order selection, delivery state
  persistence, provider command composition, rebase and retarget planning,
  review/merge state; for merge, the merge guard, squash-subject rewriting,
  child retarget/rebase, failure recording, and finish policy; for refresh,
  provider check/review collection, fleet-review preservation, base-branch
  resolution, and record persistence.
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

### A9 — `IntegrationCoverageTests` conflict-resolver cluster

- Tests: `IntegrateCreatesResolverForMergeConflict`,
  `IntegrateReportsUnknownConflictFilesWithoutCreatingResolver`,
  `MergeOneMarksBlockedParentDoneWhenResolverBranchIsAncestor`,
  `MergeOneDoesNotUpdateParentsThatAreNotBlockedForConflicts`,
  `MergeOneDoesNotUpdateParentWhenMergeBaseFails`,
  `MergeOneUsesEmptyShaWhenRevParseFails`, and
  `MergeOneUsesParentBranchNameWhenParentHasNoBranch` (7 declarations).
- Coupled behaviors: conflict detection, resolver task creation (title, status,
  touches), unknown-conflict reporting, parent status transitions, and branch
  ancestry.
- Existing replacement: the fake-git setup in the same file; no resolver
  factory unit.
- Smallest slice: extract the resolver-task factory into a unit with explicit
  inputs (conflict files, parent, branch), then assert the integration command
  sends the right creation message through the port. Keep the fake-git
  collaboration tests.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*; prerequisite: *Add a process port for quota, delivery, and
  sync* (landed) alongside the git and store ports; see the register table.

### A10 — `IntegrationCoverageTests` garbage-collection cluster

- Tests: the `GarbageCollect*` group (7 declarations).
- Coupled behaviors: eligibility selection, branch removal, worktree removal,
  and status reporting across several tasks.
- Existing replacement: fake-git scaffolding only.
- Smallest slice: a pure GC-planner unit over a board and worktree snapshot
  (which branches and worktrees are collectible), then a collaboration test for
  the remove messages.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*; prerequisite: *Add a process port for quota, delivery, and
  sync* (landed) alongside the git and store ports; see the register table.

### A12 — `SyncCoverageTests` `Now*` cluster

- Tests: the seven integrated flows — `NowMarksStaleLinkAndSkipsRepeatedly`,
  `NowEstablishesBaselineWithoutWritingAndRecordsBothHashes`,
  `NowPullsRemoteDoneWhenDeliveryIsMerged`,
  `NowExportsDoneTaskAndConflictsWhenRemoteRenamesAfterwards`,
  `NowImportModeSkipsExportAndWarns`,
  `NowExportNewOnlyCreatesRemoteItemsForEligibleTasks`, and
  `NowExportsCancelledLinkedTaskWithoutChangingRemoteColumn`.
- Coupled behaviors: pull mapping, push mapping, conflict resolution, hash and
  baseline decisions, and delivery-state coupling.
- Existing replacement: `Plan*`, `Enable*`, and `Status*` tests cover the same
  decisions individually; `BoardSyncTests` covers each plan outcome. The six
  focused `Now*` guard tests (disabled, lock contention, missing board, dry run,
  remote-missing recording, pull-request skip) are already single-behavior and
  are not part of this cluster.
- Smallest slice: extract the conflict and baseline decisions into units over a
  snapshot, then keep one thin orchestration collaboration per `Now` mode with
  a fake provider and store.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*; coordination: *Extract board read models and query handlers*
  (landed) for the read-side projections.

### A18 — `plugin/test/server-boundary-tick.test.ts` decision scenarios

- Tests: session rotation, compaction-before-decision, four failed compaction
  attempts, parentless-session archive, and the two-instance real file lease.
- Coupled behaviors: tick orchestration, compaction policy, session rotation
  and archive, logging, and file-lease maintenance.
- Existing replacement: preflight, pause, compaction, rotation, error, and
  timer groups in the same file are focused.
- Smallest slice: extract compaction and rotation policy into pure units, then
  collaboration-test each tick branch with the existing fake ports. Keep the
  real file lease as a true boundary test.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*; prerequisites: *Extract plugin engine process, clock, and
  environment ports*, *Extract plugin filesystem ports for loading log and
  version lookup*, and *Extract plugin server, session-state, and loop ports*
  (all landed; the migration itself remains).

### A20 — Plugin render/wiring tests

- Tests: `gui.test.tsx` bridge wiring, surface registration, setup action
  sweep, and multi-region board render; `tui.test.tsx` populated-panel render.
- Coupled behaviors: bridge method wiring, panel/command/menu registration,
  setup actions, and many rendered regions in one assertion.
- Existing replacement: `gui-ipc`, `gui-controller`, `tui-view`, `tui-panel`,
  and `tui.test.tsx` interaction wiring cover the individual behaviors.
- Smallest slice: one collaboration test per bridge method and per
  registration, region-scoped render tests modeled on the existing TUI render
  tests, and one shell smoke per surface.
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

| File | Group / class | Count | Kind(s) | Note |
| --- | --- | --- | --- | --- |
| `AgentPromptTests.cs` | prompt content contract | 5 | Contract | Asserts agent prompt boundaries and coordinator guidance. |
| `AgentPromptTests.cs` | `InstallScriptInstallsRootPromptsWithCoordinatorBoundary` | 1 | Boundary | Runs the install script against a temporary home. Keep thin. |
| `AllocationTests.cs` | allocation and disposal guards | 3 | Unit | Path sampling, bounded output, touch globs, dispose. |
| `ArchitectureGuardrailTests.cs` | CQRS dependency-direction guard | 12 | Contract | Reads production types and pins handler dependencies to query, command, and coordination ports. |
| `ArchitectureTests.cs` | project graph and DIP guards | 9 | Contract | Project references, static state, singleton allowlist, sealed classes, and the git port wiring. |
| `AttachmentFileStoreTests.cs` | filesystem adapter | 53 | Boundary | Real temporary filesystem: symlinks, oversize, integrity. Keep thin. |
| `AttachmentTests.cs` | metadata validation | — | Unit | Name, media type, and size rules. |
| `AttachmentTests.cs` | board attach/list/open/remove | — | Collaboration | Recording file store; one behavior per command. |
| `AttachmentTests.cs` | restart and schema upgrade | — | Boundary | Real database and filesystem. |
| `BehaviorTests.cs` | lifecycle behavior flows | 11 | Integrated | A6. |
| `BehaviorTests.cs` | quota and cache | 3 | Unit | Selection and cache behavior. |
| `BoardCommandCoverageTests.cs` | board write command slice | 36 | Collaboration / Contract / Unit | Recording write port plus the real write adapter; read-only port shape units. |
| `BoardQueryCoverageTests.cs` | board read query slice | 20 | Collaboration / Contract / Unit | Fake read port plus the real read adapter; read-only port shape units. |
| `BoardRendererCoverageTests.cs` | text/markdown/html render | 10 | Unit | Board as fixture only. |
| `BoardReviewTests.cs` (`BoardReviewAndArchiveTests`) | review schedule, archive/restore | 4 | Unit | File store as fixture. |
| `BoardSmokeTests.cs` | board lifecycle smoke | 6 | Integrated | A1, A2. |
| `BoardStoreTests.cs` | store, probe, source, status source | 11 | Unit / Boundary | Real SQLite and temporary roots; status source read-port collaboration. |
| `BoardSyncTests.cs` | plan/import/export/conflict | 16 | Collaboration | Fake kanban provider plus sync store. Focused. |
| `CapacityTests.cs` | capacity arithmetic | 7 | Unit | Weights, auto capacity, disk pause, unknown facts. |
| `CliTests.cs` | parser and dispatch | — | Unit | Command-line parsing. |
| `CliTests.cs` | command to port | — | Collaboration | Fake console, environment, roots, board, initializer, quota, doctor. |
| `CliTests.cs` | `System*` adapters (4) | 4 | Boundary / Contract | Real process, filesystem, and board adapters. |
| `CliDispatchCoverageTests.cs` | CLI dispatch read/write split | 4 | Collaboration / Contract | Recording query and command ports plus the real composition root. |
| `Contracts/*.cs` (`BoardStoreContract`, `BoardSourceContract`, `BoardProbeContract`, `BoardStoreFactoryContract`) | shared board-port contract suites | 17 declarations | Contract | Each suite runs against the real adapter and its in-memory or crash-test double. |
| `CoreHelpersCoverageTests.cs` (`FleetRootCoverageTests`) | root and path helpers | — | Unit | Plus a real git/FS probe as boundary. |
| `CoreHelpersCoverageTests.cs` (`FleetConfigCoverageTests`) | config load/defaults | — | Unit | No model identifiers. |
| `CoreHelpersCoverageTests.cs` (`FleetInitializerCoverageTests`) | initialization | — | Collaboration | Real filesystem and git fixtures; exclude-file behavior. |
| `CoreHelpersCoverageTests.cs` (`FleetDbContextDesignFactoryTests`) | EF design factory | — | Boundary | Context creation at the database boundary. |
| `CoreHelpersCoverageTests.cs` (`FleetArchivesCoverageTests`, `FleetBoardArchiveCoverageTests`, `FleetBoardReviewsCoverageTests`, `FleetRuleReviewsCoverageTests`) | file stores and review state | — | Unit | Real filesystem fixtures; one behavior each. |
| `DaemonTests.cs` | dispatch, parse, heartbeat | — | Unit | Daemon request handling. |
| `DaemonTests.cs` | command to port | — | Collaboration | Fake process, filesystem, clock, signals, tick runner. |
| `DaemonTests.cs` | `System*` adapters | — | Boundary / Contract | Environment, clock, filesystem, signal, process, handle, store. |
| `DaemonDispatchCoverageTests.cs` | daemon dispatch read/write split | 4 | Collaboration / Contract | Recording board and tick ports plus the real status query adapter. |
| `DeliveryCoverageTests.cs` | delivery store | 3 | Unit | Real file store fixture. |
| `DeliveryCoverageTests.cs` | `SystemDeliveryProcessAdaptsGitAndProviderCommands` | 1 | Boundary / Contract | Adapter contract. Keep. |
| `DeliveryCoverageTests.cs` | `Deliver*`, stacked delivery | 77 | Integrated | A8. |
| `DeliveryCoverageTests.cs` | `MergeDelivery*` | 24 | Collaboration / Integrated | Multi-outcome merge, child-retarget, and failure-record cases; A8. |
| `DeliveryCoverageTests.cs` | `RefreshDelivery*` | 24 | Collaboration / Unit | Provider payload mapping plus record persistence; multi-outcome cases in A8. |
| `DeliveryCoverageTests.cs` | `RecordDeliveryReview*`, status, config fallback | 8 | Unit | Record validation, status projection, and config fallback. |
| `DeliveryTests.cs` | commit message and sync reference | — | Unit | Subject formatting and reference rules. |
| `DeliveryTests.cs` | base and stack order, state round-trip, legacy state | — | Unit | Pure ordering and persistence. |
| `DeliveryTests.cs` | commit-subject extraction over real git | — | Boundary / Contract | Thin real repository fixture. |
| `DeliveryQueryCoverageTests.cs` | delivery read and command split | 20 | Unit / Collaboration / Contract | Read-only port shape, recording handlers, and the real delivery adapter. |
| `EngineCoverageTests.cs` | pause/resume/status/loop/ticker | 7 | Unit | Loop preflight and state. |
| `EngineCqrsCoverageTests.cs` | engine dispatch read/write split | 4 | Collaboration / Contract | Recording query and command ports plus the real composition root. |
| `EngineTests.cs` | `Host_*` parsing and dispatch | 19 | Unit | Host request routing, including per-root status and board-task routing. |
| `EngineTests.cs` | `Dispatch_*` | 191 | Collaboration | Every command against fakes, including the attachment commands and per-root status. |
| `EngineTests.cs` | `TaskCommandAdapter_*`, `DetailReadAdapter_*` | 5 | Contract | Thin attachment command and detail read adapters over a recording board port. |
| `EngineTests.cs` | `BoardAdapter_*` | 39 | Contract | Per-member forwarding over a real SQLite board; A13 de-duplication candidate. |
| `EngineTests.cs` | `ProgramMain*` | 3 | Unit / composition | Entry-point wiring only. |
| `EngineTests.cs` | system adapters | — | Boundary / Contract | Console, environment, paths, git, process, SQLite, clock, capacity, config, initializer, quota, loop, rules, postmortems, reviews, ticker, sync. |
| `EngineVisibilityTests.cs` | engine field visibility | 2 | Unit | Fields omitted until populated. |
| `FleetBoardCoverageTests.cs` | board write/read | 31 | Unit | Add/update/refine/dependencies/list/get on real SQLite fixture. |
| `FleetCapacityTests.cs` | weights, fixed/auto, bands, reasons, cache | 34 | Unit | Pure capacity decisions. |
| `FleetCapacityTests.cs` | `DetectMapsRealMemoryAndDriveFreeSpace` | 1 | Boundary | Real OS facts. Keep thin. |
| `FleetConfigTests.cs` | config load/defaults/round-trip | 2 | Unit | No model identifiers. |
| `FleetDbContextSentinelTests.cs` | EF model mapping | 1 | Contract | Sentinel raw insert verifies the mapping. |
| `FleetLoopTests.cs` | loop decisions, pause, backoff, rotation | 9 | Unit | Temporary pause/state files as fixture. |
| `FleetPostmortemsCoverageTests.cs` | postmortem store | 9 | Unit | Persistence and missing-record behavior. |
| `FleetQuotaCoverageTests.cs` | quota decisions | 14 | Unit / Collaboration | Includes fake process probes. |
| `FleetRulesCoverageTests.cs` | rule store | 9 | Unit | Add/list/scope/archive/corrupt file. |
| `FleetSyncModelsTests.cs` | sync models | 8 | Unit | Serialization and mapping. |
| `FleetSyncStoreTests.cs` | sync store | 14 | Unit | Real file fixture. |
| `FleetValuesTests.cs` | value objects | 19 | Unit | Pure. |
| `GitPortTests.cs` | injected git port and real git adapter | 21 | Collaboration / Contract | Board, capacity, and board-source graphs use the injected port; the real adapter runs against a temporary repository. |
| `IntegrationCoverageTests.cs` | `Integrate*` planning with fake git | 26 | Collaboration | Focused planner and state scenarios. |
| `IntegrationCoverageTests.cs` | resolver/conflict cluster (2 `Integrate*` resolver cases + 5 `MergeOne*`) | 7 | Integrated | A9. |
| `IntegrationCoverageTests.cs` | `GarbageCollect*` cluster | 7 | Integrated | A10. |
| `IntegrationTests.cs` | real-git merge and promote | 3 | Integrated | A7. |
| `LifecycleCoverageTests.cs` | `ClaimNext*` | 13 | Integrated | A3. |
| `LifecycleCoverageTests.cs` | `ClaimTaskUsesTheRequestedLease` | 1 | Collaboration | Direct claim and lease recorded through the board port. |
| `LifecycleCoverageTests.cs` | `Submit*` | 2 | Integrated | A4. |
| `LifecycleCoverageTests.cs` | `Finish*` | 16 | Integrated | A5. |
| `LifecycleCoverageTests.cs` | `RecordReview*`, `RecordVerification*` | 2 | Integrated | A5. |
| `LifecycleCoverageTests.cs` | `ArchiveSucceedsAfterANoDiffFinish` | 1 | Integrated | A5; no-diff finish followed by an archive assertion. |
| `LifecycleCoverageTests.cs` | `StatusSummary*` | 4 | Unit | Stall and backlog projection over a board snapshot. |
| `LifecycleCoverageTests.cs` | `ResolveBaseRef*` | 2 | Collaboration | Base-ref preference against a real git ref fixture. |
| `LifecycleCoverageTests.cs` | `AttachSession*` | 1 | Collaboration | Session record and event through the board port. |
| `LifecycleCoverageTests.cs` | `Heartbeat*` | 1 | Collaboration | Lease extension and inactive-task guard. |
| `LifecycleCoverageTests.cs` | `Checkpoint*` | 1 | Collaboration | Checkpoint append and lease option. |
| `LifecycleCoverageTests.cs` | `Handoff*` | 1 | Collaboration | Ready transition with checkpoint and event. |
| `LifecycleCoverageTests.cs` | `ListProjection*`, `ListTasksKeeps*` | 3 | Unit | Finish-readiness read model over board records. |
| `LifecycleCoverageTests.cs` | `Recover*`, `RequeueExpired*` | 3 | Collaboration | Expired-lease recovery and requeue over a board store. |
| `LifecycleCoverageTests.cs` | `Retry*`, `Cancel*`, `Unblock*`, `LifecycleGuards*` | 4 | Unit | Status guards and retry-budget decisions. |
| `LoopCoverageTests.cs` | clock, pause marker, decide, backoff, status | — | Unit | Temporary files as fixture. |
| `LoopCoverageTests.cs` | session and process ports | — | Collaboration | Fake ports. |
| `LoopCoverageTests.cs` | pause/lease files, legacy producer spawn | — | Boundary | Real filesystem and process. |
| `MetricsCoverageTests.cs` | stats aggregation | 4 | Unit | Real SQLite fixture. |
| `MultiRootEngineTests.cs` | multi-root engine process | 1 | Boundary | Real engine process; asserts a ping/version for each root only. Keep thin. |
| `NullableConfigurationTests.cs` | nullable reference type guard | 14 | Contract | Reads build files, source, and editorconfig so the setting cannot regress. |
| `PersistenceCoverageTests.cs` | schema, model, entity round-trips, upgrade | 23 | Boundary | EF/SQLite boundary; appropriate. |
| `PostmortemTests.cs` | postmortem store | 2 | Unit | Add/update/close, missing record. |
| `ProcessRunnerTests.cs` | process adapter | 22 | Boundary | Real commands, streams, timeout/kill, truncation, shell, path lookup. Keep thin. |
| `PublicDeliveryTests.cs` | redaction and section structure | 16 | Unit / Contract | No real provider or model values. |
| `QuotaVisibilityTests.cs` | quota visibility | 2 | Unit | Serialization. |
| `RuleReviewTests.cs` | rule review store | 2 | Unit | Persistence. |
| `RuleTests.cs` | rule store | 2 | Unit | Persistence and corrupt file. |
| `SyncCommandCoverageTests.cs` | sync read and command split | 9 | Unit / Collaboration / Boundary | Read-only port shape, recording stores and providers, real file-backed write store. |
| `SyncCoverageTests.cs` | `Plan*`, `Enable*`, `Status*` | 14 | Collaboration | Fake provider plus real store. |
| `SyncCoverageTests.cs` | `Now*` integrated flows | 7 | Integrated | A12. |
| `SyncCoverageTests.cs` | `Now*` focused guards | 6 | Unit / Collaboration | Disabled, lock contention, missing board, dry run, remote-missing record, pull-request skip. |
| `SyncCoverageTests.cs` | `DisableTurnsSyncOffAndRecordsEvent` | 1 | Collaboration | Disable command through the store and event log. |
| `SyncProvidersCoverageTests.cs` | provider selection, CLI arguments, parsing | 69 | Unit / Collaboration | Fake CLI, git, and clock. |
| `SyncProvidersCoverageTests.cs` | `SystemPortsDelegateToRealProcesses` | 1 | Boundary | Real CLI binaries, no network. |
| `TickerTests.cs` | file lease | 3 | Boundary | Exclusive, takeover, stale. Keep thin. |

## Plugin inventory

| File | Group / describe | Count | Kind(s) | Note |
| --- | --- | --- | --- | --- |
| `contracts/engine-ports.ts` | clock, environment, and process port contracts (run via `engine.test.ts`) | 13 | Contract / Boundary | Real clock and environment; thin real-process cwd, env, stdin, and exit checks. |
| `contracts/filesystem.ts` | filesystem adapter contracts (run via `loading-log.test.ts`) | 21 | Contract / Boundary | Real temporary filesystem; the in-memory fake is support, not a contract subject. |
| `contracts/session-client.ts` | session-client and id adapter contracts (run via `server-boundary-lifecycle.test.ts`) | 14 | Contract | Fake session host; host failures reach the caller. |
| `attachments.test.ts` | attachment tool contract | 6 | Contract | Narrow inputs and typed RPC through a fake engine. |
| `attachments-ui-actions.test.ts` | attachment model | — | Unit | Model derivation. |
| `attachments-ui-actions.test.ts` | attachment commands | — | Collaboration | Fake ports. |
| `attachments-ui.test.tsx` | GUI attachment ports and board wiring | — | Collaboration | Shell host and call-port doubles. |
| `attachments-ui.test.tsx` | GUI browser picker | — | Unit | Browser picker state machine with document/window doubles. |
| `attachments-ui.test.tsx` | GUI task detail, TUI attachment boundary and detail | — | Unit / Boundary | Render assertions are unit; the local reader group uses a real temporary file. |
| `boundary-guard.test.ts` | source-module classification guard | 13 | Contract | Shared manifest, list overlap, and the exported ESLint rule against look-alike specifiers. |
| `coverage-merge.test.ts` | coverage merge and gate | 8 | Unit | Merge precedence, missing file, threshold. |
| `engine-ensure.test.ts` | engine ensure/restart | 5 | Collaboration | Version/protocol mismatch, restart, incompatibility. |
| `engine.test.ts` | process port and JSON-RPC client | 41 | Collaboration / Contract | Fake child, stream, spawner; real filesystem for candidate resolution; imports the engine-port contracts. |
| `fleet-guard.test.ts` | command guard | 9 | Unit | Direct, absolute, wrapped commands; depth; identity. |
| `fleet-state.test.ts` | board error classification | 5 | Unit | Missing board and error states. |
| `gui-board.test.ts` | lanes, spinner, navigation, reset | 9 | Unit | Pure helpers. |
| `gui-controller.test.ts` | controller helpers, detail, refresh, rules, setup | 76 | Unit / Collaboration | Fake ports; header-line and delivery-metadata tests are split by helper and field group. |
| `gui-ipc.test.ts` | IPC bridge and schema | 12 | Collaboration / Contract | Injected HTTP and timer port; schema validation. |
| `gui.test.tsx` | GUI shell | 33 | Collaboration | Wiring and registration tests are integrated (A20). |
| `harness.test.tsx` | harness verification | 1 | Unit | Solid/DOM test harness. |
| `loading-log.test.ts` | JSONL append/rotate/redaction | 7 | Boundary / Unit | Real filesystem; sanitization unit. Keep thin. |
| `loop-session.test.ts` | session migration, parent selection, eligibility | 50 | Unit / Collaboration | Fake session operations. |
| `plugin-version.test.ts` | package metadata and version formatting | 9 | Unit / Contract | No model identifiers. |
| `rpc.test.ts` | RPC wire schema | 6 | Contract | Methods, required/closed fields, replies. |
| `server-boundary-lifecycle.test.ts` | registration, tool delegation, guard, readiness, tick admission, cleanup, composition | 15 | Collaboration | One behavior per surface; the single composition smoke stays. |
| `server-boundary-rpc.test.ts` | per-method and per-outcome RPC | 23 | Collaboration | Ping, ensure, call log/board/list/counts/status, pause/resume, and loop outcomes. |
| `server-boundary-tick.test.ts` | preflight, pause, compaction, rotation, errors, timer, lease | 90 | Collaboration / Integrated | Focused scenarios; five multi-outcome rotation, compaction, archive, and lease scenarios remain (A18). |
| `server-boundary-tool.test.ts` | root resolution, engine failures, ticker, pause, tick | 17 | Collaboration | One test per failure mode plus focused tick and pause tests. |
| `server-boundary.test.ts` | RPC/tool read-write separation | 17 | Contract / Collaboration | Classifies each RPC method and proves query tools mutate no board or session state. |
| `tui-controller.test.ts` | dialog tracker, route, dispatch, action API | 58 | Unit / Collaboration | Fake ports. |
| `tui-format.test.ts` | clamp, bars, sparkline, percent, time, truncate | 20 | Unit | Pure formatting. |
| `tui-keys.test.ts` | command keys | 37 | Collaboration | Fake actions. |
| `tui-panel.test.ts` | panel actions, selection, scroll | 12 | Unit / Collaboration | Focused. |
| `tui-parity.test.ts` | cross-surface parity | 8 | Contract | Shared format and model behavior. |
| `tui-view.test.ts` | header, pause, tick, capacity, detail, footer | 76 | Unit | View models. |
| `tui.test.tsx` | board shell, detail, interaction wiring, host wiring | 55 | Unit / Collaboration | The populated-panel render is multi-region (A20). |
| `ui-actions.test.ts` | task actions, menus, rules | 51 | Unit / Collaboration | Fake action API; refine tests split by field and abort path. |
| `ui-model.test.ts` | detail, delivery, sync, loop, quota, stats | 35 | Unit | View models. |
| `ui-parity.test.ts` | command registry, sync fields, detail sections | 6 | Contract | Cross-surface parity. |
| `version-label.test.ts` | placeholders, trim, zero | 4 | Unit | Pure formatting. |
| `setup.ts` | test setup | — | Infrastructure | Not a test. |
| `support/server-boundary.ts` | shared support | — | Infrastructure | Fake ports and host helpers. |

## Prioritized migration plan

The order is chosen so that each slice adds focused coverage before any
integrated test is reduced. Each slice must keep the full coverage gates green.
Only the open items remain here.

### P0 — board lifecycle, delivery, and sync

1. A1–A10: claim, submit, finish, worktree recovery, delivery, and GC units
   plus collaboration tests through the ported seams; keep two or three
   real-git adapter tests. The git, store, and process ports are in place; the
   filesystem and clock ports follow them.
2. A12: sync conflict and baseline units; one collaboration test per `Now`
   mode.

### P1 — plugin and GUI

3. A18: extract compaction and rotation policy units, collaboration-test each
   tick branch, and keep the real file lease as the boundary test.
4. A20: bridge-method and registration collaboration tests, region-scoped
   render tests, and one shell smoke per surface.

### P2 — consolidation

5. A13: the board port contract suite replaces the per-member adapter
   forwarding cluster.

### Sequencing constraints

- The C# port slices have landed the git, store, and process ports. The
  filesystem and clock ports remain, and depend on the process port; A1–A10
  wait on that chain.
- The three plugin port slices have landed, so A18 and A20 have their seams.
- The contract-suite task has landed, so A8 and A13 have contract-backed
  doubles.
- The read-model task has landed, so A12 read-side assertions can move out of
  `Now*`.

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
| *Migrate remaining integrated tests to unit, collaboration, and contract tests* | Executes the open A1–A10, A12, A18, and A20 slices in the priority order above. | Umbrella; four slices landed. |
| *Complete the git port and remove static git access* | Provides the injectable git seam needed by P0. | Landed. |
| *Extract board store port and move board construction to composition roots* | Provides the board store seam and composition roots needed by P0. | Landed. |
| *Add a process port for quota, delivery, and sync* | Provides the process seam needed by P0. | Landed. |
| *Add a filesystem port for file-backed Core state* | Provides the file-backed Core seam needed by P0. | Pending. |
| *Unify the clock port and remove remaining singleton defaults* | Provides the clock seam needed by P0. | Pending. |
| *Extract plugin engine process, clock, and environment ports* | Provides the injectable plugin process and environment seams needed by P1. | Landed. |
| *Extract plugin filesystem ports for loading log and version lookup* | Provides the injectable plugin filesystem seam needed by P1. | Landed. |
| *Extract plugin server, session-state, and loop ports* | Provides the injectable plugin session and loop seams needed by P1. | Landed. |
| *Add reusable contract-test suites and crash-test doubles for shared ports* | Backs collaboration doubles with contract tests; enables A8 and A13. | Landed. |
| *Add DIP and test-boundary architecture guardrails* | Prevents new integrated tests from entering CI. | Landed. |
| *Extract board read models and query handlers* | Supplies the read-side projections used by A12. | Landed. |

The remaining rows unblock in order: *Add a filesystem port for file-backed Core
state*, then *Unify the clock port and remove remaining singleton defaults*;
the filesystem and clock ports depend on the landed process port.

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
