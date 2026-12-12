# Test audit: boundary-kind classification

This audit inventories every test file and test group under `tests/OcFleet.Tests`
and `plugin/test`, classifies each by the boundary kinds defined in
[TESTING.md](TESTING.md), and records a prioritized migration plan for tests
that are integrated in the sense used there: a test whose result depends on more
than one non-trivial behavior of our own code.

- Baseline: `dev` at `02eac3a` (the boundary-testing doctrine merge).
- Scope: 45 .NET test files and 33 plugin test files, plus the plugin shared
  contract and setup/support files.
- Verification: the suites are green on this revision. `dotnet test` passes
  1,548 cases; the plugin node suite passes 714 cases and the JSX suite passes
  117 cases.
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
| .NET tests | 45 | 1,548 | unit, collaboration, thin boundary | 15 |
| Plugin tests | 33 | 831 (714 node + 117 JSX) | unit, collaboration, contract, thin boundary | 6 |

The .NET suite is mostly healthy microtests and collaboration tests. The large
concentration of integrated coverage is in board lifecycle and delivery:
`LifecycleCoverageTests`, `BoardSmokeTests`, `BehaviorTests`, `IntegrationTests`,
`DeliveryCoverageTests`, and the `Now*` cluster in `SyncCoverageTests`. The
plugin suite is mostly focused collaboration and unit tests; the integrated
clusters are composition and wiring tests in the server-boundary and GUI
surfaces.

## Integrated-test register

Each entry names the coupled non-trivial behaviors, the replacement coverage
that already exists, the smallest replacement slice, and the owning follow-up.
All entries share one prerequisite: the port and contract-suite tasks below must
land before a production seam exists to test against. Where a unit replacement
can be written without a new seam, that is called out.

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
  contract tests*.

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
  contract tests*.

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
  contract tests*; prerequisite: *Extract C# composition roots and ports for
  git, process, filesystem, store, and clock*.

### A4 — `LifecycleCoverageTests` submit cluster (`Submit*`)

- Coupled behaviors: clean-worktree detection, HEAD and commit validation,
  parent/child bookkeeping, and state persistence.
- Existing replacement: board state tests cover persistence; there is no pure
  submit-policy unit.
- Smallest slice: a state-based unit for the submit decision (clean tree, head
  presence, parent linkage), plus a collaboration test for the worktree status
  port. Keep one thin git adapter test for a real dirty tree.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*; prerequisite: the C# port task.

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
  contract tests*.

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
  contract tests*; prerequisite: the C# port task.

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
  contract tests*.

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
  crash-test doubles for shared ports*.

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
  contract tests*.

### A10 — `IntegrationCoverageTests` garbage-collection cluster

- Tests: the `GarbageCollect*` group (7 declarations).
- Coupled behaviors: eligibility selection, branch removal, worktree removal,
  and status reporting across several tasks.
- Existing replacement: fake-git scaffolding only.
- Smallest slice: a pure GC-planner unit over a board and worktree snapshot
  (which branches and worktrees are collectible), then a collaboration test for
  the remove messages.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*.

### A11 — `MultiRootEngineTests`

- Coupled behaviors: process launch of the real engine, protocol handshake,
  root selection across two repositories, status, task listing, and version
  reporting.
- Existing replacement: `EngineTests.Host_*` covers request routing and
  `EngineTests.ProgramMain` covers composition.
- Smallest slice: reduce the test to a customer smoke that asserts the engine
  answers a version or ping for each root; move each remaining assertion to the
  existing host routing tests.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*.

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
  contract tests*; coordination: *Extract board read models and query
  handlers* for the read-side projections.

### A13 — `EngineTests.BoardAdapter_*` forwarding cluster

- Coupled behaviors: 39 tests forward each board command through the adapter
  over a real SQLite board. Each test is thin, but the cluster duplicates the
  contract that `FleetBoardCoverageTests` and `EngineTests.Dispatch_*` already
  state.
- Existing replacement: `Dispatch_*` collaboration tests and
  `FleetBoardCoverageTests` state tests.
- Smallest slice: one contract suite for the board port run against the real
  adapter, replacing the per-member forwarding tests; no behavior is lost.
- Owner: *Add reusable contract-test suites and crash-test doubles for shared
  ports*; coordination: *Migrate remaining integrated tests to unit,
  collaboration, and contract tests*.

### A14 — `AttachmentTests` board round-trips

- Coupled behaviors: metadata validation, board attach/list/open/remove, file
  storage, and restart/schema upgrade.
- Existing replacement: `AttachmentFileStoreTests` covers filesystem semantics;
  metadata validation is unit-tested in the same file; `RecordingAttachmentStore`
  covers the board collaboration.
- Smallest slice: move the restart/schema assertions to
  `PersistenceCoverageTests`, keep the board commands as collaboration tests
  against an in-memory attachment store, and keep the filesystem tests as the
  boundary.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*.

### A15 — `EngineCoverageTests` attachment round-trips

- Coupled behaviors: attach, list, open, remove, show, and count across the
  board database and file store.
- Existing replacement: `AttachmentFileStoreTests` and the board collaboration
  tests above.
- Smallest slice: assert each engine command forwards to the attachment port;
  let the store tests own filesystem behavior.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*.

### A16 — `plugin/test/server-boundary-lifecycle.test.ts` composition tests

- Tests: “registers the full plugin surface, ticks for the root, and cleans
  up” and “default plugin definition wires the real composition root”.
- Coupled behaviors: registration of tools, commands, hooks, and panel;
  interval tick admission; cleanup; unload; and composition-root wiring.
- Existing replacement: `rpc`, `server-boundary-tick`, and
  `server-boundary-tool` collaboration tests cover each concern.
- Smallest slice: one registration collaboration test per surface, one
  composition smoke, and one lifecycle cleanup test. No assertion is dropped.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*; prerequisite: *Extract plugin ports for session,
  filesystem, clock, process, and OpenCode effects*.

### A17 — `plugin/test/server-boundary-rpc.test.ts` “call handles …” mega-test

- Coupled behaviors: logging, ensure, status, board list, counts, scalar
  fields, and error handling across many RPC calls.
- Existing replacement: per-handler tests exist for ping, ensure, pause,
  resume, and loop.
- Smallest slice: one test per method and per outcome, including the failure
  path. The remaining handlers already have focused tests to extend.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*.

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
  contract tests*; prerequisite: the plugin port task.

### A19 — `plugin/test/server-boundary-tool.test.ts` multi-failure test

- Test: “tool execution resolves the session root and reports engine failures”.
- Coupled behaviors: root resolution, engine failure mapping, tick admission,
  and pause handling in one test.
- Existing replacement: the remaining tool tests already isolate root
  resolution, ticker, pause, and engine failure.
- Smallest slice: split into one test per failure mode and keep a single
  root-resolution test.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*.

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
  contract tests*; prerequisite: the plugin port task.

### A21 — Aggregate helper tests (lower priority)

- Tests: multi-outcome cases in `gui-controller.test.ts` (counts, load, tick
  lines, detail metadata rows) and `ui-actions.test.ts` (refine covering every
  field).
- Coupled behaviors: several independent outputs asserted in one test.
- Existing replacement: neighboring scalar tests in the same files.
- Smallest slice: split each multi-outcome test by outcome; keep a single
  field-coverage test only where the field list itself is the behavior.
- Owner: *Migrate remaining integrated tests to unit, collaboration, and
  contract tests*.

## .NET inventory

| File | Group / class | Count | Kind(s) | Note |
| --- | --- | --- | --- | --- |
| `AgentPromptTests.cs` | prompt content contract | 5 | Contract | Asserts agent prompt boundaries and coordinator guidance. |
| `AgentPromptTests.cs` | `InstallScriptInstallsRootPromptsWithCoordinatorBoundary` | 1 | Boundary | Runs the install script against a temporary home. Keep thin. |
| `AllocationTests.cs` | allocation and disposal guards | 3 | Unit | Path sampling, bounded output, touch globs, dispose. |
| `AttachmentFileStoreTests.cs` | filesystem adapter | 53 | Boundary | Real temporary filesystem: symlinks, oversize, integrity. Keep thin. |
| `AttachmentTests.cs` | metadata validation | — | Unit | Name, media type, and size rules. |
| `AttachmentTests.cs` | board attach/list/open/remove round-trips | — | Collaboration / Integrated | Single-command cases use a recording store; the add/open/remove/list round-trip cluster couples board and file store (A14). |
| `AttachmentTests.cs` | restart and schema upgrade | — | Boundary | Real database and filesystem. |
| `BehaviorTests.cs` | lifecycle behavior flows | 11 | Integrated | A6. |
| `BehaviorTests.cs` | quota and cache | 3 | Unit | Selection and cache behavior. |
| `BoardRendererCoverageTests.cs` | text/markdown/html render | 10 | Unit | Board as fixture only. |
| `BoardReviewTests.cs` (`BoardReviewAndArchiveTests`) | review schedule, archive/restore | 4 | Unit | File store as fixture. |
| `BoardSmokeTests.cs` | board lifecycle smoke | 6 | Integrated | A1, A2. |
| `BoardSyncTests.cs` | plan/import/export/conflict | 16 | Collaboration | Fake kanban provider plus sync store. Focused. |
| `CapacityTests.cs` | capacity arithmetic | 7 | Unit | Weights, auto capacity, disk pause, unknown facts. |
| `CliTests.cs` | parser and dispatch | — | Unit | Command-line parsing. |
| `CliTests.cs` | command to port | — | Collaboration | Fake console, environment, roots, board, initializer, quota, doctor. |
| `CliTests.cs` | `System*` adapters (4) | 4 | Boundary / Contract | Real process, filesystem, and board adapters. |
| `CoreHelpersCoverageTests.cs` (`FleetRootCoverageTests`) | root and path helpers | — | Unit | Plus a real git/FS probe as boundary. |
| `CoreHelpersCoverageTests.cs` (`FleetConfigCoverageTests`) | config load/defaults | — | Unit | No model identifiers. |
| `CoreHelpersCoverageTests.cs` (`FleetInitializerCoverageTests`) | initialization | — | Collaboration | Real filesystem and git fixtures; exclude-file behavior. |
| `CoreHelpersCoverageTests.cs` (`FleetDbContextDesignFactoryTests`) | EF design factory | — | Boundary | Context creation at the database boundary. |
| `CoreHelpersCoverageTests.cs` (`FleetArchivesCoverageTests`, `FleetBoardArchiveCoverageTests`, `FleetBoardReviewsCoverageTests`, `FleetRuleReviewsCoverageTests`) | file stores and review state | — | Unit | Real filesystem fixtures; one behavior each. |
| `DaemonTests.cs` | dispatch, parse, heartbeat | — | Unit | Daemon request handling. |
| `DaemonTests.cs` | command to port | — | Collaboration | Fake process, filesystem, clock, signals, tick runner. |
| `DaemonTests.cs` | `System*` adapters | — | Boundary / Contract | Environment, clock, filesystem, signal, process, handle, store. |
| `DeliveryCoverageTests.cs` | delivery store | 3 | Unit | Real file store fixture. |
| `DeliveryCoverageTests.cs` | `SystemDeliveryProcessAdaptsGitAndProviderCommands` | 1 | Boundary / Contract | Adapter contract. Keep. |
| `DeliveryCoverageTests.cs` | `Deliver*`, stacked delivery | 77 | Integrated | A8. |
| `DeliveryCoverageTests.cs` | `MergeDelivery*` | 24 | Collaboration / Integrated | Multi-outcome merge, child-retarget, and failure-record cases; A8. |
| `DeliveryCoverageTests.cs` | `RefreshDelivery*` | 24 | Collaboration / Unit | Provider payload mapping plus record persistence; multi-outcome cases in A8. |
| `DeliveryCoverageTests.cs` | `RecordDeliveryReview*`, status, config fallback | 8 | Unit | Record validation, status projection, and config fallback. |
| `DeliveryTests.cs` | commit message and sync reference | — | Unit | Subject formatting and reference rules. |
| `DeliveryTests.cs` | base and stack order, state round-trip, legacy state | — | Unit | Pure ordering and persistence. |
| `DeliveryTests.cs` | commit-subject extraction over real git | — | Boundary / Contract | Thin real repository fixture. |
| `EngineCoverageTests.cs` | pause/resume/status/loop/ticker | — | Unit | Loop preflight and state. |
| `EngineCoverageTests.cs` | attachment commands | — | Collaboration / Integrated | A15. |
| `EngineTests.cs` | `Host_*` parsing and dispatch | 18 | Unit | Host request routing. |
| `EngineTests.cs` | `Dispatch_*` | 181 | Collaboration | Every command against fakes. |
| `EngineTests.cs` | `BoardAdapter_*` | 39 | Contract | A13 consolidation candidate. |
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
| `MultiRootEngineTests.cs` | multi-root engine process | 1 | Integrated | A11. |
| `PersistenceCoverageTests.cs` | schema, model, entity round-trips, upgrade | 23 | Boundary | EF/SQLite boundary; appropriate. |
| `PostmortemTests.cs` | postmortem store | 2 | Unit | Add/update/close, missing record. |
| `ProcessRunnerTests.cs` | process adapter | 22 | Boundary | Real commands, streams, timeout/kill, truncation, shell, path lookup. Keep thin. |
| `PublicDeliveryTests.cs` | redaction and section structure | 16 | Unit / Contract | No real provider or model values. |
| `QuotaVisibilityTests.cs` | quota visibility | 2 | Unit | Serialization. |
| `RuleReviewTests.cs` | rule review store | 2 | Unit | Persistence. |
| `RuleTests.cs` | rule store | 2 | Unit | Persistence and corrupt file. |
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
| `coverage-merge.test.ts` | coverage merge and gate | 8 | Unit | Merge precedence, missing file, threshold. |
| `engine-ensure.test.ts` | engine ensure/restart | 5 | Collaboration | Version/protocol mismatch, restart, incompatibility. |
| `engine.test.ts` | process port and JSON-RPC client | 41 | Collaboration / Contract | Fake child, stream, spawner; real filesystem for candidate resolution; imports the engine-port contracts. |
| `fleet-guard.test.ts` | command guard | 9 | Unit | Direct, absolute, wrapped commands; depth; identity. |
| `fleet-state.test.ts` | board error classification | 5 | Unit | Missing board and error states. |
| `gui-board.test.ts` | lanes, spinner, navigation, reset | 9 | Unit | Pure helpers. |
| `gui-controller.test.ts` | controller helpers, detail, refresh, rules, setup | 70 | Unit / Collaboration | Fake ports; split aggregate tests (A21). |
| `gui-ipc.test.ts` | IPC bridge and schema | 12 | Collaboration / Contract | Injected HTTP and timer port; schema validation. |
| `gui.test.tsx` | GUI shell | 20 | Collaboration | Wiring and registration tests are integrated (A20). |
| `harness.test.tsx` | harness verification | 1 | Unit | Solid/DOM test harness. |
| `loading-log.test.ts` | JSONL append/rotate/redaction | 5 | Boundary / Unit | Real filesystem; sanitization unit. Keep thin. |
| `loop-session.test.ts` | session migration, parent selection, eligibility | 50 | Unit / Collaboration | Fake session operations. |
| `plugin-version.test.ts` | package metadata and version formatting | 5 | Unit / Contract | No model identifiers. |
| `rpc.test.ts` | RPC wire schema | 6 | Contract | Methods, required/closed fields, replies. |
| `server-boundary-lifecycle.test.ts` | registration, tick, cleanup, composition | 6 | Collaboration / Integrated | A16 for the two composition tests. |
| `server-boundary-rpc.test.ts` | per-handler RPC | 9 | Collaboration | Ping, ensure, pause, resume, loop. |
| `server-boundary-rpc.test.ts` | “call handles …” | 1 | Integrated | A17. |
| `server-boundary-tick.test.ts` | preflight, pause, compaction, rotation, errors, timer, lease | 85 | Collaboration | Focused scenarios. |
| `server-boundary-tick.test.ts` | rotation/compaction/lease scenarios | 5 | Integrated | A18. |
| `server-boundary-tool.test.ts` | root resolution, engine failures, ticker, pause, tick | 12 | Collaboration | Focused. |
| `server-boundary-tool.test.ts` | multi-failure test | 1 | Integrated | A19. |
| `tui-controller.test.ts` | dialog tracker, route, dispatch, action API | 49 | Unit / Collaboration | Fake ports. |
| `tui-format.test.ts` | clamp, bars, sparkline, percent, time, truncate | 20 | Unit | Pure formatting. |
| `tui-keys.test.ts` | command keys | 37 | Collaboration | Fake actions. |
| `tui-panel.test.ts` | panel actions, selection, scroll | 12 | Unit / Collaboration | Focused. |
| `tui-parity.test.ts` | cross-surface parity | 8 | Contract | Shared format and model behavior. |
| `tui-view.test.ts` | header, pause, tick, capacity, detail, footer | 54 | Unit | View models. |
| `tui.test.tsx` | board shell, detail, interaction wiring, host wiring | 32 | Unit / Collaboration | First populated-panel render is multi-region (A20). |
| `ui-actions.test.ts` | task actions, menus, rules | 35 | Unit / Collaboration | Fake action API; split mega refine test (A21). |
| `ui-model.test.ts` | detail, delivery, sync, loop, quota, stats | 20 | Unit | View models. |
| `ui-parity.test.ts` | command registry, sync fields, detail sections | 6 | Contract | Cross-surface parity. |
| `version-label.test.ts` | placeholders, trim, zero | 4 | Unit | Pure formatting. |
| `setup.ts` | test setup | — | Infrastructure | Not a test. |
| `support/server-boundary.ts` | shared support | — | Infrastructure | Fake ports and host helpers. |

## Prioritized migration plan

The order is chosen so that each slice adds focused coverage before any
integrated test is reduced. Each slice must keep the full coverage gates green.

### P0 — board lifecycle and delivery

1. A1, A2: finish/submit/claim decision units and a board read-model contract,
   then shrink `BoardSmokeTests` to one initialize-to-status customer smoke.
2. A3, A4, A5, A6: claim, submit, finish, and worktree recovery units plus
   collaboration tests through ported worktree/git/lease seams; keep two or
   three real-git adapter tests.
3. A7: resolver-factory and dirty-overlap policy units; keep one real-git
   merge/promote smoke.
4. A8: retarget and stack planner units plus `Deliver` collaboration; keep the
   process adapter contract and one real-git retarget.

### P1 — plugin composition, sync, and GUI

5. A12: sync conflict and baseline units; one collaboration test per `Now`
   mode.
6. A16, A17, A18, A19: split composition, RPC, tick, and tool tests into
   per-concern collaboration tests; keep one composition smoke and the real
   file-lease boundary test.
7. A20: bridge-method and registration collaboration tests, region-scoped
   render tests, and one shell smoke per surface.

### P2 — consolidation and lower-risk splits

8. A13: board port contract suite replaces the per-member adapter forwarding
   cluster.
9. A14, A15: move attachment storage semantics to the file-store boundary and
   keep board commands as collaboration tests.
10. A21: split aggregate helper tests by outcome.
11. A11: reduce the multi-root process test to a version/ping customer smoke.

### Sequencing constraints

- The C# port task must land before P0 slices that need injected worktree, git,
  lease, and process seams.
- The plugin port task must land before P1 composition slices.
- The contract-suite task must land before A8 and A13 so the collaboration
  doubles have contract tests behind them.
- The read-model coordination task must land before A12 read-side assertions
  move out of `Now*`.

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

| Owner (task title) | Scope |
| --- | --- |
| *Migrate remaining integrated tests to unit, collaboration, and contract tests* | Executes the A1–A21 slices in the priority order above. |
| *Extract C# composition roots and ports for git, process, filesystem, store, and clock* | Provides injectable C# seams needed by P0. |
| *Extract plugin ports for session, filesystem, clock, process, and OpenCode effects* | Provides injectable plugin seams needed by P1. |
| *Add reusable contract-test suites and crash-test doubles for shared ports* | Backs collaboration doubles with contract tests; enables A8 and A13. |
| *Add DIP and test-boundary architecture guardrails* | Prevents new integrated tests from entering CI. |
| *Extract board read models and query handlers* | Supplies the read-side projections used by A12. |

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
