# Fleet UI design

This directory holds the reviewed interface designs for Fleet, authored in
[OpenPencil](https://github.com/open-pencil/open-pencil), the locally run
open-source design tool described in the
[design workflow guide](../design-workflow.md). The editable `.fig` sources and
their 1× PNG previews are the versioned, authoritative design artifacts that
product UI changes derive from:

- [`fleet-board.fig`](fleet-board.fig) — the Fleet board for the OpenCode
  Desktop host and in-host GUI.
- [`fleet-tui.fig`](fleet-tui.fig) — the Fleet terminal TUI in its current
  supported layouts.
- [`fleet-board-app.fig`](fleet-board-app.fig) — the read-only standalone Fleet
  board app.

The seven UI design principles and the evidence mapping live in
[`docs/UI-DESIGN-EVIDENCE.md`](../UI-DESIGN-EVIDENCE.md). All artifacts use
synthetic workspace, task, rule, and glossary content only. They do not change
product UI, tests, runtime, persistence, or visual baselines; reverting a design
artifact commit has no runtime effect. Current product implementation and
baselines predate this reviewed design pass, and adopting the reviewed tokens,
targets, and states is tracked as follow-up board work.

## Reference mockups

Three files supplied by the user are tracked verbatim as reference-only design
inputs:

- [`fleet-panel-mockup.html`](fleet-panel-mockup.html) — GUI panel reference.
- [`fleet-tui-mockup.html`](fleet-tui-mockup.html) — terminal layout reference.
- [`fleet-tui-mockup.mjs`](fleet-tui-mockup.mjs) — interactive terminal
  reference script.

They are illustrative inputs to design discussion only. They are not runtime
code, build inputs, public product documentation, or an approved implementation
contract; the OpenPencil `.fig` sheets in this directory are the authoritative
versioned artifacts. Never import, execute, or open the mockups as part of the
product, build, or test suites, and do not copy their sample content or values
into product code, tests, or reviewed design tokens.

## Shared reviewed system

All three artifacts use one `Theme` variable collection with 51 OKLCH semantic
color roles (26 dark, 25 light). Every visible fill, stroke, and text layer is
bound to a Theme variable; raw hex values are rejected in layers and
annotations. Variable descriptions record the OKLCH coordinates.

### Quantized tokens

| Token group | Locked values |
| --- | --- |
| Spacing | `4 / 8 / 12 / 16 / 24 / 32 / 48 / 64 px` on an 8 px grid; 4 px only for tight micro-adjustments; card and screen padding 16 or 24 px, compact gaps 4–8 px |
| Type sizes | `12 / 14 / 16 / 20 / 25 / 31 px` |
| Weights | `400 / 600 / 700` only |
| Line height | `18 / 20 / 24 / 24 / 30 / 36 px` for the six sizes in order (1.4–1.6 body, 1.1–1.25 headings) |
| Families | `Inter` for UI; `JetBrainsMono Nerd Font Mono` for terminal cells, task references, and tabular IDs |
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

## Fleet board design artifact

[`fleet-board.fig`](fleet-board.fig) has one page, `Fleet board`, with four
1536-wide annotation sheets and four matching 1× previews. Each sheet preserves
the current supported layouts and states as evidence while using the shared
reviewed tokens.

| Frame name | Preview | Dimensions | Purpose |
| --- | --- | --- | --- |
| `fleet-board-side-panel` | [`fleet-board-side-panel.png`](fleet-board-side-panel.png) | 1536 × 3810 | Side-panel layout, annotation callouts, state tiles (populated, loading, empty, no matches, error/retry, paused, diagnostics, overlays), and interaction notes |
| `fleet-board-popup` | [`fleet-board-popup.png`](fleet-board-popup.png) | 1536 × 3762 | Popup layout with current supported states, overlays, and action inventory |
| `fleet-board-narrow-popup` | [`fleet-board-narrow-popup.png`](fleet-board-narrow-popup.png) | 1536 × 4502 | Narrow-popup layout with same state coverage and compact note tokens |
| `fleet-board-components` | [`fleet-board-components.png`](fleet-board-components.png) | 1536 × 7235 | Shared component catalog, OKLCH tokens, type scale, spacing/radius/elevation, target/contrast notes, and the reviewed design-principles specimen with the eight-state interaction contract |

### Board layout behavior

- Lanes stay in one horizontally scrollable row and never wrap or stack; lane
  headers stay pinned above independently scrolling card lists.
- Task detail is a modal overlay with a pinned header and single scrolling body;
  dialogs, menus, and popovers remain host-owned but are shown as reviewed
  examples.
- Actions stay near affected data: the primary action is the single accent
  action, utility controls are grouped quietly, and desktop controls are at
  least 40 px tall with 44 × 44 touch specimens.
- Every status, risk, severity, size, and rule-severity token pairs its color
  with a text label and dot/icon; labels never truncate. System states include
  populated, loading, empty, no matches, error/retry, paused with reason,
  diagnostics, and modal/menu/overlay routes.

## Fleet TUI design artifact

[`fleet-tui.fig`](fleet-tui.fig) has one page, `Fleet TUI`, with four
1536-wide annotation sheets and four matching 1× previews. Terminal screens
snap to the 8 × 18 cell grid using JetBrains Mono 12 / 18 with 0.8 px tracking;
sheet captions and notes use Inter 12–31 px.

| Frame name | Preview | Dimensions | Purpose |
| --- | --- | --- | --- |
| `fleet-tui-panel` | [`fleet-tui-panel.png`](fleet-tui-panel.png) | 1536 × 6156 | Side-panel layout, full-panel task detail, help, every UI state, and dialog/menu overlays |
| `fleet-tui-popup` | [`fleet-tui-popup.png`](fleet-tui-popup.png) | 1536 × 6295 | Centered popup layout with detail, help, state, and overlay coverage |
| `fleet-tui-narrow` | [`fleet-tui-narrow.png`](fleet-tui-narrow.png) | 1536 × 6223 | Narrow layout with detail, help, state, and overlay coverage |
| `fleet-tui-components` | [`fleet-tui-components.png`](fleet-tui-components.png) | 1536 × 7045 | OKLCH theme roles, typography/cell grid, spacing/radii, semantic mapping, light theme sample, component catalog, state contract, keyboard/focus/contrast notes, and the approved TUI target exception |

### TUI layout, states, and interactions

The design covers the three current supported layouts and no others:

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

Every layout sheet covers populated, loading, empty, no matches with active
filter and clear action, filter and tags with AND semantics, error with retry,
paused with reason, blocked with text reason, active tags, and status variants.
Overlays cover task detail, help, host prompts, selects, actions, rules,
add-rule, maintenance, sync, glossary, restart confirmation, and Fleet loop
status. Status labels always accompany status color.

**Approved target exception:** terminal cells and full-row hit targets use the
8 × 18 cell/full-row contract. This is the sole approved target exception; all
other surfaces follow desktop 40 px and touch 44 × 44 px targets.

## Fleet board app design artifact

[`fleet-board-app.fig`](fleet-board-app.fig) has one page, `Fleet board app`,
with four 1536-wide frames and four matching 1× previews. The default, filtered,
and error frames each contain a 1440 × 900 read-only app surface.

| Frame name | Preview | Dimensions | Purpose |
| --- | --- | --- | --- |
| `fleet-board-app-default` | [`fleet-board-app-default.png`](fleet-board-app-default.png) | 1536 × 1500 | Populated read-only eight-lane board (1440 × 900) with 5-item top navigation, filter input, sort control, counts, 18 synthetic cards, and footer status |
| `fleet-board-app-filtered-detail` | [`fleet-board-app-filtered-detail.png`](fleet-board-app-filtered-detail.png) | 1536 × 1388 | Active filter query (`blocked`, 2 matches of 18) with all eight lanes visible, no-matches empty states, and read-only task detail modal overlay |
| `fleet-board-app-error` | [`fleet-board-app-error.png`](fleet-board-app-error.png) | 1536 × 1348 | Board read failed because the board file is missing; last-good eight-lane board remains visible with inline explanation and Refresh recovery |
| `fleet-board-app-components` | [`fleet-board-app-components.png`](fleet-board-app-components.png) | 1536 × 3680 | OKLCH swatches, contrast and 60/30/10 evidence, grayscale hierarchy, type/grid/elevation, ranked IA, targets/navigation, component specimens, feedback banners, and eight-state interaction contract |

The app frames are strictly read-only: there are no write actions in the app
surfaces. Refresh retries the read path and never mutates the board; the detail
modal is read-only with a pinned header, single scrolling body, and pinned
footer. All eight lanes (Backlog, Ready, In progress, Review, Blocked, Done,
Cancelled, Archived) remain in one horizontal row and never wrap or stack. The
app uses the same 51 Theme variables and quantized Inter / JetBrains Mono
scales as the board and TUI artifacts.

## Component and state contract

Every artifact includes an editable `Interaction state contract` component set
with eight variants: `Default`, `Hover`, `Focus`, `Active`, `Disabled`,
`Loading`, `Empty`, and `Error`. Error includes inline explanation and a
recovery action (`Retry` on board/TUI, `Refresh` on the app). Board component
sets also cover buttons, status/risk/severity/size/rule-severity badges, task
cards, columns, shell header, toolbar, and dialogs. TUI sets cover dialog
headers, feedback banners, inputs, key hints, lane headers, progress bars,
status badges, task cards, terminal buttons, and the state contract. The board
app shows app controls, feedback banners, lane/task specimens, targets, and the
state contract.

## Inspect and verify

Run from the repository root with OpenPencil 0.19.0 and the locally installed
`Inter` and `JetBrainsMono Nerd Font Mono` fonts. The CLI is headless; design
edits use `openpencil eval FILE --stdin --json --write` with Node-based eval
code only, never Python or hand-edited `.fig`/PNG bytes.

```sh
openpencil --version
openpencil info docs/design/fleet-board.fig
openpencil info docs/design/fleet-tui.fig
openpencil info docs/design/fleet-board-app.fig
openpencil tree docs/design/fleet-board.fig --depth 1
openpencil variables docs/design/fleet-board.fig
openpencil fonts docs/design/fleet-board.fig
openpencil lint docs/design/fleet-board.fig
openpencil lint docs/design/fleet-tui.fig
openpencil lint docs/design/fleet-board-app.fig
```

Observed results: OpenPencil `0.19.0`. `fleet-board.fig` reports 1 page,
3989 nodes (2529 FRAME, 1395 TEXT, 12 COMPONENT_SET, 53 COMPONENT) and Inter
only; `fleet-tui.fig` reports 1 page, 3425 nodes (1064 FRAME, 2303 TEXT, 10
COMPONENT_SET, 48 COMPONENT) and Inter plus JetBrainsMono Nerd Font Mono;
`fleet-board-app.fig` reports 1 page, 958 nodes (445 FRAME, 504 TEXT,
1 COMPONENT_SET, 8 COMPONENT) and Inter plus JetBrainsMono Nerd Font Mono.
`fonts` reports `Faithful: yes` for all three files. `lint` reports 0 errors and
0 warnings for every file (informational layout/style hints only: 1000 board,
1443 TUI, 296 app).

The reviewed checks reject off-scale type/spacing/radii, raw or unbound fills
and strokes, raw hex annotations, missing OKLCH variable descriptions or wrong
palette values, missing state/error recovery, missing specimen markers, missing
layout states, controls under 40 px, missing 44 × 44 touch specimen,
forbidden-view references, and absent or malformed app frames. Run `openpencil eval FILE
--stdin --json` with the assertion code; the pre-edit red failures and
post-edit green results are recorded in
[`docs/UI-DESIGN-EVIDENCE.md`](../UI-DESIGN-EVIDENCE.md).

### Re-export every preview and compare bytes

```sh
scratch="$(mktemp -d)"
for pair in \
  fleet-board.fig:fleet-board-side-panel \
  fleet-board.fig:fleet-board-popup \
  fleet-board.fig:fleet-board-narrow-popup \
  fleet-board.fig:fleet-board-components \
  fleet-tui.fig:fleet-tui-panel \
  fleet-tui.fig:fleet-tui-popup \
  fleet-tui.fig:fleet-tui-narrow \
  fleet-tui.fig:fleet-tui-components \
  fleet-board-app.fig:fleet-board-app-default \
  fleet-board-app.fig:fleet-board-app-filtered-detail \
  fleet-board-app.fig:fleet-board-app-error \
  fleet-board-app.fig:fleet-board-app-components; do
  file="${pair%%:*}"
  frame="${pair#*:}"
  node_id="$(openpencil find "docs/design/$file" --name "$frame" --type FRAME --json | node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>console.log(JSON.parse(s).nodes[0].id))')"
  openpencil export "docs/design/$file" -f png -s 1 --node="$node_id" -o "$scratch/$frame.png"
  cmp "docs/design/$frame.png" "$scratch/$frame.png"
done
```

Observed results: every `find`, `export`, and `cmp` succeeds; all twelve
previews are 1536 px wide, 8-bit RGBA PNGs at scale 1, and byte-identical to a
fresh render of their committed `.fig` source. Previews are exported together
with source changes and never hand-edited.

## Review checklist and limits

- Confirm every frame uses the locked spacing, type, radius, elevation, and
  target tokens and that all paints/text bind to Theme roles.
- Inspect hierarchy, alignment, contrast, wrapping, clipping, overflow, overlap,
  and affordance clarity in every preview; confirm 60/30/10 balance, grayscale
  hierarchy, single accent/status usage, and full state coverage.
- OpenPencil Desktop inspection requires an unlocked desktop session; when the
  environment is locked or headless, the CLI inspect, lint, eval, export, and
  byte-identical re-export checks are the reproducible evidence. Open the
  committed `.fig` files in OpenPencil Desktop on an unlocked console after any
  visual edit.
- The editable sources are design evidence only. Product implementation and
  visual baseline adoption remain follow-up work after this review; do not claim
  product tests verify the reviewed visual language until that work lands.
- Host-owned controls, fonts, focus rendering, and motion must follow host
  semantics in product code. If a host exposes fewer semantic tokens than the
  reviewed roles, map to the closest role and record the fallback rather than
  hardcoding color values.
