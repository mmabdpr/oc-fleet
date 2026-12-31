# Fleet UI design

This directory holds the authored design policy and reviewed design constraints
for Fleet that product UI changes derive from. Design inputs are local,
untracked reference material: user-provided HTML/CSS mockups and reference
screenshots are the authoritative design inputs for interface work, but they are
never committed to this repository. Future design inputs are archived as
board/task attachments or ignored artifact output, never committed to the
product repository. They are design inputs, not acceptance evidence: they are
never runtime code or build inputs, and real-host visual evidence remains the
acceptance proof.

The design workflow is described in
[`docs/design-workflow.md`](../design-workflow.md). The portable principles and
review checklist live in
[`docs/UI-DESIGN-PRINCIPLES.md`](../UI-DESIGN-PRINCIPLES.md), and the reviewed
constraints, contrast evidence, approved exceptions, and seven-group mapping
live in [`docs/UI-DESIGN-EVIDENCE.md`](../UI-DESIGN-EVIDENCE.md).

## Local design inputs

Reference mockups and reference screenshots are local design inputs only. Keep
them outside the repository as board/task attachments or in ignored artifact
output/local workspace; `docs/design/` tracks authored Markdown contracts and
policy only. They are authoritative design inputs for layout, hierarchy,
density, and interaction review, but they are not runtime code, build inputs,
public product documentation, or an approved implementation contract, and they
are never committed to the repository. Never import, execute, or open a mockup
as part of the product, build, or test suites, and do not copy its sample
content, demo identifiers, provider references, or raw visual values into
product code, tests, or reviewed tokens. Reference screenshots are design inputs
under the same boundary, must be labelled as design inputs, not acceptance
evidence, and must not be committed. Future reference screenshots, mockups, or
design-input updates from any source are archived as board/task attachments or
ignored artifact output, never committed to the product repository.

## Shared reviewed system

The reviewed system uses one semantic color set with 51 OKLCH color roles
(26 dark, 25 light). Every visible fill, stroke, and text role is semantic; raw
hex values are rejected in product code and reviewed tokens. Role descriptions
record the OKLCH coordinates.

### Quantized tokens

| Token group | Locked values |
| --- | --- |
| Spacing | `4 / 8 / 12 / 16 / 24 / 32 / 48 / 64 px` on an 8 px grid; 4 px only for tight micro-adjustments; card and screen padding 16 or 24 px, compact gaps 4–8 px |
| Type sizes | `12 / 14 / 16 / 20 / 25 / 31 px` |
| Weights | `400 / 600 / 700` only |
| Line height | `18 / 20 / 24 / 24 / 30 / 36 px` for the six sizes in order (1.4–1.6 body, 1.1–1.25 headings) |
| Families | `Inter` for UI; the Fleet GUI uses Inter only, while the TUI and standalone app add `JetBrainsMono Nerd Font Mono` for terminal cells, task references, and tabular IDs |
| Body measure | Left aligned, 45–75 ch; annotation notes are review commentary rather than product copy |
| TUI cell grid | 12 / 18 monospace on 8 × 18 cells with 0.8 px tracking (8 px advance) |
| Radii | `4 / 8 / 12 px`; focus rings use a 2 px stroke |
| Elevation | Two levels: `Elevation 1` cards/lanes and `Elevation 2` overlays/dialogs |
| Targets | Desktop controls at least 40 px tall; touch targets at least 44 × 44 px; sole approved exception is the TUI 8 × 18 cell/full-row hit target contract |
| Navigation | Top-level navigation within 5–7 items with progressive disclosure |

### OKLCH semantic color roles

Surfaces recede, text is at least 4.5:1 on every surface it uses, and large
text, controls, icons, input borders, and focus are at least 3:1. The single
`accent` is reserved for primary actions, active tabs, and links with 60/30/10
balance (60% neutral surfaces, 30% secondary cards/borders/body text, 10%
accent). Status colors are fixed to their meanings: info blue, success green,
warning amber, error/danger red, neutral grey. Labels always accompany status
color; status never relies on color alone.

| Dark role | OKLCH | Light role | OKLCH |
| --- | --- | --- | --- |
| `surface-canvas` | 0.16 0.02 258 | `light-surface-canvas` | 0.97 0.008 250 |
| `surface-panel` | 0.20 0.02 258 | `light-surface-panel` | 1 0 0 |
| `surface-raised` | 0.24 0.022 258 | `light-surface-raised` | 1 0 0 |
| `surface-hover` | 0.28 0.025 258 | `light-surface-hover` | 0.95 0.01 250 |
| `surface-inset` | 0.13 0.018 258 | `light-surface-inset` | 0.95 0.01 250 |
| `border-subtle` | 0.36 0.025 258 | `light-border-subtle` | 0.88 0.015 250 |
| `border-control` | 0.60 0.04 255 | `light-border-control` | 0.58 0.03 255 |
| `border-strong` | 0.72 0.04 250 | `light-border-strong` | 0.45 0.03 255 |
| `text-base` | 0.95 0.01 250 | `light-text-base` | 0.22 0.03 258 |
| `text-weak` | 0.80 0.02 252 | `light-text-weak` | 0.42 0.03 255 |
| `text-muted` | 0.70 0.025 252 | `light-text-muted` | 0.50 0.03 255 |
| `text-inverse` | 0.99 0 0 | `light-text-inverse` | 1 0 0 |
| `accent` | 0.52 0.20 258 | `light-accent` | 0.50 0.20 258 |
| `accent-hover` | 0.47 0.19 258 | `light-accent-soft` | 0.94 0.03 255 |
| `accent-soft` | 0.30 0.06 258 | `light-focus-ring` | 0.48 0.19 258 |
| `focus-ring` | 0.78 0.13 245 | `light-status-info` | 0.48 0.15 250 |
| `status-info` | 0.80 0.12 240 | `light-status-success` | 0.47 0.12 150 |
| `status-success` | 0.82 0.14 150 | `light-status-danger` | 0.47 0.15 25 |
| `status-danger` | 0.78 0.15 20 | `light-status-warn` | 0.47 0.11 65 |
| `status-warn` | 0.85 0.15 85 | `light-status-neutral` | 0.42 0.03 255 |
| `status-neutral` | 0.80 0.02 252 | `light-status-info-bg` | 0.95 0.025 250 |
| `status-info-bg` | 0.28 0.05 240 | `light-status-success-bg` | 0.95 0.025 150 |
| `status-success-bg` | 0.28 0.05 150 | `light-status-danger-bg` | 0.95 0.02 25 |
| `status-danger-bg` | 0.28 0.06 20 | `light-status-warn-bg` | 0.95 0.025 85 |
| `status-warn-bg` | 0.28 0.05 85 | `light-scrim` | 0.22 0.03 258 |
| `scrim` | 0.08 0.015 258 | | |

Computed contrast pairs and per-role measurements are recorded in
[`docs/UI-DESIGN-EVIDENCE.md`](../UI-DESIGN-EVIDENCE.md). Key pairs: dark base
text on canvas 16.8:1, weak text on raised 8.8:1, inverse on accent 5.5:1,
focus ring on raised 8.3:1, status pairs 6.7:1–9.2:1; light base text on panel
17.3:1, weak text on panel 8.5:1, inverse on accent 6.2:1, focus ring on panel
6.7:1; control borders 4.6:1 dark and 4.3:1 light.

## Fleet board design contract

The Fleet board contract covers the OpenCode Desktop host and in-host GUI in
four reference surfaces:

| Surface | Purpose |
| --- | --- |
| Side panel | Host shell, dense list panel with header, loop and capacity controls, notice bar, lane strip including Archived, search and view toolbar, grouped task rows, single version footer without sync, board view, and task detail drawer with stages, next action, and tabs |
| Popup | Compact popup list and detail panels, anchored loop/filter/task/capacity/sort/lane-sort popovers, toasts with Undo, command palette, add-task validation, restart loop, and keyboard shortcuts dialogs |
| Narrow popup | Narrow popup list with collapsed secondary labels and icon-only Add task, narrow detail overlay, and loading, empty, error with Retry, paused, and no-matches states |
| Components and states | 51 OKLCH semantic roles, spacing scale, light and dark themes, 60/30/10 balance, grayscale-first hierarchy, ranked information architecture, 40 px and 44 × 44 px targets, two elevation levels, navigation limits, eight-state interaction contract, and component coverage |

### Board layout behavior

- The list view stacks lane groups with dense rows that expose task reference,
  stage rail, change request status, dependencies, risk, and tags; the board
  view arranges the same lanes in a horizontal row of columns. The view toggle
  switches between them, and the lane strip remains one horizontally scrollable
  row with Archived included.
- Header controls cover loop state, capacity and load, refresh, full-width
  expansion, command palette, and Add task. The notice bar pairs ready-task
  counts with the primary Run tick action or the paused explanation with
  Resume.
- Task detail is an overlay drawer with a pinned top bar, stage grid for Work,
  CI, Review, and Merge, a next-action panel with its primary action, and
  Overview, Reviews, Activity, and Files tabs. Popovers and dialogs remain
  host-owned overlays shown as reviewed examples.
- Actions stay near affected data: the accent color marks the single primary
  action, utility controls stay quiet, desktop controls are at least 40 px tall,
  and touch targets are 44 × 44 px. Every status, risk, severity, size, and
  rule-severity token pairs its color with a text label and glyph.
- Narrow widths omit load bars, size badges, and footer engine/protocol text,
  keep the status glyph beside a wrapping title, replace Add task with "+",
  and keep the board usable at popup and narrow-popup sizes. System states cover
  populated, loading, empty, no matches with Clear filters, error with Retry,
  paused with reason, command palette, add-task validation, restart
  confirmation, shortcuts, and toasts with Undo.

### Mockup reconciliation

The local reference mockup is a read-only design input; its demo scripts, sample
data, provider references, and network calls are never copied into the reviewed
contract or product code. The board contract maps the mockup onto the reviewed
system as follows:

- **Replaced:** raw 13 / 11.5 / 17 px type maps to the 12 / 14 / 16 / 20 / 25 / 31
  scale; weight 500 maps to 400 or 600; 28 px controls map to 40 px desktop
  controls and 44 × 44 px touch targets; 6–10 px radii map to 4 / 8 / 12 px;
  header and footer spacing maps to the 4–64 px spacing scale; the mockup hex
  palette maps to the 51 semantic OKLCH theme roles; mockup modal and annotation
  sheets are replaced by dense list, board, drawer, popover, and dialog
  surfaces.
- **Preserved:** the dense host/side-panel information architecture, header and
  notice hierarchy, lane strip, list/board toggle, detail stages and tabs,
  popover and dialog coverage, single version footer without sync, narrow
  collapse, Archived lane, current layout/state coverage, contrast pairs, and
  accessibility targets.
- **Untouched:** the TUI and standalone board app contracts keep their existing
  scope; the board GUI implementation adopts the reviewed board constraints
  while those surfaces remain unchanged.

## Fleet TUI design contract

The Fleet TUI contract covers three current supported layouts and no others:

- **Side panel** at 116 × 38 cells: header with view switch, close, paused
  reason, workspace, loop/orchestrator routes, WIP/load/distribution/health/
  throughput/capacity/needs-tick/sync/loop status lines, action row, one
  horizontally scrollable row of eight 37-cell lane columns (Backlog, Ready,
  In progress, Review, Blocked, Done, Cancelled, Archived), selected task, and
  footer key hints. Columns never wrap or stack.
- **Centered popup**: the same board in a centered bordered surface with host
  backdrop and dimmed scrim; popup sizing clamps to host dimensions, footer
  hints wrap without truncation, and detail/help tiles show the bounded popup
  sizes.
- **Narrow panel** at 50 × 28 cells: compact header, status summary, action row,
  one visible lane with a sideways-scroll cue for the remaining columns, and
  condensed footer hints.

Terminal screens snap to the 8 × 18 cell grid using JetBrains Mono 12 / 18 with
0.8 px tracking; annotation notes use Inter 12–31 px. The layout and state
coverage includes populated, loading, empty, no matches with active filter and
clear action, filter and tags with AND semantics, error with retry, paused with
reason, blocked with text reason, active tags, and status variants. Overlays
cover task detail, help, host prompts, selects, actions, rules, add-rule,
maintenance, sync, glossary, restart confirmation, and Fleet loop status.
Status labels always accompany status color.

**Approved target exception:** terminal cells and full-row hit targets use the
8 × 18 cell/full-row contract. This is the sole approved target exception; all
other surfaces follow desktop 40 px and touch 44 × 44 px targets.

## Fleet board app design contract

The standalone app contract covers four reference surfaces:

| Surface | Purpose |
| --- | --- |
| Default board | Populated read-only eight-lane board (1440 × 900) with 5-item top navigation, filter input, sort control, counts, 18 synthetic cards, and footer status |
| Filtered detail | Active filter query (`blocked`, 2 matches of 18) with all eight lanes visible, no-matches empty states, and read-only task detail modal overlay |
| Read error | Board read failed because the board file is missing; last-good eight-lane board remains visible with inline explanation and Refresh recovery |
| Components and states | OKLCH semantic roles, contrast and 60/30/10 constraints, grayscale hierarchy, type/grid/elevation, ranked information architecture, targets and navigation, component coverage, feedback banners, and eight-state interaction contract |

The four reference surfaces above describe the shipped app, which is read-only:
it has no write actions, Refresh retries the read path and never mutates the
board, and the detail modal has a pinned header, single scrolling body, and
pinned footer. The one write action proposed below is not implemented. All eight
lanes (Backlog, Ready, In progress, Review, Blocked, Done,
Cancelled, Archived) remain in one horizontal row and never wrap or stack. The
app uses the same 51 semantic OKLCH roles and quantized Inter / JetBrains Mono
scales as the board and TUI contracts.

### Proposed task action: change priority

The **Change priority** design is a proposal recorded here. Its reference
design input stays local and untracked; the proposal's review status is tracked
on the board. It adds one write action, **Change priority**, to the pinned footer
of the task detail modal. It is a design only: the shipped app is read-only, and
implementation is separate from this proposal. Like the other design inputs, it
is not acceptance evidence.

The flow is **Change priority** in task detail, then a whole number from 0 to
100 (higher is more urgent), then a confirmation that reads `P<old> to P<new>`
and offers Cancel, then the write. Cancel closes the dialog and writes nothing.

The confirmation warns when the new value is higher than the old one, is 80 or
above, and the task is not Done or Cancelled: the board may then lower the
priority of other tasks that are not Done or Cancelled.

The dialog stacks above task detail at `Elevation 2`. Focus starts on the
priority field, stays trapped in the dialog (the confirmation step, which has no
input field, focuses Cancel), and returns to **Change priority** when the dialog
closes. Escape closes only the top layer, leaving task detail open, and is
ignored while a write is in flight.

The enabled primary button has a 1 px `border-control` outline
(`light-border-control` in the light theme), distinct from the 2 px focus ring.
While pressed, the outline uses `border-strong` (`light-border-strong`).
Its contrast against the accent fill has not been measured, so the outline is a
design constraint rather than verified contrast evidence.

| State | Behavior |
| --- | --- |
| Default, hover, focus, active | The accent marks only the primary action; focus uses a 2 px ring; controls are at least 40 px tall |
| Confirm | Shows the old and new value, with the warning when it applies |
| Disabled | A visible reason accompanies an archived task or an unchanged, blank, non-integer, or out-of-range entry |
| Loading | The confirmation stays open with its buttons disabled; the dialog cannot be dismissed or submitted twice |
| Error, write rejected | Inline explanation, entry kept, Retry |
| Error, outcome unconfirmed | Inline explanation, entry kept, Refresh; no Retry |
| Stored value changed | If the stored priority no longer matches the old value, show it and require a new confirmation |
| Success | The dialog closes; the task and board are read again and show the stored value; nothing is updated optimistically |
| Saved, read again failed | The dialog closes; task detail says the priority was saved, marks the last-good board as stale, and offers Refresh, not Retry; **Change priority** stays enabled |
| Empty | Not applicable: the action exists only on a selected task, which always has a priority |

Recovery depends on what failed:

- Refresh is for read errors and unconfirmed writes. It only reads and never
  resubmits.
- Retry is for rejected writes only. It resubmits only the confirmed value;
  editing the value returns to review and confirmation.
- When Refresh succeeds after an unconfirmed write, the dialog closes and task
  detail shows the stored priority. If it equals the confirmed value, it is shown
  as current; otherwise the app says it differs, without claiming why. Any new
  change needs review and confirmation.
- When that Refresh fails, the change stays unconfirmed.

The command path for an implementation is:

1. The view calls a priority write port owned by the app. Views never touch
   storage.
2. An adapter for that port calls
   `BoardCommandHandler.Update(taskId, UpdateTaskRequest { Priority, Actor })`,
   with `Actor` set to `fleet-board-app`, which writes through
   `FleetBoardWriteAdapter`. It uses `Update`, not `Refine`.
3. The app composition root wires the handler and both adapters.
4. A missing board file is rejected before SQLite is opened, so no empty
   database is created.

Read ports stay read-only. The existing detail and snapshot ports supply the old
value and read the result back. The changed-value check is best-effort because
the command takes no expected value: a concurrent edit between the check and the
write is overwritten.

## Active GUI implementation scope

The active board GUI implements the reviewed tokens and components as a
presentation-only view over existing board read models. The header carries the
Fleet board title, Fleet loop chip and menu, capacity load bars with a details
dialog, refresh, popup/side switch, Fleet actions, and Add task; the notice bar
pairs ready counts with Run tick or a paused reason with Resume. The lane strip
stays one horizontally scrollable row with All plus the seven active lanes and
an inert Archived entry. Search opens the existing filter prompt, Filter offers
tags and Risky only, Sort offers the existing sort choices, and List/Board
switches the presentation view. List is the default; Done and Cancelled start
collapsed unless filtered or selected as a lane. Rows and board cards show the
status glyph, title, priority/size, reference, stage rail, change request
reference, status, dependencies, risk, tags, block reason, and existing card
flags for owner, review approvals, lease expiry, quota wait, integration,
delivery CI state, humanized review state, and stack position without
duplicating dependency or change request metadata. Each lane header also keeps
its per-lane tag filter, sort choice, and direction flip controls; board-wide
tags and sort linking use the Filter and Sort dialogs, per-lane tags appear in
the filter detail, and filtered lanes remain visible with a No matches label.
The Fleet loop chip shows loading and disabled state during ticks and restarts.

Detail shows Back, previous/next, change request reference, refresh, actions,
and close above the title, four stage cards projecting task status, engine
delivery states (CI success, failure, pending, or none; engine review states
fleet_approved, fleet_blocked, or pending displayed as approved, blocked, or
pending; blocked, dirty, unstable, or conflicting merge state before
MERGEABLE), and "—" only without delivery, a factual next-action card
whose button opens Task actions, and Overview/Reviews/Activity/Files tabs that
switch in controller memory. Previous/Next follow the selected lane order.
Overview has Summary and a two-column Properties grid alongside dependencies
and acceptance criteria. Narrow widths at or below 520 px omit the
load bars, size badge, and footer engine/protocol text, keep the status glyph
beside a title that wraps in its own shrinking box, use icon header actions and
"+", and show loading, empty, error with Retry, and no-match with Clear filters
cards. The footer shows the plugin version once without sync status.
Desktop controls are at least 40 px high and compact icon controls keep square
40 px targets, while mobile placement applies 44 × 44 px targets to every
board, detail, and text-dialog button; a dialog opened before the mobile
panel render keeps 40 px targets. Board columns keep a 192 px minimum height
with per-column scrolling.

Presentation state (view, lane, collapsed groups, risk filter, detail tab) lives
only in controller memory and makes no bridge calls. Intentional limits: host
dialogs stand in for anchored or context menus; there are no keyboard shortcuts,
Undo toasts, inline search, tag search input, Run architect action, external
change request link, Archived list or count, sync time, or add-task form; wide
actions stay text for accessible names while narrow icon glyphs have no
aria-label because the host node contract exposes none; container nodes have no
surface fill prop, so card surfaces use border, radius, and padding. The
reviewed design constraints are unchanged. GUI copy uses canonical "Fleet loop".

## Component and state contract

The reviewed design contract defines an interaction state contract with eight
variants: `Default`, `Hover`, `Focus`, `Active`, `Disabled`, `Loading`, `Empty`,
and `Error`. Error includes inline explanation and a recovery action: `Retry` on
the board and TUI; on the app, `Refresh` for read errors and, in the proposed
priority action, for unconfirmed writes, and `Retry` for rejected writes. The
board contract covers buttons,
status/risk/severity/size/rule-severity badges, task cards, columns, shell
header, toolbar, dialogs, stage rail, toast, lane tab, list row, detail drawer,
search field, notice bar, and capacity load. The TUI contract covers dialog
headers, feedback banners, inputs, key hints, lane headers, progress bars,
status badges, task cards, terminal buttons, and the state contract. The board
app contract covers app controls, feedback banners, lane and task surfaces,
targets, the shipped read-only behavior, the proposed priority action, and the
state contract.

## Verify on the real host

Use the documented visual regression and real-host gates in
[`docs/testing-visual-regression.md`](../testing-visual-regression.md) and
[`docs/TESTING.md`](../TESTING.md). Real UI, visual, and interaction runs happen
only in the selected test VM through the guarded VM runner. Real-host
screenshots and structural/interaction assertions are acceptance evidence;
design inputs and reviewed constraints stay separate from that proof.

## Review checklist and limits

- Confirm every surface uses the locked spacing, type, radius, elevation, and
  target tokens and semantic OKLCH roles with no raw hex values.
- Confirm the board matches the mockup reconciliation: dense list/board regions,
  Archived lane, no retired views, mapped raw type/radius/weight/color values,
  and unchanged TUI and standalone app scope.
- Inspect hierarchy, alignment, contrast, wrapping, clipping, overflow, overlap,
  and affordance clarity in real-host captures for every affected layout and
  state; confirm 60/30/10 balance, grayscale hierarchy, single accent/status
  usage, and full state coverage.
- Treat HTML/CSS mockups and reference screenshots as design inputs, not
  acceptance evidence. The reviewed constraints are the design source of truth;
  the Fleet board GUI implementation and its visual baselines follow these
  reviewed tokens, components, targets, and states.
- Host-owned controls, fonts, focus rendering, and motion must follow host
  semantics in product code. If a host exposes fewer semantic tokens than the
  reviewed roles, map to the closest role rather than hardcoding color values;
  host text mapping uses the closest @opencode/ui semantic color token.
