# Flat, loop-free Kanban fleet: design proposal

This document proposes a design for a fleet in which always-ready workers
pull tasks from the board, instead of a single long-lived orchestrator
session driving the work through repeated ticks. It is a proposal only. It
adds no code, no adapter, and no configuration. Progress on any follow-up
work lives on the board, not here.

Evidence tags used throughout:

- **Verified**: read directly in public documentation (OpenCode plugin and
  server documentation, SQLite documentation, Kubernetes lease
  documentation, the git-worktree manual, and public Kanban guidance on WIP
  limits).
- **Assumption**: an inference, prior knowledge, or a claim about the current
  fleet that was not re-verified while writing this document.

Research limits: no independent model consultation was performed for this
proposal, and the fairness material was only partly verified (only an index
page of a public flow-control reference was read). A reviewer should treat
every Assumption as something to confirm in a spike before the dependent
slice starts.

## 1. Problem and scope

### Problem

Today the fleet advances work through an orchestrator session that runs
ticks in the background. Each tick recovers expired leases, triages blocked
tasks, advances reviews and delivery, and fills free capacity. This works,
but it has costs:

- **One long-lived session is a single point of failure.** If it stalls,
  loses context, or runs on an exhausted quota, no work advances, even when
  workers and ready tasks exist.
- **Push, not pull.** The orchestrator decides what each worker does next.
  Capacity is assigned from the center rather than taken by whoever is free.
- **Context growth.** A session that runs for days accumulates context and
  needs restarts, which are themselves a source of lost state.
- **Hidden policy.** Much of the scheduling policy lives in prompt text and
  tick ordering rather than in explicit, testable rules.

### Goal

Replace the control loop with a flat model: every role is a short-lived or
always-ready pull agent, all shared state lives in the board, and every
state change is a small, atomic, idempotent command. Nothing needs a
long-running controller to remain correct.

### Scope

In scope: the claim, lease, wake, gating, recovery, handoff, communication,
quota, fairness, pause, and observability designs; the ports and the
read/write split they need; a migration path; and thin follow-up slices.

Out of scope: any implementation, any schema change, any change to the
current loop, and any user interface work. Concrete model choices are never
part of this design; roles are named by placeholders (orchestrator,
architect, worker, reviewer with primary, secondary and fallback tiers,
verifier, scout).

### Terms

This document uses the project glossary: a *claim* takes a ready task and
starts a *lease*; a *handoff* returns a task to ready with a *checkpoint*;
*touches* are the paths a task is expected to change; a *quota wait* keeps a
task in place when a model quota is exhausted; *in progress* is the status
of work held under a claim.

## 2. Principles and comparison with Kanban practice

| Principle | Real Kanban practice | Flat-fleet design |
|---|---|---|
| Pull, not push | A team member pulls the next item when they have capacity; nobody assigns work. | A free worker queries the ready view and claims the top item. No component assigns work to a worker. |
| WIP limits | Cap items per workflow stage; expose bottlenecks; finish before starting. Limits are tuned from observed occupancy, and raising a limit merely because it is hit is an anti-pattern. | Per-stage limits (in progress, review) checked inside the claim transaction. Review is pulled before new implementation. |
| Explicit policies | Entry and exit criteria for each column are written down and visible. | "Ready" and "done" are checked by the transition itself, and the policy is data in the store, not prose in a prompt. |
| Classes of service | Different item classes (expedite, fixed date, standard, intangible) get different pull rules. | Priority classes feed one deterministic ordering key, with an aging term so lower classes cannot starve. |
| Manage flow | Watch cycle time, wait time, and blocked items. | A status read model explains, per ready item, the first gate that blocks it. |
| Improve collaboratively | Policies are revised as evidence accumulates. | Open questions and spikes (section 11) are explicit; policy changes go through the same board. |

Design principles that follow:

1. **The board is the only shared state.** Agents never coordinate by
   messaging each other.
2. **Every write is one atomic command** with a compare-and-set guard.
3. **Every read is a query over a projection** and never mutates.
4. **Wake-ups are hints, not truth.** A lost wake must be harmless because
   any agent can re-derive what to do from the board.
5. **Recovery is a conditional transition**, safe to run from many agents at
   once.
6. **Store-side time.** Lease expiry is judged by the store clock, never by
   the clock of any agent.

## 3. The fifteen topics

Each topic gives options, a recommendation, trade-offs, risks, and a
comparison to Kanban practice.

### 3.1 Wake mechanisms

How does an idle agent learn that there is something to pull?

**Options**

- A. Event subscription: a server plugin subscribes to the host's event
  stream (session idle, session terminal, worktree updated, and similar) and
  wakes an agent. **Verified**: a server plugin can subscribe with filtering
  by event type and must abort the stream on cleanup; the event union covers
  session lifecycle events.
- B. Host automation triggers (at, every, cron, event). **Verified** that an
  experimental automation API exposes these triggers with pause, resume and
  run-now. **Assumption**: it is experimental and may change.
- C. A plain timer owned by the plugin, which sweeps the board.
- D. Event wake-ups plus a coarse timer sweep.

**Recommendation**: option D. Events give low latency; the timer is the
correctness floor. **Assumption**: events are not durable across server
restarts, so every wake must be re-derivable from board state.

**Trade-offs**: events alone are fastest but can lose wakes; timers alone
are simple but waste latency; the combination costs one extra loop of code
and a deduplication rule (waking twice is harmless because a claim is
atomic).

**Risks**: event loss on reconnect; the experimental automation API
changing; event storms. Mitigations: polling fallback is mandatory; the
wake port (section 4) hides which mechanism is active; wakes are coalesced.

**A spike is required** before slice (d): when a worker session ends by
normal finish, user interrupt, provider failure, or server restart mid-run,
does an event subscriber receive exactly one terminal event, and how long
after a crash does the active-session listing keep reporting it?

**Kanban comparison**: pull systems have a visible signal that capacity is
free. The wake is that signal; the polling floor is the equivalent of
checking the board at a daily stand-up.

### 3.2 Atomic claim and lock

How do many agents take work without two taking the same task?

**Options**

- A. Read, check, then write in separate steps (racy).
- B. A single conditional update inside an immediate (write-locking)
  transaction; zero affected rows means the race was lost.
- C. An external lock service.

**Recommendation**: option B. **Verified**: the embedded store allows many
readers and one writer; an immediate transaction takes the write lock up
front and reports a busy error if another writer is active; a deferred
transaction that reads and then writes can fail on upgrade. **Verified**:
in write-ahead mode readers and the writer do not block each other, but
there is still one writer, all processes must share one host, and busy
results can still occur (during recovery and last-connection cleanup), so
callers must retry with a bound. **Verified**: use a patched store version
because a concurrency bug was fixed in a later patch release.

The claim command is: begin immediate; re-evaluate gates (3.4); update the
task where its version, status and owner match what the caller read; set
owner, lease expiry (store time) and fencing counter; commit. Zero rows
means "lost, choose another".

**Trade-offs**: simple and local, but ties the design to one host and one
store. A networked store would need a different command adapter (the port
makes that a swap, not a rewrite).

**Risks**: unbounded busy retries; writer processes multiplying (plugin,
command line, GUI). Mitigation: busy timeout plus bounded retry with
jitter; route all writes through the one command port.

**Kanban comparison**: a pull system works only if two people cannot pull
the same card. The conditional update is the physical card being removed
from the column.

### 3.3 Limits on work in progress

**Options**: a single global cap; per-stage caps; per-role caps.

**Recommendation**: per-stage caps (in progress, review), plus the number
of live workers as an implicit cap. **Verified**: WIP limits are set per
stage, are tuned from observed occupancy, and a done stage needs none.
Some teams set the limit below the number of workers to leave room for
review and pairing. **Assumption**: the limit check must live inside the
claim transaction, or two simultaneous claims could each see a free slot.

**Trade-offs**: per-stage caps need tuning and an explicit policy for
whether a task in a quota wait counts against the limit. Proposal: a quota
wait keeps its place and counts against its stage, because the work is
still there.

**Risks**: limits tuned upward whenever they bind (an anti-pattern);
review starved by a full in progress stage. Mitigation: pull the oldest
review first; report limit pressure in the status view rather than raising
the limit silently.

**Kanban comparison**: this is the classic WIP limit, enforced by the
store, not by good intentions.

### 3.4 Dependency and touch gating

**Options**: gate at claim time inside the transaction; gate at read time
only (advisory); gate by branch ownership only.

**Recommendation**: gate in both places, but the transaction is
authoritative. A task is claimable only if (1) every dependency is
terminal and successful, (2) its touches do not overlap any currently held
claim, and (3) the stage has WIP room. **Verified**: a branch can be
checked out in only one worktree at a time unless forced, which is a free
hard guard against two workers on one branch. **Assumption**: touch
overlap is a path-prefix intersection against all held claims, evaluated in
the claim transaction. **Assumption**: an empty touch list means "overlaps
nothing" only for read-only work; otherwise it is treated conservatively
and serialized.

**Trade-offs**: prefix overlap is cheap and safe but over-serializes work
in large directories; glob-aware overlap is more precise and more complex.
Generated files and lock files defeat any path-based gate, so they need an
explicit policy (section 3.9).

**Risks**: false serialization lowering throughput; undeclared touches
(a task that edits outside its list). Mitigation: the workspace port
detects out-of-touch edits at submit time.

**Kanban comparison**: explicit "blocked" and "ready" policies; dependency
gating is the equivalent of not pulling a card whose predecessor is not
done.

### 3.5 Leases

**Options**: a plain owner field; an owner plus expiry; an owner, expiry
and fencing counter.

**Recommendation**: owner, expiry and a monotonically increasing fencing
counter, all stored on the task. **Verified**: leases are the standard way
to lock a shared resource and coordinate members; liveness is judged from a
renewed timestamp; leader election uses a lease so exactly one instance is
active; a clean-exit option releases the lock for fast takeover; a recovery
mode keeps retrying renewal instead of exiting. **Assumption**: a holder
identity and a fencing value let the store reject a stale holder's late
write. **Assumption**: renewal and release are separate steps and ordering
matters: record the outcome first, then release, or outcomes are lost.

Heartbeats and checkpoints both renew. Lease length must exceed the longest
silent tool call; this is an open question (section 11).

**Trade-offs**: more columns and a counter to check on every write, in
return for rejecting zombies.

**Risks**: clock skew between agents and the store (mitigation: store-side
time only); a lease shorter than a long silent step causing needless
recovery.

**Kanban comparison**: an explicit "who has this card, since when"
marker; the lease adds the missing piece that paper boards lack, an
automatic expiry.

### 3.6 Dead and stuck recovery

**Options**: lease expiry only; a separate session-health check; two
clocks.

**Recommendation**: two clocks. *Dead* means the lease expired without
renewal. *Stuck* means the lease is being renewed but no progress was
recorded for longer than a progress threshold. **Verified**: expiry of an
unrenewed lease is itself the liveness signal; the server can list active
sessions and interrupt one, so "lease says alive, session says gone" and
the reverse can be cross-checked (this cross-check is what the glossary
calls owner liveness). **Verified**: the worktree tool refuses to remove a
dirty worktree unless forced, so recovery cannot silently discard
uncommitted work. **Assumption**: recovery is a conditional update on the
expired lease and is idempotent, safe to run from many agents at once.
**Assumption**: renewing only on checkpoints would conflate dead and stuck,
so a progress timestamp is separate from the lease.

Recovery returns the task to ready with its worktree preserved and a
retry count; after a retry budget it parks the task for a human, as a
visible state rather than a silent drop.

**Trade-offs**: two timers to tune; a progress signal that agents must
emit.

**Risks**: recovering a task whose owner is merely slow (mitigation:
fencing rejects the zombie's late writes); infinite retry (mitigation:
budget). Open: is an interrupted session resumable, or always replaced?

**Kanban comparison**: aging work in progress is a standard signal; the
stuck clock is the same idea made automatic.

### 3.7 Handoffs

**Options**: transfer the session; hand over through board text plus the
worktree; both.

**Recommendation**: a handoff is a lease-guarded transition that releases
the lease and records a durable checkpoint (state, what works, the next
exact step). The successor starts from board text and the worktree, never
from a prior session. **Verified**: a worktree is a plain directory plus
per-worktree metadata, so a replacement worker can continue in the same
directory and branch; sessions can be forked and exported but context
transfer is heavy. **Assumption**: a short structured checkpoint is
cheaper and more reliable than session transfer. **Assumption**: the
handoff must itself be guarded so two successors cannot both resume.

**Trade-offs**: successors lose conversational nuance; checkpoints must
be good. Limit checkpoint size and flag a checkpoint as stale if the
branch head moved after it was written (open question).

**Risks**: poor checkpoints; a worker that hands off without committing.
Mitigation: a handoff command refuses an unclean worktree.

**Kanban comparison**: the explicit "definition of done for this stage"
handoff between columns; a checkpoint is the written handoff note.

### 3.8 Communication

**Options**: agents message each other; agents communicate only through the
board; a mix.

**Recommendation**: the board is the mailbox. Agents write checkpoints,
assumptions and review findings; others read them. Humans get one explicit
notification path. **Verified**: the host supports queued and steering
prompts, synthetic messages, a notification API, and session inbox items
that can be listed, updated and cancelled. **Assumption**: agent-to-agent
messaging would make the system non-replayable, so it is avoided;
a human-facing prompt is still needed when action is required, in addition
to any board marker.

**Trade-offs**: slower than direct messages; far easier to audit and
replay.

**Risks**: a human missing a board marker (mitigation: a single
notification path for actions that need a human); wake prompts delivered
as steering interrupting a worker, versus queued (open question: which
delivery to use for wake prompts; recommendation: queued).

**Kanban comparison**: information radiators. The board is the radiator;
side channels hide state.

### 3.9 Worktree conflicts

**Options**: shared checkout; one worktree per claim; per-claim clones.

**Recommendation**: one worktree and one branch per claim, created
atomically under a lock. **Verified**: linked worktrees share the
repository, while references under the shared namespace are common and the
head and index are per worktree; one branch cannot be checked out twice
without force; creating a worktree with the lock option is atomic;
machine-readable listing is stable for scripts; manual deletion leaves
stale metadata that pruning removes later; multiple-checkout support is
still described upstream as experimental and submodule support as
incomplete. **Verified**: the host exposes a worktree-strategy extension
point (create, remove, list). **Assumption**: real conflicts arise at merge
time between tasks with overlapping paths, which gating reduces but cannot
eliminate (lock files, generated files).

Policy for shared generated files: treat them as touches of a reserved
shared class that serializes any two tasks declaring them, and regenerate
them after merge rather than merging them by hand. Open: when to rebase
versus merge before review.

**Trade-offs**: disk use and creation time per claim in exchange for
isolation.

**Risks**: stale worktree metadata; uncommitted foreign changes in a shared
checkout. Mitigation: the workspace port never resets, cleans, or stashes
a checkout it did not create.

**Kanban comparison**: limiting concurrent work on the same thing reduces
merge pain, as limiting WIP reduces context switching.

### 3.10 Quota and review

**Options**: treat exhausted quota as a failure; treat it as a waiting
state; fall through reviewer tiers.

**Recommendation**: a quota wait is a waiting state attached to a stage; the
task keeps its place and is resumed by a timer or event, and it is never
blocked for quota. Reviewers form ordered tiers (primary, secondary,
fallback), selected at review time; the selection and any probe error are
recorded and never collapsed to "unknown". Review runs against an
immutable submitted head; a later commit invalidates approvals.
**Verified**: the host has a retry hook with a hard attempt cap, letting a
plugin veto or delay provider retries, and an experimental usage-limits
route. **Assumption**: that route is not reliable for every provider.

**Trade-offs**: more states to display; much less manual unblocking.

**Risks**: a tier probe returning a transient error that is misread as
exhaustion; a review waiting forever. Open: how long a review may wait
before a lower tier is used.

**Kanban comparison**: an external dependency delay is shown as a visible
waiting marker on the card instead of silently stalling flow.

### 3.11 Priority and refinement

**Options**: strict priority; priority plus age; priority plus size.

**Recommendation**: higher numeric priority is more urgent on a bounded 0..100
scale (default 50, high-priority threshold 80). The ready view and claim
selection order by priority descending, then age (creation time), then
identifier. Adding a high-priority task, updating or refining a task to a higher
high priority, retrying a non-ready high-priority task, or promoting a backlog
task on claim rescales existing active tasks (anything not done or cancelled) in
the same serializable board write. Allocation shifts only the block that
collides with the new clamped target and stops at the first free priority;
above-target tasks are allocated top-down and never raised. Distinct priority
groups keep a reserved slot while headroom exists, ties separate by creation time
and identifier, and saturated overflow keeps that deterministic tie order at the
lowest available slot rather than leaving 0..100. The changed task receives its
clamped target, repeated same-priority writes are idempotent, and sync imports
route through the add path at the default priority 50 rather than a high target.
Reads never mutate or normalize stored priorities.
**Verified**: Kanban keeps only enough vetted work ready to keep everyone busy,
and consistent small sizing prevents one item clogging the pipeline.
**Assumption**: refinement is a separate, lease-guarded activity that
produces ready tasks when the ready column is shallow, so the claim path
stays a pure query.

**Trade-offs**: more explicit policy about who may promote work to ready
and what the minimal definition of ready is (acceptance criteria, declared
touches, size, and a recorded design decision).

**Risks**: an empty ready column starving workers; over-refining far
ahead. Mitigation: a refill trigger when ready depth falls under a floor.

**Kanban comparison**: replenishment meetings and a ready-column policy;
classes of service map to priority classes.

### 3.12 Fairness

**Options**: strict priority; aging; per-stage round robin; size-aware
ordering.

**Recommendation**: aging in the ordering key plus review-first pulling.
**Assumption** (only partly verified; a public flow-control reference
exists but its body was not read): strict priority starves low-priority and
long-waiting tasks; a priority bonus that grows with waiting time avoids
this; a review item must not be starved by new implementation claims; one
large task must not block many small ones forever, so size-aware ordering
with an aging cap helps.

**Trade-offs**: aging strength is a tuning knob with no verified default.

**Risks**: aging overpowering real urgency; several workspaces sharing one
quota needing cross-workspace fairness (open).

**Kanban comparison**: classes of service with explicit pull ratios (for
example, no more than a set share of expedite items) is the established
guard against a fast lane eating the whole system.

### 3.13 Pause and manual control

**Options**: stop agents; stop only new claims; per-source pause.

**Recommendation**: one durable pause marker, read first by every pass and
every command, authoritative over any scheduled pause, with an operator
force override. Pause stops new claims and wakes; it does not kill in-flight
work or delete leases. **Verified**: the automation API has pause and
resume routes, a notification API can pause notifications, session
interrupt exists, and plugins can register commands for manual controls.
**Assumption**: scheduled and manual pause are distinct sources, manual
winning. Open: should pause also interrupt running sessions, or only stop
new work?

**Trade-offs**: in-flight work keeps consuming quota during a pause; an
explicit interrupt command covers the rare case where that matters.

**Risks**: a stuck pause marker; a pause that agents forget to read.
Mitigation: the claim command itself checks the marker, so a forgetful
agent still cannot claim.

**Kanban comparison**: a "stop the line" policy, with the explicit rule
that already-started work is finished or safely parked.

### 3.14 Observability

**Options**: logs only; logs plus a status query; metrics.

**Recommendation**: every transition (claim, renew, release, recover,
review, pause) emits one structured, redacted record with correlation
identifiers, written asynchronously and bounded. A read-only status model
answers "why is nothing moving?" by reporting, per ready item, the first
gate that blocks it (dependency, overlap, WIP, quota, pause).
**Verified**: the host's session log and event stream expose execution
steps, tool calls, failures, retries, and usage; lease objects carry holder
identity and renewal timestamps that are directly inspectable.

**Trade-offs**: extra writes per transition; bounded queues must never
reorder or block correctness-critical writes.

**Risks**: unbounded logging; leaking secrets into records. Open:
retention length and which flow metrics (cycle time, review block rate,
wait per stage) are first-class.

**Kanban comparison**: cumulative flow and cycle-time charts are standard;
the status model provides the same data in a queryable form.

### 3.15 Ready and done

**Options**: convention; checks in the transition.

**Recommendation**: entry and exit criteria checked inside the transition
that moves an item. *Ready* requires acceptance criteria, declared touches,
a size, and a recorded design decision. *Done* requires a verified head, an
approved review, and either integration or a recorded external merge.
**Verified**: a ready column holds vetted work and the done stage needs no
limit. **Assumption**: done is terminal and never reopened implicitly (a
follow-up is a new item), and archive is separate from done so the active
board stays small. Open: whether merge confirmation of a hosted change
request is polled or event-driven.

**Trade-offs**: strict transitions reject sloppy tasks early, at the cost
of friction when creating them.

**Risks**: definitions drifting between the transition code and the docs.
Mitigation: the transition table is data with one test over it.

**Kanban comparison**: explicit "definition of ready" and "definition of
done" policies.

## 4. Ports and CQRS

Three owned ports are proposed for later slices. Each has exactly one
adapter, wired only in the composition root. Production code depends on the
narrow port, never on the unowned API behind it, and tests do not mock
unowned types.

| Unowned dependency | Owned port | Adapter |
|---|---|---|
| Host session and event API | Wake/session port: subscribe to wake hints, list live sessions, start or interrupt a session | One adapter that prefers events and falls back to polling |
| Board store | Task-claim command port, plus separate read-model query ports | One store adapter |
| Worktree and git | Workspace port: create, inspect and release worktrees; detect touch conflicts | One git adapter |

### Write side (commands)

Commands: **claim**, **heartbeat**, **release**, **handoff**, **pause**.
Each is a single atomic transaction through the board command port and
compares, in one statement, the task version, the lease owner and the lease
expiry (store time). A losing command changes nothing and reports why. All
commands are idempotent on retry with the same identifiers.

### Read side (queries)

Three separate, query-only read models, each an in-process projection that
never mutates:

- **Ready view**: items that pass dependency, touch and WIP gating, in
  priority, aging and fairness order.
- **Lease-health view**: expired (dead) and stalled (stuck) claims.
- **Board-status view**: per-stage counts, limit pressure, and, for each
  blocked ready item, the first failing gate, for observability.

A read model is advisory. The claim command re-evaluates every gate itself,
so a stale read can cost a retry but never a double claim.

### Guardrail

The first implementation slice must include a concurrency test in which N
racing claimers target one task and exactly one becomes owner. That test is
the acceptance gate for slice (a) and fails if reads and writes are merged
or if the claim stops being atomic.

## 5. Trade-offs

| Decision | Gain | Cost |
|---|---|---|
| Single embedded store as claim authority | Simple, atomic, local | One host only; one writer at a time |
| Events plus polling | Low latency and correctness floor | Two mechanisms to maintain |
| Fencing counter on leases | Rejects zombie writes | Extra column and check per write |
| Board as only mailbox | Auditable, replayable | Slower than direct messages |
| One worktree per claim | Isolation | Disk and creation time |
| Prefix touch gating | Cheap, conservative | Over-serialization |
| Per-stage WIP | Review cannot starve | Tuning effort |
| Aging in order key | No starvation | Unverified default strength |
| Store-side time | No skew bugs | Every expiry check hits the store |

## 6. Risks

| Risk | Impact | Mitigation |
|---|---|---|
| Lost wake events | Idle workers, stalled flow | Mandatory polling floor; wakes are re-derivable from the board |
| Double claim during migration | Two modes work one task | Single claim authority; compare-and-set on version (section 7) |
| Clock skew between agents | Premature or late recovery | Store-side time only |
| Experimental host APIs change | Wake adapter breaks | Wake port isolates the dependency; polling adapter always available |
| Lease shorter than a silent step | Needless recovery | Fencing rejects stale writes; tune lease length |
| Writer proliferation | Busy errors, latency | One command port; bounded retry with jitter |
| Stale checkpoints | Wrong resume | Flag when branch head moved after the checkpoint |
| Fairness knobs untested | Starvation or inversion | Table-driven read-model tests; shadow comparison |
| Doc drift into internal identifiers or status | Public doc leaks process data | Content check before merge; board is the progress source |
| Research limits (no model consultation, partly verified fairness) | Weaker evidence | Evidence tags and open questions; spike before dependent slices |

## 7. Migration from the loop

The migration is staged so that at every stage there is exactly one claim
authority and a safe way back.

1. **Shadow mode.** The flat logic runs read-only beside the loop. It
   computes, at each decision point, what it would claim, recover, or hand
   off, and logs the comparison to what the loop actually did. It issues no
   commands. Exit criterion: agreement on a documented threshold over a
   documented period, with every disagreement explained.
2. **Opt-in flat mode.** A workspace can enable flat claiming through
   explicit configuration. In that workspace the loop stops claiming and
   flat workers pull. The compare-and-set version and a single claim
   authority guarantee that loop and flat modes can never claim the same
   task, even if both are briefly active. Rollback is flipping the
   configuration back; leases are the same objects in both modes.
3. **Default flat mode.** Flat becomes the default; the loop remains as an
   explicit opt-out for one release cycle.
4. **Loop removal.** The loop code is removed only after a contract test
   shows that the flat path covers every behavior the loop had (recovering
   expired leases, triaging blocked tasks, advancing review and delivery,
   filling capacity, honoring pause).

Behaviors to inventory before step 4: lease recovery, blocked-task
triage, review advancement, delivery advancement, quota handling, pause
handling, and owner liveness checks.

## 8. Follow-up slices

Each slice is a thin vertical slice with its own acceptance criteria and a
named test kind. Any slice that touches a user interface is verified in a
virtual machine only.

| Slice | Content | Test kind |
|---|---|---|
| (a) Atomic claim and lease | Claim, release, fencing counter through the board command port | Collaboration test against the port: N racing claimers yield exactly one owner (acceptance gate) |
| (b) Heartbeat and expiry recovery | Heartbeat, dead and stuck detection, conditional recovery | State-based unit test with a fake clock |
| (c) Ready-view read model | Dependency, touch, WIP, priority, aging order | State-based unit test, table-driven over dependency, touch and WIP cases |
| (d) Event wake-up with polling fallback | Wake port, event adapter and polling adapter | Contract test on the wake port run against both adapters; a true external-boundary integration test only for the spike |
| (e) Role handoff states | Handoff, checkpoint, ready and done transition table | State-based unit test of the transition table |
| (f) Opt-in flat mode beside the loop | Configuration switch, shadow comparison | Collaboration test that both modes never claim the same task, plus a shadow-mode comparison |
| (g) Loop retirement | Remove the loop after parity | Contract test that the flat path covers every loop behavior |

The pause command (with the marker check inside every command) and the
board-status read model are folded into slices (a) and (c) respectively,
unless their size warrants a separate slice.

## 9. Open questions

1. Are the host's automation triggers stable enough to depend on, and what
   delivery guarantee do events give on reconnect? (Spike for slice (d).)
2. How many writer processes will exist, and is a busy timeout with bounded
   retry enough?
3. Should review have a separate WIP limit from implementation, and does a
   quota wait count against a limit?
4. Is touch overlap a path-prefix test or a glob test, and how are renames
   and generated files treated?
5. How long should a lease be relative to the longest silent tool call, and
   who renews when no session is alive?
6. What is the retry budget before a human is needed, and is an interrupted
   session resumable or always replaced?
7. What is the maximum checkpoint size, and should a checkpoint be flagged
   stale when the branch head moved?
8. Is steer or queue the right delivery for wake prompts?
9. Is rebase or merge preferred before review?
10. How long may a review wait before a lower reviewer tier is used?
11. How strong should aging be, and is cross-workspace fairness needed when
    workspaces share quota?
12. Who may promote work to ready, and what is the minimal definition of
    ready?
13. Should pause also interrupt running sessions?
14. What retention and which flow metrics are first-class?
15. Is hosted change-request merge confirmation polled or event-driven?
