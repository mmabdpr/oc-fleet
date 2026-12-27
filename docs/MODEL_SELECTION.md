# Model and effort selection

The engine exposes two operations for choosing which model and reasoning
effort each role runs on. Selections are stored in the workspace's
`.fleet/config.json` (`agent_models`, `review_models`, `effort_pins`).

## Roles

Ten roles are covered: the seven agent roles (`fleet`, `fleet-loop`,
`architect`, `worker`, `reviewer`, `verifier`, `scout`) and the three reviewer
tiers (`primary`, `secondary`, `fallback`). Effort can be set for `primary`,
`secondary`, `fallback`, and `architect`.

## Operations

### `model_selections` (query)

Returns the effective selection for every role. It reads the accepted config
and never writes it or touches the live Fleet loop.

- `roles`: per role, the resolved `model`, `effort`, `source`, and any
  `conflicts`.
- `conflicts`: global agent model overrides that disagree with the repo
  config, each with the file that declares it. The repo config always wins; a
  global override never changes the model a role runs on.
- `effort_levels`: the accepted effort levels.
- `needs_recovery` and `recovery_hint`: set when the optional `loop_model`
  parameter (the model the live Fleet loop currently runs on) differs from the
  resolved `fleet-loop` model. The hint names `fleet_model_recover`.

### `set_model_selections` (command)

Parameters: `models` (role to `provider/model#variant`), `efforts` (role to
effort level), and the optional `loop_model`. Roles that are omitted keep their
current value.

The whole request is validated before anything is written:

1. every model reference must be a well-formed `provider/model#variant`;
2. every model must appear in the host's model listing;
3. every effort must be one of the accepted effort levels.

If any check fails, the request is rejected with `invalid_model_selection`
(the message names each offending role) and the config file is left untouched.
An unavailable or empty model listing also rejects the request
(`model_catalog_unavailable`); the engine never falls back to a host default
model.

When validation passes, the engine replaces the config in one atomic step: the
new content is written to a temporary file and renamed over the original, so a
failure leaves the previous file intact (`config_write_failed`). Only the
selection sections change; all other keys are preserved. The response is the
same read model as `model_selections`.

The command never recovers or restarts the Fleet loop. When the response
reports `needs_recovery`, run `fleet_model_recover` to apply the change.

## Error codes

| Code | Meaning |
| --- | --- |
| `invalid_params` | A parameter is not an object of strings. |
| `invalid_model_selection` | A role, model, or effort failed validation. |
| `model_catalog_unavailable` | The model listing could not be read or was empty. |
| `config_write_failed` | The atomic replace failed; the original is kept. |
| `invalid_config` | The existing config could not be parsed. |
| `model_selection_unavailable` | The engine has no write wiring. |

## Settings view

The board offers a Settings view in the side, popup, and narrow-popup layouts
on both the GUI and the terminal board.

- Terminal: run `/fleet settings` (alias `/fleet models`) or the palette command
  "Fleet: Settings".
- GUI: open the fleet command menu and choose "Settings".

The view lists every role with its effective model and effort. Choose
a role, then pick a model from the dropdown (the models already configured, plus
"Other model…" to type one) and, for roles that support it, an effort level.
Global-override conflicts are shown with their full explanation and source file
in the menu title; a conflicted role carries the compact `· override` marker,
and an override file that cannot be read is shown as
`Could not read <file>: <error>` for that file instead of an override line.
The server scans host override files once for each successful Settings read or
save reply. When the host routing config cannot be resolved, unreadable override
files are still reported as roleless diagnostics without marking any role row;
duplicate host pins appear once globally and once on their matching role row.
When recovery is needed the menu offers `Model differs` with the full recovery
hint kept in the confirmation prompt. The view reports when the live Fleet loop
needs recovery and offers a confirmation to run model recovery or a Fleet loop
restart. Recovery is needed when the engine reports a live-loop model mismatch
or when the host detects applied routing drift (`routing_matches: false`), even
when the live loop model still matches `fleet-loop`. In the combined case the
confirmation keeps the engine's mismatch hint and appends the host next step
(`Run fleet_model_recover to reapply every configured agent model from
.fleet/config.json.`). An absent routing fingerprint leaves the engine result
unchanged.

The effort menu lists only the accepted effort levels; it has no "Default"
entry. A role with no effort pin has nothing preselected, and its label reads
`effort default` with the effective value resolved by the engine. Pins cannot
be cleared from the Settings view yet: choose a different model or effort, or
edit `.fleet/config.json` to remove a pin.

Saving goes through the `set_model_selections` RPC method, which reaches the
validated engine operation; the view never writes the config file. The server
forwards the save once with the host-derived live loop model, replacing any
caller `loop_model`, and resamples routing after a successful save against the
committed config so drift created by the save is reported. A rejected selection
is propagated unchanged and shows the engine reason in the reloaded menu (for
example `invalid model selection: ...`), leaves the configuration unchanged,
and keeps the current effective values visible. Saving never runs recovery or a
loop restart; those remain separate confirmed actions. The read side is the
`model_selections` RPC method, which derives the live loop model on the server
(replacing or omitting any caller `loop_model`) and preserves engine effective
values and conflicts, so `needs_recovery` and `recovery_hint` are accurate.

Recovery and restart run only after the confirmation prompt is accepted;
cancelling makes no engine call. Success is reported only when the engine reply
has `ok: true`. Otherwise the view shows an error toast or message built from
the reply's `error` (or `action` when no error is present) and `next_step`. A
successful recovery with action `noop` is informational and shows the engine
`next_step` or "No loop recovery needed.", never "Loop recovered"; action
`no-live-session` shows its `next_step` or "No live Fleet loop." A successful
restart uses the shared loop restart wording, for example "Loop restarted. New
session ...".

The Desktop GUI Settings menu uses the shared TypeScript Settings workflow:
`plugin/src/psychoscript-settings.ts` binds the Desktop dialog, toast, and
query/command bridge ports, and `plugin/gui/settings.generated.js` is its
checked-in self-contained CommonJS copy. The terminal board reaches the same
flow through its `/fleet settings` command. Both surfaces send the same
selection shape to the same validated engine operation.
