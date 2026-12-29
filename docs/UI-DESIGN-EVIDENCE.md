# UI design evidence

This document maps the reviewed Fleet interface design contract to the seven UI
design principle groups in [UI-DESIGN-PRINCIPLES.md](UI-DESIGN-PRINCIPLES.md).
The authoritative design inputs are the user-provided HTML/CSS mockups and
reference screenshots described in [docs/design/README.md](design/README.md)
and [docs/design-workflow.md](design-workflow.md). They are design inputs, not
acceptance evidence: they are never runtime code or build inputs, and they stay
separate from the observable real-host visual evidence captured from the shipped
host path through the guarded test VM runner.

The reviewed token, grid, type, color, target, and state constraints are
recorded in [docs/design/README.md](design/README.md), in UI task briefs, and in
this document. The active Fleet board GUI implementation derives its quantized
tokens, semantic roles, targets, states, and components from those reviewed
constraints, with reviewed visual baselines verified on the real host. The
visual regression guide describes the same design-input boundary, the
real-host evidence workflow, and the baseline update process.

## Reviewed invariants

### Quantized design tokens

- **Spacing:** `4 / 8 / 12 / 16 / 24 / 32 / 48 / 64 px`, with an 8 px grid and
  4 px reserved for tight micro-adjustments.
- **Typography scale:** `12 / 14 / 16 / 20 / 25 / 31 px`; `Inter` for UI (the
  Fleet board uses Inter only); the TUI and standalone app add
  `JetBrainsMono Nerd Font Mono` for terminal cells, task references, and
  tabular IDs.
- **Weights:** `400 / 600 / 700` only. No `500` weight or intermediate
  half-pixel scale is part of the reviewed system.
- **Line height:** `18 / 20 / 24 / 24 / 30 / 36 px` for the six sizes in order,
  giving 1.4–1.6 body leading and 1.1–1.25 heading leading. Body copy is left
  aligned and held to 45–75 ch; terminal cells use 12 / 18 monospace on the
  8 × 18 cell grid with 0.8 px tracking so each cell advances 8 px.
- **Radii:** `4 / 8 / 12 px` only. Focus rings use a 2 px stroke, not a radius.
- **Elevation:** two levels — `Elevation 1` for cards and lanes, `Elevation 2`
  for overlays and dialogs — with restrained shadows and effect-style hints.
- **Targets:** desktop primary controls at least 40 px tall, touch targets at
  least 44 × 44 px, and actions near the affected data. The sole approved target
  exception is the **TUI 8 × 18 terminal cell and full-row hit target contract**;
  all other surfaces follow the desktop/touch target rule.
- **Navigation:** top-level navigation stays within 5–7 items with progressive
  disclosure for advanced settings.

### Semantic color roles

The reviewed system defines 51 OKLCH semantic color roles (26 dark, 25 light).
Every visible fill, stroke, and text role is semantic; raw hex values are
rejected in product code and reviewed tokens. Role descriptions record the
OKLCH triplet; resolved sRGB values are computed from those OKLCH definitions.

| Dark role | OKLCH (L C H) | Light role | OKLCH (L C H) |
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

**60/30/10 balance:** 60% neutral backgrounds and surfaces, 30% secondary
cards, borders, and body text, 10% single accent reserved for primary actions,
active tabs, and links. Reviewed specimens define a `60-30-10-bar` with those
widths and role labels. Semantic status colors are reserved for their meanings:
info blue, success green, warning amber, error/danger red, neutral grey; status
labels always accompany the color, and status never relies on color alone.
Grayscale hierarchy is verified before color in each surface's
`grayscale-hierarchy` specimen and notes.

**WCAG contrast (computed from the reviewed OKLCH roles):**

| Pair | Contrast | Threshold |
| --- | --- | --- |
| dark `text-base` on `surface-canvas` | 16.8:1 | body ≥ 4.5:1 |
| dark `text-base` on `surface-panel` | 15.7:1 | body ≥ 4.5:1 |
| dark `text-weak` on `surface-raised` | 8.8:1 | body ≥ 4.5:1 |
| dark `text-muted` on `surface-panel` | 6.8:1 | body ≥ 4.5:1 |
| dark `text-inverse` on `accent` | 5.5:1 | body ≥ 4.5:1 |
| dark `text-inverse` on `accent-hover` | 6.8:1 | body ≥ 4.5:1 |
| dark `focus-ring` on `surface-raised` | 8.3:1 | UI ≥ 3:1 |
| dark `focus-ring` on `surface-panel` | 9.1:1 | UI ≥ 3:1 |
| dark `border-control` on `surface-panel` | 4.6:1 | UI/input border ≥ 3:1 |
| dark `border-control` on `surface-raised` | 4.2:1 | UI ≥ 3:1 |
| dark `border-strong` on `surface-panel` | 7.3:1 | UI ≥ 3:1 |
| dark `status-info` on `status-info-bg` | 7.9:1 | body ≥ 4.5:1 |
| dark `status-success` on `status-success-bg` | 8.6:1 | body ≥ 4.5:1 |
| dark `status-danger` on `status-danger-bg` | 6.7:1 | body ≥ 4.5:1 |
| dark `status-warn` on `status-warn-bg` | 9.2:1 | body ≥ 4.5:1 |
| light `text-base` on `surface-panel` | 17.3:1 | body ≥ 4.5:1 |
| light `text-weak` on `surface-panel` | 8.5:1 | body ≥ 4.5:1 |
| light `text-muted` on `surface-panel` | 6.0:1 | body ≥ 4.5:1 |
| light `text-inverse` on `accent` | 6.2:1 | body ≥ 4.5:1 |
| light `focus-ring` on `surface-panel` | 6.7:1 | UI ≥ 3:1 |
| light `border-control` on `surface-panel` | 4.3:1 | UI/input border ≥ 3:1 |
| light `border-strong` on `surface-panel` | 7.4:1 | UI ≥ 3:1 |
| light `status-info` on `status-info-bg` | 5.6:1 | body ≥ 4.5:1 |
| light `status-success` on `status-success-bg` | 5.6:1 | body ≥ 4.5:1 |
| light `status-danger` on `status-danger-bg` | 6.3:1 | body ≥ 4.5:1 |
| light `status-warn` on `status-warn-bg` | 6.1:1 | body ≥ 4.5:1 |

Body text meets 4.5:1 on every surface it uses; large text, controls, icons,
input borders, and focus meet 3:1. `accent` is a fill paired with
`text-inverse` (5.5:1 dark, 6.2:1 light), not body text; dark `accent` on
`surface-panel` is 3.2:1 and is reserved for large/UI use only.

### Product host mapping

The zero-build Fleet board GUI derives its scales, radii, targets, states, and
51 OKLCH roles from `PANEL_DESIGN_TOKENS` in `plugin/gui/board-model.js` as the
single source. `gui/init.js` injects the tokens into
`createPsychoscriptHost`, which passes them to `createView(tokens)`;
`plugin/gui/view.js` has no `require` and no lint allowance. Host text nodes map
to the closest `@opencode/ui` semantic color token (`text-base`,
`text-weak`, `text-muted`, `status-info`, `status-success`,
`status-danger`, `status-warn`) because the host does not expose the full
role set; the browser fixture resolves reviewed OKLCH roles to sRGB for
computed-style probes and baselines. Product code does not hardcode raw hex
fallbacks. Container surfaces map to host border, radius, gap, padding, and
target props using the reviewed values.

### Interaction states and layouts

The reviewed design contract defines the full interaction state contract with
eight variants: `Default`, `Hover`, `Focus`, `Active`, `Disabled`, `Loading`,
`Empty`, and `Error`. The Error variant carries inline explanation and a
recovery action (`Retry` in the board/TUI surfaces, `Refresh` in the app
surface). Existing button and control catalogs also record default, hover,
focus, active, disabled, and loading states; cards, columns, and dialogs record
focus/blocked/empty/error states. In the active GUI, collaboration tests through
the owned view and host ports render default, disabled, loading, empty, and
error states and observe their output, while guarded browser tests assert
default, hover, active, and focus computed CSS. Detail Work, CI, Review, and
Merge stages project the task status, delivery state, and approval summary. CI
maps engine checks values success to success, failure to danger, pending to
in-review, and none to neutral; review maps fleet_approved to success,
fleet_blocked to danger, and pending to in-review; merge checks blocked, dirty,
unstable, and conflicting states before showing MERGEABLE as mergeable. CI and
merge use "—" only when no delivery exists. Overview, Reviews, Activity, and
Files tabs switch in controller memory, with Overview (two-column properties),
Reviews, Activity, and Files contents. Rows show dependencies and the change
request reference in card metadata and render card flags for owner, review
approvals, lease expiry, quota wait, integration, CI state, humanized review
state (approved or blocked), and stack position without duplicating dependency
or change request metadata. Each lane header keeps per-lane tag filter, sort
choice, and direction flip controls; board-wide tags and sort linking route
through the Filter and Sort dialogs. Per-lane tag filters appear in the active
filter detail, and filtered lanes stay visible with a No matches label.
Previous/Next navigation follows the selected lane order. The Fleet loop chip
shows loading and disabled state while a tick or restart is in progress,
including when no ready-task notice bar is shown. Compact desktop icon controls
keep square 40 px targets. The presentation view defaults to a list with Done
and Cancelled collapsed and Board view available; the lane strip carries All
plus seven lanes and an inert Archived entry. Presentation state (view, lane,
collapsed groups, risk filter, detail tab) lives only in controller memory
without bridge calls. GUI copy uses the canonical name "Fleet loop". At short
panel heights board columns keep a 192 px minimum height while the panel
scrolls, and each card list keeps its own vertical scroll. Mobile placement
applies 44 × 44 px touch targets to every board, detail, and text-dialog button
while desktop controls remain at least 40 px in height and 40 px wide; a dialog
opened before the mobile panel render keeps 40 px targets because the placement
is known only after the panel render. Intentional limits: host dialogs stand in
for anchored or context menus; there are no keyboard shortcuts, Undo toasts,
inline search, tag search input, Run architect action, external change request
link, Archived list or count, sync time, or add-task form; wide actions stay
text for accessible names; container nodes have no surface fill prop so card
surfaces use border, radius, and padding; the narrow layout omits load bars,
size badges, and footer engine/protocol text and uses icon header actions and
"+".

Layout coverage is preserved across the supported surfaces:

- **Fleet board** — side panel, popup, narrow popup, and components: dense host
  shell and side-panel list with loop state, capacity load, notice bar, lane
  strip including Archived, search/filter/sort, list/board toggle, grouped rows,
  board columns, single version footer without sync, detail drawer with
  Work/CI/Review/Merge stages and next-action panel, Overview/Reviews/Activity/
  Files tabs, and loop, filter, task, capacity, sort, and lane-sort popovers;
  popup compact list/detail, command palette, add-task validation, restart loop,
  shortcuts, toasts with Undo; narrow collapse, loading, empty, error with Retry,
  paused reason, and no-matches states; tokens, light/dark specimens, contrast,
  targets, elevation, six-item navigation, and the eight-state contract on the
  components surface.
- **Fleet TUI** — panel, popup, narrow, and components: populated, loading,
  empty, no matches, filters and tags, error and retry, paused, blocked,
  statuses, detail, help, prompts, dialogs, menus, rules, maintenance, sync,
  glossary, restart confirmation, and loop status overlays at panel, popup, and
  narrow widths.
- **Fleet board app** — default (1440 × 900 read-only eight-lane board),
  filtered-detail (active filter with all eight lanes visible and a task detail
  modal overlay), error (missing-file read error keeping the last-good board
  visible with Refresh recovery), and components (tokens, states, targets,
  contrast, and read-only guarantee). App surfaces expose no write actions.

### Fleet board mockup reconciliation

The board contract derives its dense information architecture from the GUI
reference mockup while using only the reviewed system. Demo scripts, sample
data, provider references, branches, task identifiers, and network calls from
the mockup are not copied.

- **Replaced:** raw 13 / 11.5 / 17 px type maps to 12 / 14 / 16 / 20 / 25 / 31 px;
  weight 500 maps to 400 or 600; 28 px mockup controls map to 40 px desktop
  controls and 44 × 44 px touch targets; 6–10 px mockup radii map to 4 / 8 / 12 px;
  header and footer spacing maps to the 4–64 px scale; the mockup hex palette maps
  to the 51 semantic OKLCH theme roles; modal and annotation-sheet presentation is
  replaced by dense list/board, detail drawer, popover, and dialog surfaces.
- **Preserved:** dense host/side-panel hierarchy, header/notice/lane strip/
  toolbar/footer order, list and board views, detail stages and tabs, popovers
  and dialogs, narrow collapse, single version footer without sync, Archived
  lane, current layout and state coverage, WCAG contrast pairs, and
  accessibility target rules. No retired or legacy view is present.
- **Untouched:** the TUI and standalone board app contracts keep their existing
  scope; the board GUI implementation adopts the reviewed board tokens and
  components while TUI and standalone app implementation remain unchanged.
  The reviewed constraints are not edited by implementation changes; the
  192 px minimum column height, data-projected CI/Merge stage values, and
  44 px mobile dialog targets are recorded implementation behavior refinements.

## Mapping the seven UI design principle groups

| Principle group | Reviewed tokens and specimens | Reviewed contract and evidence | Evaluation result |
| --- | --- | --- | --- |
| 1. Quantized design tokens | Reviewed constraints document spacing 4/8/12/16/24/32/48/64, type 12/14/16/20/25/31, weights 400/600/700, radii 4/8/12, and two elevations; 51 semantic OKLCH roles. | Board components, TUI components, and app components specimens; token, spacing scale, elevation, theme, type, and radius checks in product tests and real-host computed-style probes. | 0 off-scale text or radii in reviewed tokens; 51/51 OKLCH role descriptions; 0 raw fills/strokes in product code. |
| 2. Layout and spacing | 8 px grid with 4 px micro-adjustments; proximity notes pair internal 4–8 px gaps against external 24–32 px groups; left alignment and whitespace over dividers. | Board lane strip stays one horizontal row with dense stacked list groups and board columns, detail drawer, overlays, and footer; TUI 8 × 18 cell grid; app eight-lane row, toolbar, modal overlay, and spacing specimens. | Spacing checks pass with only 4/8/12/16/24/32/48/64 values; line-length notes and 45–75 ch paragraph specimens present. |
| 3. Visual hierarchy | Primary/secondary/tertiary order through size, 400 vs 600–700 weight, and contrast; de-emphasize secondary detail; grayscale specimen before color. | Board/TUI/app `Grayscale-first` specimens; headings and body styles; status labels with tonal color; board dense row hierarchy, stage rail, and TUI status hierarchy. | Weight checks: 400/600/700 only; 0 weight-500 values; grayscale notes and specimen present for all three surfaces. |
| 4. Typography | Inter 12/14/16/20/25/31; board uses Inter only; TUI and app add JetBrains Mono 12/18 on 8 × 18 cells with 0.8 px tracking; body leading 1.4–1.6, heading leading 1.1–1.25; 45–75 ch body copy. | Board Inter type hierarchy in rows, drawer, dialogs, and components; TUI cell grid rows and terminal-cell sample; component notes. | 0 off-scale sizes/families/line heights; 0 mixed family/weight text; mono cells 12/18; line-length specimens 520 px wide with 14 px body copy. |
| 5. Color | 51 OKLCH dark/light semantic roles; 60/30/10 balance; fixed status green/amber/red/info; WCAG 4.5:1 body and 3:1 large/UI. | Dark and light swatch grids and theme specimens, `Proportion 60-30-10 bar`, `Grayscale-first`, contrast notes, and semantic role bindings in product code. | Reviewed palette values use OKLCH; 0 raw fills/strokes or raw-hex values in product code; all contrast pairs meet thresholds; 60/30/10 specimen present. |
| 6. Interaction and state machines | Targets 40 px desktop and 44 × 44 px touch; navigation ≤ 7 items with progressive disclosure; complete eight-state contract with error recovery; sole TUI cell/full-row target exception. | `Touch target 44x44 / Add`, `Button / Desktop 40px target`, `Navigation specimen` six top-level items, interaction state contract in board/TUI/app; app read-only default/filter/error states; board/TUI state tiles and overlays. | 0 controls under 40 px in board/app; touch 44 × 44 specimen present; state contract and error recovery present; all layout states present; TUI exception note present. |
| 7. Deterministic workflow | Ranked information architecture (priority 1/2/3), grayscale first, locked spacing/type, single accent and status colors only, then contrast/focus/non-happy verification. | `Ranked IA` notes and specimens in the components surfaces; grayscale, scale, accent, contrast, and state evidence in order. | Ranked IA, grayscale, locked scales, accent/status, contrast, focus, and state markers all present; deterministic read-only app states verified. |

## Approved exceptions and rollout

- **Sole approved target exception:** the TUI 8 × 18 terminal cell and full-row
  hit target contract. Terminal cells remain 8 × 18 px with 12 / 18 monospace
  text and 0.8 px tracking; full-row task/cell hit targets remain cell-based.
  All other surfaces use at least 40 px desktop controls and 44 × 44 px touch
  targets.
- **No other exceptions:** reference mockups and screenshots remain design
  inputs; TUI and app annotation notes wider than 75 ch are design-review
  commentary, not product body copy; all product-surface body copy is left
  aligned and held to 45–75 ch; the board contract maps all mockup raw type,
  control, radius, weight, and hex values to the reviewed system.
- **Rollout:** the reviewed Fleet board constraints supply the tokens,
  components, targets, and states adopted by the active zero-build board GUI;
  its reviewed real-host evidence and design documentation remain the review
  source of truth. The TUI and standalone app contracts are untouched, and the
  TUI cell/full-row exception requires no further approval.
- **Review method:** design inputs are reviewed as design inputs, not
  acceptance evidence. Before and after real-host captures for the side-panel,
  popup, and narrow-popup layouts are rendered in the selected test VM through
  the guarded runner and inspected for hierarchy, spacing, alignment, contrast,
  wrapping, clipping, overflow, and state coverage. Real-host visual evidence,
  structural assertions, and reviewed baselines remain separate from the
  HTML/CSS mockups and reference screenshots.
