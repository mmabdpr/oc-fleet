# Effort selection

The engine chooses a model effort (the `#variant` suffix of a model
reference) for reviews and for architect design from objective task signals,
so high effort is spent only on work that needs it. The choice is made by a
pure function in the C# engine; the loop agent never decides it. Only the
variant changes: the model family selected by the quota plan is never altered.

## Configuration

Both keys live in `.fleet/config.json` (see `config/fleet.example.json`).

| Key | Default | Meaning |
| --- | --- | --- |
| `effort_levels` | `["low", "medium", "high"]` | Allowed levels, ordered lowest to highest. |
| `effort_pins` | `{}` | Optional per-role level that overrides scoring. Roles: `review_primary`, `review_secondary`, `review_fallback`, `architect`. |

Configuration fails closed with `invalid_config` when the list is empty, has an
empty, whitespace-containing, or `#`-containing entry, repeats a level, lists
well-known names (`minimal`, `low`, `medium`, `high`, `xhigh`, `max`) out of
order, or when a pin is not one of the configured levels. Other level names
are accepted in the order given.

## Scoring

| Signal | Points |
| --- | --- |
| Size XS or S / M / L | 0 / 1 / 2 |
| Risk trivial / standard / risky | 0 / 1 / 2 |
| Five or more touched paths | +1 |
| CQRS or Boundary declaration in the task body | +1 |
| Diff over 400 lines (review only) | +1 |

A score of 0-1 selects the lowest configured level, 2-3 the middle level, and
4 or more the highest. Each review BLOCK on the task (a rework) escalates one
level, capped at the highest. With a two-level list, scores 0-3 select the
lower level and 4 or more select the upper level; with one level the
decision is always that level. A pin overrides both the score and escalation.

## Variant support

A model that does not support the chosen level falls back to the nearest
supported configured level, preferring the lower one on a tie. A model that
supports none keeps its reference unchanged and the decision reports level
`none`.

## Where it appears

- `fleet_show` includes `effort`: the architect decision for the task.
- `fleet_status` includes `effort`: the configured levels and pins.
- `fleet_quota` with `for_review`, `task`, optionally `diff_lines`, and
  `role: "architect"` returns selected models with the variant applied and an
  `effort` decision (role, level, reason) on each choice.
- Each decision made by `fleet_quota` is recorded as an `effort_decision`
  event with task, role, level, and reason code; it never contains model
  identifiers or paths. The reason is `pinned` or `score=<n>;rework=<n>`,
  with `;fallback` or `;unsupported` appended when variant support changed
  the level.
