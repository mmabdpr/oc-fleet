# UI design evidence

This document maps the reviewed Fleet interface design pass to the seven UI
design principle groups in [UI-DESIGN-PRINCIPLES.md](UI-DESIGN-PRINCIPLES.md).
It covers the three authoritative OpenPencil sources and their 1× previews:

- [`docs/design/fleet-board.fig`](design/fleet-board.fig) — Fleet board for the
  OpenCode Desktop host and in-host GUI, with side-panel, popup, narrow-popup,
  and component sheets plus four previews.
- [`docs/design/fleet-tui.fig`](design/fleet-tui.fig) — Fleet terminal TUI,
  with panel, popup, narrow, and component sheets plus four previews.
- [`docs/design/fleet-board-app.fig`](design/fleet-board-app.fig) — read-only
  standalone board app, with default, filtered-detail, error, and component
  sheets plus four previews.

The reference HTML and script mockups in `docs/design/` remain reference-only
inputs and are not authoritative design contracts, runtime code, build inputs,
or acceptance requirements. The editable `.fig` sources and their previews are
the reviewed artifacts product implementation derives from. This revision is
design-only: it changes no product code, tests, runtime, or persistence, and
reverting it has no runtime effect. Product GUI, TUI, and standalone app code and
their existing visual baselines predate this pass; adopting the reviewed tokens,
targets, and states is follow-up board work.

## Reviewed invariants

### Quantized design tokens

- **Spacing:** `4 / 8 / 12 / 16 / 24 / 32 / 48 / 64 px`, with an 8 px grid and
  4 px reserved for tight micro-adjustments.
- **Typography scale:** `12 / 14 / 16 / 20 / 25 / 31 px`; two families only:
  `Inter` for UI and `JetBrainsMono Nerd Font Mono` for terminal cells, task
  references, and tabular IDs.
- **Weights:** `400 / 600 / 700` only. No `500` weight or intermediate
  half-pixel scale remains in any artifact text node.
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

All three `.fig` files share one `Theme` variable collection with 51 color roles
(26 dark, 25 light), defined in OKLCH and bound to every visible fill, stroke,
and text layer. Raw hex values are rejected in layers and annotations. The
variable descriptions record the OKLCH triplet; resolved sRGB values are
computed from those OKLCH definitions.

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
active tabs, and links. Each artifact includes a `60-30-10-bar` specimen with
those widths and role labels. Semantic status colors are reserved for their
meanings: info blue, success green, warning amber, error/danger red, neutral
grey; status labels always accompany the color, and status never relies on
color alone. Grayscale hierarchy is verified before color in every artifact's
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

### Interaction states and layouts

Every artifact defines the full interaction state contract in an editable
component set named `Interaction state contract` with eight variants:
`Default`, `Hover`, `Focus`, `Active`, `Disabled`, `Loading`, `Empty`, and
`Error`. The Error variant carries inline explanation and a recovery action
(`Retry` in the board/TUI sheets, `Refresh` in the app sheet). Existing button
and control catalogs also record default, hover, focus, active, disabled, and
loading states; cards, columns, and dialogs record focus/blocked/empty/error
states.

Layout coverage is preserved across the supported surfaces:

- **Fleet board** — `fleet-board-side-panel`, `fleet-board-popup`,
  `fleet-board-narrow-popup`, and `fleet-board-components`: populated, loading,
  empty, no matches, error with retry, paused with reason, blocked, filters,
  tags, diagnostics, task detail modal, actions menu, sort dialog, settings,
  command palette, and rules/glossary overlays.
- **Fleet TUI** — `fleet-tui-panel`, `fleet-tui-popup`, `fleet-tui-narrow`, and
  `fleet-tui-components`: populated, loading, empty, no matches, filters and
  tags, error and retry, paused, blocked, statuses, detail, help, prompts,
  dialogs, menus, rules, maintenance, sync, glossary, restart confirmation, and
  loop status overlays at panel, popup, and narrow widths.
- **Fleet board app** — `fleet-board-app-default` (1440 × 900 read-only
  eight-lane board), `fleet-board-app-filtered-detail` (active filter with all
  eight lanes visible and a task detail modal overlay), `fleet-board-app-error`
  (missing-file read error keeping the last-good board visible with Refresh
  recovery), and `fleet-board-app-components` (tokens, states, targets,
  contrast, and read-only guarantee). App frames expose no write actions.

## Mapping the seven UI design principle groups

| Principle group | Reviewed tokens and specimens | Frames and evidence | Evaluation result |
| --- | --- | --- | --- |
| 1. Quantized design tokens | Every artifact has `design-principles-specimen` covering spacing 4/8/12/16/24/32/48/64, type 12/14/16/20/25/31, weights 400/600/700, radii 4/8/12, and two elevations; Theme variables hold all semantic roles. | Board components, TUI components, and app components sheets; `60-30-10-bar`, `elevation-1`, `elevation-2`, `radius-*`, `spacing-*`, `type-samples`, and `swatch-*` specimens. | 0 off-scale text nodes, 0 non-token radii, 0 off-scale padding/gaps, 51/51 OKLCH variable descriptions, 0 raw fills/strokes. |
| 2. Layout and spacing | 8 px grid with 4 px micro-adjustments; proximity notes pair internal 4–8 px gaps against external 24–32 px groups; left alignment and whitespace over dividers. | Board sheet layouts keep board lanes in one horizontal row; TUI 8 × 18 cell grid; app eight-lane row, toolbar, modal overlay, and `sheet-notes`; spacing specimens. | Spacing audit passes with only 4/8/12/16/24/32/48/64 values; line-length notes and 45–75 ch paragraph specimens present. |
| 3. Visual hierarchy | Primary/secondary/tertiary order through size, 400 vs 600–700 weight, and contrast; de-emphasize secondary detail; grayscale specimen before color. | Board/TUI/app `grayscale-hierarchy` specimens; headings and body styles; status labels with tonal color; board/app task hierarchy and TUI status hierarchy. | Weight audit: 400/600/700 only; 0 weight-500 nodes; grayscale notes and specimen present in all three artifacts. |
| 4. Typography | Inter 12/14/16/20/25/31; JetBrains Mono 12/18 on 8 × 18 cells with 0.8 px tracking; body leading 1.4–1.6, heading leading 1.1–1.25; 45–75 ch body copy. | `type-samples` and `terminal-cell-sample` specimens; TUI cell grid rows; board/app text hierarchy; component notes. | 0 off-scale sizes/families/line heights; 0 mixed family/weight text nodes; mono cells 12/18; line-length specimens 520 px wide with 14 px body copy. |
| 5. Color | 51 OKLCH dark/light semantic roles; 60/30/10 balance; fixed status green/amber/red/info; WCAG 4.5:1 body and 3:1 large/UI. | Dark and light `swatch-*` grids, `60-30-10-bar`, `grayscale-hierarchy`, contrast notes, and variable-bound layers in all three `.fig` sources. | 47 old palette values corrected; 0 raw fills/strokes; 0 raw-hex text; all contrast pairs meet thresholds; 60/30/10 specimen present. |
| 6. Interaction and state machines | Targets 40 px desktop and 44 × 44 px touch; navigation ≤ 7 items with progressive disclosure; complete eight-state contract with error recovery; sole TUI cell/full-row target exception. | `touch-target-44`, `btn-specimen-40`, `nav-item-*`, `Interaction state contract` in board/TUI/app; app read-only default/filter/error frames; board/TUI state tiles and overlays. | 0 controls under 40 px in board/app; touch 44 × 44 specimen present; state contract and error recovery present; all layout states present; TUI exception note present. |
| 7. Deterministic workflow | Ranked information architecture (priority 1/2/3), grayscale first, locked spacing/type, single accent and status colors only, then contrast/focus/non-happy verification. | `Ranked information architecture` notes and specimens in all three components sheets; grayscale, scale, accent, contrast, and state evidence in order. | Ranked IA, grayscale, locked scales, accent/status, contrast, focus, and state markers all present; deterministic read-only app states verified. |

## Pre-edit red evidence

Before editing the design sources, the new OpenPencil evaluation assertions were
run via stdin against the previous committed `.fig` artifacts and the absent app
artifact. They failed as expected:

- **Fleet board — 21 failures:** 47 wrong palette values and 51 role
  descriptions missing OKLCH; 1128 text nodes off-scale (including 13 px, 26 px,
  weight 500, and 12/16 line heights); 4 raw fills; 376 radius-6 nodes; 162
  spacing nodes at 11/20; 51 text nodes carrying raw hex annotations; missing
  eight-state contract and error recovery; missing 60/30/10, grayscale, ranked
  IA, elevation, OKLCH, line-length, navigation-limit, progressive-disclosure,
  TUI-exception, and 40/44 target markers; 293 interactive controls under 40 px;
  no 44 × 44 touch target specimen. Forbidden-view guard passed with 0
  matches.
- **Fleet TUI — 19 failures:** 47 wrong palette values and 51 role descriptions
  missing OKLCH; 1696 text nodes off-scale (including 13/18 rows, 12/16 compact
  captions, 30/36 and 22/28 sheet type); 7 radius-6 nodes; 67 raw-hex
  annotations; missing state contract/error recovery, target and spec markers,
  contrast markers, 44 × 44 specimen, and explicit state list. Forbidden-view
  guard passed with 0 matches.
- **Fleet board app — artifact absent:** `docs/design/fleet-board-app.fig` and
  its four previews did not exist, so the app page, four 1536-wide frames,
  1440 × 900 surfaces, eight-lane read-only boards, filtered detail modal,
  error/last-good recovery, and component sheet were all missing.

The same assertions passed after the revision, and the red/green evidence is
reproducible with `openpencil eval <file> --stdin --json` on the committed
sources (design-only, no product tests or Python).

## Post-edit verification results

All commands were run from the repository root with OpenPencil 0.19.0.

| Check | Fleet board | Fleet TUI | Fleet board app |
| --- | --- | --- | --- |
| Assertions | 0 failures | 0 failures | 0 failures |
| Off-scale text / raw paint / raw hex / forbidden-view | 0 / 0 / 0 / 0 | 0 / 0 / 0 / 0 | 0 / 0 / 0 / 0 |
| Text sizes observed | 12, 14, 16, 20, 25, 31 | 12, 14, 16, 25, 31 | 12, 14, 16, 20, 25, 31 |
| Weights observed | 400, 600, 700 | 400, 600, 700 | 400, 600, 700 |
| Families observed | Inter | Inter, JetBrainsMono Nerd Font Mono | Inter, JetBrainsMono Nerd Font Mono |
| Lint | 0 errors, 0 warnings, 1000 info | 0 errors, 0 warnings, 1443 info | 0 errors, 0 warnings, 296 info |
| Info | 3989 nodes; 1 page `Fleet board`; 12 component sets | 3425 nodes; 1 page `Fleet TUI`; 10 component sets | 958 nodes; 1 page `Fleet board app`; 1 component set (8 states) |
| Variables | 51 Theme roles, variable-bound | 51 Theme roles, variable-bound | 51 Theme roles, variable-bound |
| Fonts | Inter bundled; faithful: yes | Inter bundled + JetBrainsMono Nerd Font Mono local; faithful: yes | Inter bundled + JetBrainsMono Nerd Font Mono local; faithful: yes |
| Top-level 1536-wide frames | 4 | 4 | 4 |

Preview export and comparison (`openpencil export ... -f png -s 1`):

| Preview | Dimensions | Fresh re-export |
| --- | --- | --- |
| `fleet-board-side-panel.png` | 1536 × 3810 | byte-identical |
| `fleet-board-popup.png` | 1536 × 3762 | byte-identical |
| `fleet-board-narrow-popup.png` | 1536 × 4502 | byte-identical |
| `fleet-board-components.png` | 1536 × 7235 | byte-identical |
| `fleet-tui-panel.png` | 1536 × 6156 | byte-identical |
| `fleet-tui-popup.png` | 1536 × 6295 | byte-identical |
| `fleet-tui-narrow.png` | 1536 × 6223 | byte-identical |
| `fleet-tui-components.png` | 1536 × 7045 | byte-identical |
| `fleet-board-app-default.png` | 1536 × 1500 | byte-identical |
| `fleet-board-app-filtered-detail.png` | 1536 × 1388 | byte-identical |
| `fleet-board-app-error.png` | 1536 × 1348 | byte-identical |
| `fleet-board-app-components.png` | 1536 × 3680 | byte-identical |

All twelve previews are 8-bit RGBA PNGs at scale 1; every fresh re-export matches
its committed preview byte-for-byte with `cmp`.

## Approved exceptions and rollout

- **Sole approved target exception:** the TUI 8 × 18 terminal cell and full-row
  hit target contract. Terminal cells remain 8 × 18 px with 12 / 18 monospace
  text and 0.8 px tracking; full-row task/cell hit targets remain cell-based.
  All other surfaces use at least 40 px desktop controls and 44 × 44 px touch
  targets.
- **No other exceptions:** reference mockups remain reference-only; annotation
  notes wider than 75 ch are design-review commentary, not product body copy;
  all product-surface body copy is left aligned and held to 45–75 ch.
- **Rollout:** this design-only change replaces the editable sources, previews,
  and evidence documentation together. Product GUI, TUI, and standalone app
  implementation and baseline updates follow from these reviewed artifacts in
  separate implementation work; the TUI cell/full-row exception requires no
  further approval.
- **Review method:** all twelve 1× previews were exported from the committed
  sources and reviewed for hierarchy, spacing, alignment, contrast, wrapping,
  clipping, overflow, and state coverage. Interactive OpenPencil Desktop window
  inspection was not used in this environment; the CLI inspect, lint, eval,
  export, and byte-identical compare results above are the reproducible
  evidence. On an unlocked console, open the three `.fig` files in OpenPencil
  Desktop after any visual edit.
