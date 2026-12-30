# Loop pause and resume

Audience: oc-fleet users and contributors who operate or modify the automatic
loop. This guide explains the pause marker, how ticks and context maintenance
behave while paused, and how to pause, resume, or force a tick.

Pause is engine state, not a conversation state. Automatic fleet ticks stop when
the *effective pause* is active. Two sources feed it: the manual pause marker
(the only thing an operator can set or clear) and the optional peak-hour
schedule described below. The loop never keeps a private stop flag and never
refuses ticks one by one: an automatic (non-forced) tick that begins during an
effective pause resolves once through the tick protocol, acknowledges the
pause, and ends without board work; a forced tick proceeds with board work.

## The marker

The engine keeps the pause marker at `.fleet/loop/paused`. It is a JSON file:

```json
{
  "paused": true,
  "reason": "user requested",
  "paused_at": "2026-01-02T03:04:05Z"
}
```

- `paused` is always true in a live marker.
- `reason` explains why ticks are paused and is shown in status and the UI.
- `paused_at` is the UTC time the pause was recorded.

A missing marker means no manual pause; whether ticks run then depends on the
effective pause (the peak-hour schedule can still hold them). A legacy or
corrupt marker still counts as paused with no reason, so an interrupted upgrade cannot silently resume an
intentional stop. Resuming deletes the marker; nothing else clears a pause.

## One source of truth

Every tick producer and every loop entry point reads the same effective pause
(the manual marker first, then the derived peak-hour state):

1. The engine `loop_preflight` response reports `paused` and `paused_reason`.
2. The plugin `runTick` refuses admission before it creates a session or sends
   a prompt when `paused` is set and the tick is not forced.
3. The engine `loop_ticker` denies a claim while paused, so a stale or
   duplicated ticker cannot acquire the lease.
4. `loop_status`, `loop_decision`, and `fleet_status` report the pause and its
   reason. Automatic decisions wait instead of ticking.
5. The periodic tick loop calls the same `runTick` guard, so a pause stops both
   manual and timer-driven admission.
6. The legacy `fleetd loop` and `fleetd once` producer reads the same effective
   pause through its board-status port before spawning. While paused it skips the
   automatic `opencode run ... fleet tick` spawn and reports `paused` with the
   reason; after resume it spawns and reports ticks normally. `--force` bypasses
   that spawn suppression and queues the distinguishable `fleet tick (forced)`
   prompt, so the loop calls `fleet_tick({ "force": true })` and proceeds,
   matching operator forced ticks. An explicit `--prompt` still overrides the
   text of either prompt.

`fleet_status` keeps `needs_tick: false` while paused and reports `paused` plus
`paused_reason` (and the reason in `reasons`). The TUI and GUI show `PAUSED`
with the reason and render the tick line as suppressed rather than as idle
work. Waiting for a user form or a busy session does not hide the pause.

## Context maintenance while paused

Compaction is maintenance, not a tick. The pause marker stops board work, not
context bounding.

- The plugin checks the Fleet loop's context on every 15-second ticker poll.
  While running, the normal admission path measures context and asks the engine
  for a decision. While paused, the engine denies the ticker claim, so the
  plugin runs the same context check through a paused-maintenance path instead.
- The threshold is the engine's `ContextLimit` (350,000 tokens, measured from
  the last assistant message's input, cache-read, output, and reasoning
  tokens). At or above it, an idle session is compacted in place and continues
  in the same session.
- Maintenance is serialized per root. Inside one plugin instance, a per-root
  in-flight flag stops the periodic timer and a manual paused `fleet_tick` from
  compacting at the same time. Across plugin instances, a lease at
  `.fleet/loop/maintenance.lock` lets only one instance compact a root at a
  time; the others skip that poll instead of queueing a second compaction. The
  same lease serializes the compaction that an admission tick performs before
  it prompts the loop, so maintenance and admission cannot compact concurrently.
  An instance takes the lease only immediately before it compacts, never on a
  poll that only reads status.
- Acquisition is atomic: the lease file is created exclusively (`O_EXCL`) with
  the owner's token. An existing lease is inspected before it is moved: it is
  reclaimed only after its file mtime is ten minutes old, so a live holder, an
  empty file, or an unreadable lease is never cleared early. A confirmed-stale
  lease is captured under a name unique to the attempt, and the captured record
  is checked again; if a live lease replaced it in the meantime, it is restored
  with a hard link so the restore can never overwrite a newer holder (the newer
  holder keeps the path, and the captured copy is dropped). Release captures
  the file the same way and deletes it only while it still names the caller, so
  an expired instance cannot delete a replacement holder's lease; a record that
  is not the caller's is put back unless a newer holder already took the path.
  If release or reclaim fails, the root is not stranded: the in-flight flag is
  always cleared, the lease ages out after ten minutes, and the next poll
  retries.
- Repeated failed paused compactions back off per root within each plugin
  instance: the first failure waits one poll (15 seconds), then the delay doubles
  up to five minutes. Separate instances keep their own failure state and retry
  independently, while the lease still prevents overlapping compactions. A
  failure is logged when its message first appears or changes; identical retries
  stay quiet. A successful compaction clears the backoff.
- A working, waiting-for-user, or queued-tick session is not compacted
  mid-turn; the next idle poll compacts it. The queued-tick edge is deliberate:
  an automatic `fleet tick` that is already queued keeps the session in
  `queued_tick`, so maintenance waits for that turn to resolve to an idle
  session instead of compacting under a pending turn. If the queued prompt
  never becomes an idle turn (for example it is cancelled), maintenance keeps
  waiting until the session's last message changes; the next idle poll then
  compacts.
- The paused-maintenance path never creates a Fleet loop, prompts the loop,
  or performs board work. Automatic ticks stay suppressed until resume.

Because the poll path does the work, there is no separate `fleet_compact` tool
or operator command: the engine owns the threshold and the plugin applies it in
every workspace.

This is shared behavior: it lives in the plugin and engine that every workspace
loads, not in a workspace's `.fleet/config.json` or board state. Installing or
upgrading the plugin/engine applies the same bound to every workspace.

### Applying an update

After updating a checkout, rebuild and reload the installed plugin and engine:

```sh
./install.sh
```

`install.sh` publishes the engine to `artifacts/engine` and builds the plugin
GUI. Reload OpenCode (or restart the service process) so the new plugin source
and engine process are loaded. The next 15-second poll applies the bound in
every open workspace; no per-workspace configuration is required. The same
reload applies the per-root maintenance lease and failure backoff, so every
workspace served by the plugin gets serialized paused compaction.

## Tick protocol

Every automatic tick is exactly the prompt `fleet tick`; an explicit operator
tick uses the distinguishable prompt `fleet tick (forced)`. The loop begins
every tick by calling the `fleet_tick` tool, which reads the same pause marker
through `loop_preflight`. A forced tick calls it with
`{ "force": true }`:

- `{ "action": "proceed", "paused": false }`: continue with normal board work.
- `{ "action": "paused", "paused": true, "reason": "..." }`: reply once with
  `Fleet tick acknowledged; automatic ticks are paused: <reason>.`, do no board
  work, and end the turn.
- `{ "action": "error", "reason": "..." }`: report the reason once and end the
  turn without board work; the pause state is unknown.

An automatic (non-forced) tick that was already queued when the pause landed
therefore resolves to one acknowledgement. It is not a refusal, it does not
create a conversational stop state, and no further automatic tick is admitted
while the marker exists; a forced tick instead proceeds with board work.

## Blocked-task triage on every tick

When a tick proceeds with board work (every automatic tick that is not paused,
and every forced tick), the loop triages each blocked task instead of only
reporting it. A task stays blocked only when it needs a true user decision
(irreversible or destructive action, product-intent conflict, spend, or a legal
or security question); it is tagged `needs-user-decision` with one precise
question. Every other blocked task is resolved in that tick: unblocked or
retried when the cause is gone, split into thin tasks, given a prerequisite task
that removes the cause, sent back to the architect when scope changed, or
cancelled when obsolete. A task blocked by the retry limit is split or
re-scoped. Quota or model unavailability never blocks a task; it waits in its
lane. Triage runs before dispatch and again after it, because dispatch can
block a task (for example at the retry limit); work released by the second pass
is dispatched in the same tick while slots are free, and the
triage and dispatch loop continues until no eligible work or free slot remains.
Retries of an unchanged task are bounded, not the number of rounds. A block reason is a claim, not a fact: each tick
re-verifies it against current evidence (board state, git HEAD and origin, the
installed plugin version, and dependency status) before keeping or re-applying
it, never blocks a freshly unblocked task from old checkpoint text, and every
block cites evidence gathered that tick, which the tick report names. While the
loop is paused no triage runs, because a paused tick does no board work. The board shows which tasks are blocked and why.

## Pausing

Use the `fleet_pause` tool from an agent:

```text
fleet_pause({ "reason": "maintenance window" })
```

Or use `/fleet pause` from the command palette. The pause path:

- writes the marker with the reason (default `user requested`);
- stops new tick admission immediately at the engine, the plugin guard, and the
  periodic timer;
- from the TUI or GUI, cancels queued `fleet tick` and `fleet tick (forced)`
  prompts through the real OpenCode inbox API; only prompts whose text is
  exactly one of those is cancelled, never a user message;
- from the server-side `fleet_pause` tool, attempts to end the current loop turn
  with a best-effort interrupt; the pause marker remains authoritative, so a
  tick that is already queued at that moment resolves through the tick protocol.
  OpenCode exposes inbox cancellation only to the TUI/GUI clients;
- leaves the Fleet loop and worktrees in place.

The loop agent, the root fleet agent, and the user all use the same mechanism.
No agent may invent a private stop flag in its session or refuse a tick because
a previous turn said "stopped".

## Resuming

Use `fleet_resume` or `/fleet resume`. Resuming removes the manual marker and returns the effective
pause: `paused: false` normally, or `paused: true` with the reason when the
peak-hour schedule still pauses automatic ticks (the plugin then says so
instead of announcing that ticks resumed). The next eligible tick performs normal work exactly once. It
does not replay every tick that was suppressed during the pause, and it does
not need a new session: session restart or rotation preserves the marker and
therefore preserves an intentional stop.

## Peak-hour auto-pause

Peak-hour auto-pause is opt-in. When `peak_hour_auto_pause` is missing or
`false` in `.fleet/config.json`, nothing changes. Set it to `true` to pause
automatic ticks during the default peak windows, evaluated in UTC (never local
time, so daylight-saving changes do not move it):

| Days (UTC) | Window (UTC) |
| --- | --- |
| Monday to Friday | `01:00` up to but not including `04:00` |
| Monday to Friday | `06:00` up to but not including `10:00` |

Windows are half-open: `00:59:59` is outside, `01:00:00` is inside, and
`03:59:59` is the last second inside the first window. Saturdays and Sundays
are never paused, and the weekday is the UTC weekday of the instant, so
`01:00` to `04:00` on a UTC Monday is Sunday evening in North America.

For reference, against fixed Eastern Standard Time (UTC-5, ignoring daylight
saving), `01:00-04:00` UTC Monday to Friday is `20:00-23:00` EST the previous
day (Sunday to Thursday), and `06:00-10:00` UTC Monday to Friday is
`01:00-05:00` EST the same day. This is documentation only; the schedule is
always computed in UTC.

To customise, use an object:

```json
{
  "peak_hour_auto_pause": {
    "enabled": true,
    "days": ["mon", "tue", "wed", "thu", "fri"],
    "windows": [{ "start": "01:00", "end": "04:00" }]
  }
}
```

`days` takes `sun` to `sat`; `windows` take 24-hour `HH:mm` times, where `end`
may be `24:00`, `start` must be before `end`, and a window cannot cross
midnight (split it in two). Overlapping or adjacent windows are merged, so the
reported resume time is the end of the continuous paused span. Omitted `days` or `windows` use the defaults. An
invalid schedule is reported with a clear message naming the offending field
while the option is enabled. To roll back, set `"peak_hour_auto_pause": false`
or remove the key.

A malformed `peak_hour_auto_pause` value (for example a number, a string, or
an object with the wrong field types) is never treated as enabled and never
rewritten as `true`. Automatic ticks keep running, the board status lists a
`peak-hour config invalid: ...` reason, and rewriting the config (for example
by re-running project init) preserves the value exactly as written until you
fix it.

Behaviour during a peak window:

- status and preflight report `paused: true` with a reason such as
  `peak hours (01:00-04:00 UTC); auto-ticks resume at 04:00 UTC`, and automatic
  ticks and new worker spawns wait;
- a manual pause always wins: its marker and reason are never overwritten, and
  `fleet_resume` only clears the manual marker, so it does not lift a scheduled
  pause;
- forced ticks, context maintenance, and work already in flight are unchanged;
- the schedule is derived on each check and never written to the marker, so the
  loop resumes by itself when the window ends, with no cleanup;
- if the configuration cannot be read (including access denied) or fails
  validation, scheduled pausing is skipped rather than stopping the fleet, and
  the failure is reported as `config_diagnostic` in the preflight, loop status,
  and loop decision results;
- the engine logs one `engine.peak_hours.decision` event each time the state
  changes, whether observed through preflight, status, or an automatic tick
  admission; an always-disabled schedule logs nothing. The event carries only `state` (`paused` or `running`) and the window.

## Filling free capacity on every tick

When a tick proceeds, the claim loop is the first board work, ahead of any
review or delivery pass. The loop fills every free worker slot in that same
tick. It reads the free slots from `fleet_status`, then claims one ready task per
slot, runs the design step for it, and launches its worker. It stops when the
capacity budget is full or a claim returns no task. The loop never postpones a
ready task to limit load while free slots remain.

A task can still be skipped, and the tick report states why. The reasons are an
unmet dependency, a `touches` overlap with an active task (the report names that
task), exhausted quota or capacity budget, and an exhausted retry limit. A task
with empty `touches` receives them from its design decision when it is claimed,
so it is not treated as overlapping everything. "Nothing needs action" is only
reported after a claim attempt returned no task.

### Claim violation

Each admitted tick records how many claims it was required to attempt
(`required_claims`: the lesser of the claimable ready tasks and the free
slots). An unforced paused tick requires none. The engine's `claim` and
`claim_next` commands record a claim attempt before they run, whatever the
result: a task claimed, no eligible task, or an error. Any attempt satisfies the
requirement.

When the tick is recorded (`loop_tick`) with required claims and no attempt, the
loop state keeps a violation and `loop_status` reports it as additive, nullable
fields:

```json
{
  "claim_violation": "claim_not_attempted",
  "claim_violation_at": "2026-01-02T03:04:05Z"
}
```

Both fields are `null` otherwise, and loop state files written by older
releases load with no violation. A claim attempt recorded afterwards clears the
violation, and the next admitted tick resets the attempt flag, so an attempt
from an earlier tick never satisfies a later one. Status, decision-wait, and
stall queries only read this state; the attempt, tick, and reset commands write
it under the loop state lock.

When the Fleet loop looks stalled (busy, silent for `loop_stall_minutes`) and
a violation is recorded, the first due `loop_stall_observe` reply carries
`"nudge": true` with `"restart": false`, asking the host to re-prompt the loop.
The next due observation, after another full threshold of silence, returns
`"restart": true` as usual. One nudge is sent per stall episode; without a
violation the reply never nudges and behaves as before.

## Owner liveness on every tick

When the tick proceeds, `fleet_tick` also reconciles in-progress tasks with the
host. The plugin reads each owner session through its read-only session query
port and sends one reading per task to the engine, bound to the claim it observed (owner
session, lease, and attempt count): `alive`, `missing` (the
host reports its typed session-not-found error for that session, or it is
archived), `idle` (with the instant it
went idle), or `unknown`. The engine decides: a task whose owner is `missing`,
or `idle` for longer than `owner_idle_grace_minutes` (default 10), is requeued
immediately instead of waiting for its lease to expire. Its worktree and
checkpoint are kept, and a task that has used all its attempts is blocked
instead. The engine re-checks inside its write that the task still carries the
observed claim and an unexpired lease, so a task reassigned or renewed after
the reading is left alone. `alive`, `unknown`, and any other lookup failure
(a generic 404, a missing location, a timeout) never release a task. The reply
adds `owners` (each in-progress task's `liveness` and `disposition`:
`requeued`, `blocked`, `alive`, `idle`, `missing`, or `unknown`, taken from the
readings before recovery so released tasks stay listed) and
`dead_owner_requeued` (the ids released this tick). A `plugin.tick` log event
with action `dead_owner_requeued` or `dead_owner_blocked` and the task id is
emitted per released task, on every recovery path. The same
reconciliation runs in `fleet_recover` and `fleet_model_recover`, and
`fleet_status` reports each in-flight task's `owner_liveness`. A paused,
unforced tick does not reconcile.

## Forced ticks

An explicit forced tick (`/fleet run` or `runTick(root, true)`) still executes
while paused. It queues the distinguishable prompt `fleet tick (forced)`, and
the loop calls `fleet_tick({ "force": true })`, which returns `proceed` even
while the marker exists. It is an operator request, not automatic admission,
and it does not clear the marker. Automatic ticks stay suppressed until
resume.

## Restarting the Fleet loop

`fleet_loop_restart` stops the Fleet loop and starts a fresh one
with an empty context. Unlike `fleet_model_recover`, it replaces the loop
even when its model already matches the configuration, which is useful when the
loop context has grown stale or confused.

A call that names `release_pending_create` does not restart anything: it only
releases a stuck pending create (see "Releasing a stuck pending create").

How it works:

1. A read-only preflight runs before the restart joins any in-flight loop
   operation and before it takes either the maintenance lease or the loop
   lease. It reads configuration and discovers the Fleet loop through its
   read-only discovery port. When discovery finds a Fleet loop, it asks the
   engine (`loop_restart_plan`) to arbitrate with a compare-and-swap. The
   optional `expected_session` input is the session ID the caller wants to
   replace.
2. When discovery found a Fleet loop, the engine answers `needs_session` (the
   live Fleet loop matches the expected session ID, or none was named),
   `already_replaced` (the live Fleet loop differs from the expected session ID,
   so another restart already happened), or `no_session` (nothing is tracked;
   the next tick starts one). `already_replaced`, a target-bound `no_session`,
   configuration errors, discovery failures, and arbitration failures return
   from this read-only preflight without taking either lease or writing host,
   storage, or engine state. When discovery finds no target, the preflight does
   not ask the engine; it continues to the leased cleanup in step 4 and returns
   `no_session` only after that cleanup and a fresh arbitration under the
   leases.
3. On `needs_session`, and on the no-target continuation, the plugin joins the
   per-project loop operation, acquires the maintenance lease, then the loop
   lease, re-discovers the Fleet loop, and re-plans a discovered target before
   issuing target-bound commands. If the target changed or disappeared, or a
   Fleet loop surfaced when the preflight saw none, the restart stops and
   reports a retry; it does not adopt, retire, or replace the changed or late
   target and does not report `already_replaced`.
4. Reconciliation is bound to the concrete target when one exists. With no
   target, restart still takes the maintenance and loop leases and reconciles
   with no target before asking the engine to arbitrate: reconciliation may
   retire fenced sessions and archive or clear a pending replacement candidate
   before returning `no_session`. It never adopts, retires, or replaces a Fleet
   loop that surfaces during that cleanup. Fenced cleanup covers every fenced
   session id, parentless retirement retires only a sole live Fleet loop with
   no pending create, and a changed target stops before any adoption or
   retirement. Candidate cleanup is bound to the candidate and lifecycle
   generation observed by that reconciliation: a generation mismatch returns
   `stale` before any host archive or clear call. An unresolved pending create
   stays pending: empty listings are not proof that a delayed host create cannot
   still commit, so reconciliation reports the pending create id and how to
   release it (see "Releasing a stuck pending create" below) without releasing
   it.
5. Before retiring the old Fleet loop the plugin settles any retained
   replacement candidate, resolves an eligible host parent for the replacement,
   and rejects a duplicate Fleet loop. Replacement checks are strict: an
   unretired target must still be the found live Fleet loop, and a retired
   target requires an empty discovery. The plugin then fences and retires the
   old loop first (fence, interrupt, archive), settles its quota stop, reserves
   and creates the replacement, requires strict `loop_place` acknowledgement
   before recording tracking, the applied-model marker, or clearing the
   replacement candidate, and prepares it under the new parent. A refused or
   lost placement reply fails the restart: the created session is archived and
   the candidate record is kept for cleanup. Ensure and rotation keep the
   candidate for adoption when placement fails. If retirement or creation
   fails, no second Fleet loop is left live.
6. Rotation targets only the exhausted Fleet loop id, refuses when that exact
   id is no longer the live Fleet loop, retires only that id, and creates its
   replacement under the same lease hold.
7. A restart whose old Fleet loop was already retired reports `previous_session`
   and never claims the retired loop was left unchanged. A retired id is never
   reported as the current session. The result says no replacement is live only
   when reconciliation observed none or a typed create refusal proved no session
   was created; if another Fleet loop is live it names that loop; otherwise it
   reports that the replacement state could not be confirmed. It says the live
   Fleet loop was left unchanged only when nothing was retired. If no
   replacement is live after retirement, the result is `no_session` (or
   `failed` when cleanup or arbitration failed) and says the previous Fleet
   loop was retired. The next tick starts a fresh loop when needed;
   `fleet_model_recover` follows the same rule and distinguishes a retired
   Fleet loop from a verified empty project.

Guarantees:

- Loop operations for one project run one at a time. Only concurrent restarts
  with the same `expected_session` share a single in-flight restart and its
  reply, so exactly one replacement is created. A model recovery, a stall
  watchdog replacement, a pending create release, or a restart with a different
  expectation waits its turn and checks its target again. A call that finds
  another plugin instance holding the lease returns `busy`. A stale restart that
  returns from the read-only preflight records no maintenance-lease acquisition,
  write RPC, storage write, or host mutation.
- Board state, checkpoints, leases, and in-flight worker sessions are never
  modified, except for tasks claimed by the retired Fleet loop itself (see
  "Fencing the retired Fleet loop" below); workers orphaned by the
  replacement are reconciled afterwards through the normal owner-liveness path.
- The pause marker is read only and reported as `paused`; restarting never
  pauses or resumes the loop.
- A pending create reservation is released automatically only when the
  installed host returns one of the explicit refusal allowlist errors
  (`InvalidRequestError`, `SessionNotFoundError`, `UnauthorizedError`).
  Timeouts, transport failures, unknown errors, and complete empty session
  listings keep the reservation pending, because the host create is not
  idempotent and a delayed request can still commit after an empty listing. When
  the delayed host session appears, discovery resolves the pending create to
  that session and adopts it. The only other release is the explicit,
  operator-confirmed one described below.
- A successful model recovery, ensure, or rotation may leave the engine's
  committed replacement-candidate record in place until a later restart,
  rotation, or startup cleanup settles it; the record names the live Fleet
  loop and does not create a duplicate.

If the process stops after the old session is archived and before the
replacement's create is reserved, the next eligible automatic tick (or
`/fleet run`) creates a Fleet loop. `fleet_model_recover` does not: it never
creates a Fleet loop when none is live. If it stops after the create is
reserved, the reservation stays pending: the next tick adopts the session if
the host did create it, and otherwise refuses until the reservation is released.

### Timer tick failures and recovery without a loop

Each automatic poll claims the ticker, watches for a stalled Fleet loop,
maintains a paused loop's context, and starts a tick. When any of these fails,
the plugin logs the reason when it first appears or changes, and reports it as
`last_tick_error` in the loop state, `fleet_status`, and `fleet_models`.
Several current failures are joined with `; `. A failure clears when the same
step next succeeds. Expected skips, such as a paused Fleet or an engine `wait`
decision, neither set nor clear a tick failure. The values are kept in memory,
so a plugin reload forgets them.

When agent model settings changed and no Fleet loop is live,
`fleet_model_recover` applies them and updates the previously recorded routing
fingerprint, which clears the reported drift. It creates no Fleet loop.

### Releasing a stuck pending create

A crash between reserving a create and the host creating the session, or a
failed create that the host did not explicitly refuse, can leave a pending
create with no session behind it. Ticks, recovery, rotation, and a plain restart
never release it. To release it:

1. Restart the OpenCode host. This is required: it ends any create request that
   is still in flight.
2. Run `fleet_loop_restart` with `release_pending_create` set to the pending
   create id named in the error, and `confirm_host_restarted` set to `true`.
3. Wait for the next eligible automatic tick, or run `/fleet run`, to start a
   new Fleet loop. `fleet_tick` does not create one.

The release creates no Fleet loop and retires nothing. It runs only when the
confirmation is present, the id matches the pending create, and a complete
session listing shows no Fleet loop for the project. A release without
confirmation or with a different id is refused before any lease is taken. The
release itself runs under the maintenance and loop leases, is rejected as stale
if the loop lifecycle changed in the meantime, and lists sessions again
afterwards. If nothing is pending, nothing is released.

The plugin cannot verify that the host was restarted. If the confirmation is
wrong and the old request still commits, a second Fleet loop can appear after
the replacement is created. Discovery then either reports that several Fleet
loops exist and refuses to adopt, retire, or rotate one, or keeps using the
tracked Fleet loop and refuses to restart or replace it while the extra one is
live. Archive the extra Fleet loop to resolve this.

The restart RPC accepts the same two inputs.

### Fencing the retired Fleet loop

Every path that retires a Fleet loop (restart, model recovery, rotation)
first fences it in the engine (`loop_fence`), then stops its in-flight turn,
and only then archives it:

- The fence is stored durably in the loop lifecycle record. From that moment
  the engine refuses claims and tool calls from
  the retired session with the error code `loop_fenced`, before any state is
  touched. A tick report or decision from the old turn is dropped by the
  plugin, which tracks retired sessions. A fence that cannot be stored aborts the restart and leaves the old
  session untouched.
- Tasks the retired session had already claimed are released back to ready
  immediately, even when the host still reports the session alive. Recovery
  releases any such task that appears later.
- The plugin interrupts the old host turn (a failed interrupt is logged and
  does not stop the restart, because the fence already blocks every effect),
  and an old tick that finishes afterwards posts no report and does not clear
  the tick slot of the replacement.
- The replacement is recorded as the loop placement (`loop_place`); the engine
  refuses to place a fenced session.
- The engine remembers the 64 most recently fenced sessions.

### Restarting from the board

The graphical board has a **Restart Fleet loop…** action in its Fleet loop
menu. The terminal board has a `[ restart loop ]` control in the action row of
every layout (side panel, popup, and task detail), a `/fleet restart-loop` slash
command (alias `/fleet restart`), and the palette entry
**Fleet: Restart Fleet loop**. All of them call the same restart contract. The
terminal control is available whenever the workspace board is available (the
slash command and palette entry remain available even before a board exists).
The board passes the Fleet loop state it last read as the expected session, so
a stale view cannot replace a newer Fleet loop: its restart returns
`already_replaced` from the read-only preflight before taking the lease or
writing any host or engine state. The result appears as a notification:

| Result | Notification |
| --- | --- |
| `restarted` | `Fleet loop restarted.` (adds `The previous Fleet loop could not be retired.` when the old loop could not be retired). |
| `already_replaced` | `Fleet loop already replaced. Nothing was changed.` |
| `busy` | `Another Fleet loop operation is running. Try again.` |
| `no_session` | `No Fleet loop is running. Run a tick first.` |
| `failed` | `Fleet loop restart failed. Check Fleet loop status, then try again.` |
| `config-error` | `Fleet loop restart failed. Check the Fleet loop model configuration.` |

The `failed` notification is intentionally generic; the structured restart
result and Fleet loop status carry the retry detail, including whether a
previous Fleet loop was already retired.

The control ignores repeated clicks while a restart runs, and the board
refreshes afterwards.

## Test coverage

Focused tests cover the marker format, legacy and corrupt markers, pause
reason propagation, paused status and forced status, tick admission in the
plugin, the `fleet_tick` paused acknowledgement, resume admitting exactly one
tick, background timer suppression, `fleet_pause`/`fleet_resume` tools, the
legacy `fleetd` producer's pause suppression, forced prompt, and resume, plus the
TUI/GUI pause lines and tick-only inbox clearing. No test relies on a real timer
or a long-lived session. Paused context maintenance is covered for the generic
workspace path: compaction at the limit, no session, another project's session,
a non-paused engine, missing or non-positive limits, below-limit usage, failed
status/context/decision reads, non-compact decisions, paused tick admission,
and disposal. Serialization is covered by concurrent timer/manual triggers
issuing one compaction and by two plugin instances sharing the maintenance
lease; stale, corrupt, unreadable, and unwritable leases are covered at the
file boundary. Failed compactions are covered for the backoff, log-on-change,
and success-reset behavior. The engine decision is covered for paused idle,
below-limit, and working sessions.

## Stalled loop recovery

A loop turn can stay busy without making progress, for example when a tool call
inside the turn never returns. While that turn is outstanding the poll skips
every tick, and a finished worker does not wake the loop, so work waits until
someone restarts the loop by hand.

A stall watchdog now does that restart. On each poll the plugin reads the loop
session through its read-only session query port (busy state, last update, open
forms) and reports it to the engine. The engine decides. It treats the loop as
stalled only when all of these hold:

- the board has actionable work that needs a tick, no task is in flight, and
  the loop is not paused;
- the session is busy and has shown no activity for longer than
  `loop_stall_minutes` (default 10), counted from the later of its last
  activity and the moment the engine first saw actionable work for that
  session;
- no form is waiting on a person.

If the host cannot report the session, the engine treats the loop as unknown
and never restarts it. A stalled loop is replaced through the same path as
`fleet_loop_restart`, which keeps the pause marker, and the old turn is
interrupted so it cannot keep blocking ticks. After a request the engine waits
one more threshold before asking again. Set `loop_stall_minutes` to `0` to
disable the watchdog.

`fleet_status` reports the watchdog as `loop_stall` (state, threshold, seconds
of silence, session, last outcome), and `fleet_doctor` adds a `loop_stall`
check that fails while the loop is stalled. Each restart request and each
reported restart outcome is logged as the warn-level `engine.loop.stall` event
with the action, state, threshold, seconds of silence, and the restart outcome
when reported. Nudge-only and ordinary observation decisions emit no stall
record. The Fleet loop's session ID never appears as a raw log attribute; it is recorded
only as the hashed session reference.

### Refreshing a stale loop context

A long-lived Fleet loop accumulates context that can go stale: it may keep
quoting a block reason for a task that was since unblocked. The engine
therefore also decides, deterministically, when to replace the Fleet loop
with a fresh one. On each poll the plugin sends `loop_refresh_observe` with the
facts only the host knows: `context_age_ms`, `context_tokens`, and
`tool_in_flight`. A field the plugin cannot read is left out and counts as
unknown, never as zero or false. The engine adds the board facts itself.
The one exception is `architects_in_flight`: the plugin does not report it,
because architects run as in-progress tasks and are already counted in the
worker total. The engine therefore treats an absent value as zero, and a
reported value is used as given.

The decision has three outcomes:

- **Keep**: the context is younger than `loop_refresh_age_minutes` (default
  240), smaller than `loop_refresh_max_tokens` (default 150000), and the set
  of blocked tasks is unchanged since the session began. Set a limit to `0` to
  disable that check.
- **Defer**: the context is stale but a safe point has not arrived. The
  reason is one of `workers_in_flight`, `reviewers_in_flight`,
  `architects_in_flight`, `delivery_pending`, `merge_pending`,
  `tool_in_flight`, or `unknown_field` (any needed fact is missing).
- **Refresh**: the context is stale and nothing is running, pending, or
  mid tool call. The loop is replaced through the same restart path as
  `fleet_loop_restart`, which keeps the pause marker. Work in flight is never
  interrupted or cancelled.

`fleet_status` reports `loop_refresh` with `last_deferral_reason`,
`deferred_since`, and `max_deferral_exceeded`. The last flag turns true when a
deferral has lasted `loop_refresh_max_deferral_minutes` (default 60; `0`
disables the warning), which usually means a host fact is never reported.
Reading status does not advance any timer.

The agent prompts treat context compression as optional: if the `compress`
tool is missing or fails, the agent records a checkpoint and ends the turn
instead of retrying.

## Claim contract in status and tick results

`fleet_status` and the tick result (`needs_tick`, which embeds the same status
under `status`) report two read-only fields so a loop cannot mistake a board
with claimable work for an idle one:

- `claimable_ready`: ids of ready tasks a claim would accept right now, in
  highest-numeric-priority-first order (priority descending, then creation time
  ascending, then identifier ascending). A ready task is claimable when its
  dependencies are done,
  its retry budget is not spent, capacity allows it, it is not waiting for
  quota, and its touches do not overlap work in flight. A task with empty
  touches is claimable when nothing in flight overlaps it; with no touches it
  never overlaps anything.
- `required_claims`: `min(claimable tasks, free slots)`, where free slots are
  the task cap minus tasks in flight (zero while capacity is hard-blocked). It
  is `0` while the loop is paused, unless the tick is forced.

Both fields are computed from the same claimable set as the `claimable` flag on
each `ready` entry, and computing them writes nothing.
