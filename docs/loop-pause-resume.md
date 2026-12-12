# Loop pause and resume

Pause is engine state, not a conversation state. The only supported way to stop
automatic fleet ticks is the engine pause marker. A loop agent that receives a
`fleet tick` prompt must treat it as work; it must never reply with a
conversational "stopped" message and refuse ticks one by one.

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

A missing marker means running. A legacy or corrupt marker still counts as
paused with no reason, so an interrupted upgrade cannot silently resume an
intentional stop. Resuming deletes the marker; nothing else clears a pause.

## One source of truth

Every tick producer and every loop entry point reads the same marker:

1. The engine `loop_preflight` response reports `paused` and `paused_reason`.
2. The plugin `runTick` refuses admission before it creates a session or sends
   a prompt when `paused` is set and the tick is not forced.
3. The engine `loop_ticker` denies a claim while paused, so a stale or
   duplicated ticker cannot acquire the lease.
4. `loop_status`, `loop_decision`, and `fleet_status` report the pause and its
   reason. Automatic decisions wait instead of ticking.
5. The periodic tick loop calls the same `runTick` guard, so a pause stops both
   manual and timer-driven admission.

`fleet_status` keeps `needs_tick: false` while paused and reports `paused` plus
`paused_reason` (and the reason in `reasons`). The TUI and GUI show `PAUSED`
with the reason and render the tick line as suppressed rather than as idle
work. Waiting for a user form or a busy session does not hide the pause.

## Pausing

Use the `fleet_pause` tool from an agent:

```text
fleet_pause({ "reason": "maintenance window" })
```

Or use `/fleet pause` from the command palette. The pause path:

- writes the marker with the reason (default `user requested`);
- drops the loop session's queued prompts through the host inbox, so a
  `fleet tick` that was already queued cannot start after the pause; if the
  host cannot clear the inbox, the plugin defers an interrupt until the pause
  tool result returns and ends the turn instead;
- leaves the loop session and worktrees in place.

The loop agent, the root fleet agent, and the user all use the same mechanism.
No agent may invent a private stop flag in its session or refuse a tick because
a previous turn said "stopped".

## Resuming

Use `fleet_resume` or `/fleet resume`. Resuming removes the marker and returns
`paused: false`. The next eligible tick performs normal work exactly once. It
does not replay every tick that was suppressed during the pause, and it does
not need a new session: session restart or rotation preserves the marker and
therefore preserves an intentional stop.

## Forced ticks

An explicit forced tick (`/fleet run` or `runTick(root, true)`) still executes
while paused. It is an operator request, not automatic admission, and it does
not clear the marker. Automatic ticks stay suppressed until resume.

## Test coverage

Focused tests cover the marker format, legacy and corrupt markers, pause
reason propagation, paused status and forced status, tick admission in the
plugin, background timer suppression, `fleet_pause`/`fleet_resume` tools, and
the TUI/GUI pause lines. No test relies on a real timer or a long-lived session.
