# Fleet board UI design

This directory holds the reviewed interface design for the Fleet board, authored
in [OpenPencil](https://github.com/open-pencil/open-pencil), the locally run
open-source design tool described in the
[design workflow guide](../design-workflow.md). The editable `.fig` source and
its 1× PNG previews are the versioned design artifact that product UI changes
derive from.

The design uses synthetic workspace, task, rule, and glossary content only. It
covers the current supported layouts: the Tabs/Sidebar side panel, Popup, and
Narrow popup. It does not change product UI, tests, runtime, or visual
baselines. Implementation work waits for design approval, and reverting the
design artifact has no runtime effect.

## Files and export frames

Every preview is a top-level frame in the single page `Fleet board` of
`docs/design/fleet-board.fig`.

| Frame name | Preview | Dimensions | Purpose |
| --- | --- | --- | --- |
| `fleet-board-side-panel` | `docs/design/fleet-board-side-panel.png` | 1536 × 3564 | Tabs/Sidebar side panel at a known width, its edge states, and open overlays |
| `fleet-board-popup` | `docs/design/fleet-board-popup.png` | 1536 × 3522 | Popup layout, its edge states, and open overlays |
| `fleet-board-narrow-popup` | `docs/design/fleet-board-narrow-popup.png` | 1536 × 4024 | Narrow popup layout, its toolbar and menu routes, the command palette route, and open overlays |
| `fleet-board-components` | `docs/design/fleet-board-components.png` | 1536 × 4671 | Shared tokens, type and spacing scales, component and variant catalog, and accessibility notes |

Each design sheet contains annotated product screens beside notes about layout
math, action reachability, keyboard order, and host ownership. The notes are
part of the design review surface; they are not product copy.

## Layout behavior

### One scrollable row of whole lanes

All board lanes stay in one horizontally scrollable row. Lanes never wrap or
stack. Each lane header stays pinned above its own vertically scrolling card
list. Cards are title-first, followed by a weak identifier and labeled badges,
tags and flags, and any blocked reason in the danger treatment.

Whole lanes are sized from the usable horizontal space:

- For a known viewport width `W`, subtract horizontal padding, then compute
  `n = max(1, floor((available + 12) / 284))` and
  `width = floor((available - (n - 1) * 12) / n)`.
- For the side panel at width 623, padding is 16 per side, so `available = 591`,
  `n = 2`, and each of the two whole lanes is 289 wide with a 12 gap.
- When the surface width is absent or unreliable, use one non-shrinking
  full-width lane per visible page. The Popup frame shows one 608-wide lane in
  a 640-wide popup; the Narrow popup frame shows one 336-wide lane in a
  360-wide surface with compact padding 12.

The sheets render the populated lanes they show rather than every status lane:
the Tabs/Sidebar side panel shows two whole lanes (Backlog and Ready), while
Popup and Narrow popup each show one full-width whole lane page (Ready for
Popup; Backlog for the narrow main screen, Ready for its paused and diagnostics
screens). Other statuses appear as counts and badges, not as additional lanes.

No half-visible lane is left at rest. When more lanes remain, a visible
`Scroll sideways for more columns →` cue sits outside the scroller. A keyboard
lane-jump affordance can supplement this scroll order; it does not replace it.

### Task detail is always a modal

Opening a task shows the task detail dialog as a modal overlay above the board,
never inline at the page bottom. The host owns the modal frame, and the detail
uses a pinned header, a single scrolling body, and one set of section borders.
Rules, glossary, and board sync settings reuse the same dialog pattern so the
shell has one consistent dismissal and focus-return contract.

### Action hierarchy and reachability

The wide toolbar presents two wrapping groups:

1. `Run tick` as the single accent primary action, `Add task` as the secondary
   action, and `Pause` or `Resume` as a quiet state action.
2. Utility actions in a quieter group: `Refresh`, `Filter tasks…`,
   `Fleet actions`, the view switch, and `Restart loop`.

A compact sort row keeps `Sort columns`, the linked-sort toggle, and `Tags`
visible, and every lane header keeps its own tag and sort controls. Routine
load, tick, and build details sit in a read-only `Diagnostics` disclosure that
is always available and sends no request when opened. In keyboard order,
`Diagnostics` follows the sort row and precedes the lanes. Errors and `Retry`
stay outside that disclosure; a paused board is a labeled state with a visible
`Resume` control, not a color-only change.

The narrow popup keeps `Run tick`, `Add task`, and a `More ↓` menu in the
toolbar. `More ↓` holds `Pause`/`Resume`, `Refresh`, `Filter tasks…`,
`Fleet actions`, `Restart loop`, and a disabled `Popup only` view item because
placement is forced to the popup on a narrow surface. The sort row and lane
header sort controls stay visible, and `Fleet actions → Board sync` keeps
`Status`, `Plan`, `Enable`, `Sync now`, and `Disable` reachable. Sorting and
sync therefore do not depend on the hidden toolbar group.

### Recorded behavior deviations from the active GUI

- **Run tick disabling**: the design disables `Run tick` while loading and on
  an empty board; the active GUI currently disables it only while busy or
  unavailable, so implementation needs an empty-board rule to match the design.
- **Sorting dialog and target**: the design shows one unified host-owned
  `Sort columns` dialog (key, direction, and link sorts); the active GUI opens a
  per-lane `Sort <Lane>` select, flips direction with the lane arrow, and
  toggles `Link sorts` from the sort row.
- **Forced placement**: the design disables the view switch as `Popup only`
  when the surface is narrow or has no shell tab; the active GUI forces Popup
  placement there and makes the view toggle a no-op.

### Palette route without a shell tab

The command palette route is available in every current layout. The palette
lists `Fleet: Toggle panel` (with its description of opening the board panel in
any layout) and accepts `/fleet`; both open the board panel or popup without
requiring a shell tab and without asking the user to change layout or reopen a
session. When the surface is narrow or has no shell tab, placement is forced to
the Popup and the view switch is disabled as `Popup only`. The Narrow popup
sheet previews this route next to the board itself.

## States and interactions shown

Each layout sheet includes populated, loading, empty, no-results, error/retry,
paused, and expanded diagnostics states. The no-results and error/retry tiles
are cropped detail tiles that omit the main toolbar; on the full screen the
toolbar remains visible and usable. Together the sheets cover:

- populated screens across the rendered whole lanes: two whole lanes in the
  Tabs/Sidebar side panel (Backlog and Ready, with paused and diagnostics
  variants showing Ready with In progress or Blocked) and one full-width whole
  lane page in Popup (Ready) and Narrow popup (Backlog main; Ready for paused
  and diagnostics). Populated lane variants rendered are Backlog, Ready, In
  progress, and Blocked; Review, Done, and Cancelled appear as counts or
  status badges rather than whole lanes;
- loading placeholders with `loading…` titles and indeterminate counts, with
  `Run tick` disabled;
- an empty board with per-lane `No tasks` copy, with `Run tick` disabled with
  no work to advance;
- a filter with matching count, active filter text, `No matches`, and
  `Clear filter` shown together in a cropped detail tile;
- an error state cropped detail tile with an inline message and `Retry`; on the
  full screen the toolbar remains visible and usable, and errors and `Retry`
  stay outside the `Diagnostics` disclosure;
- a paused state with a labeled paused reason and `Resume`;
- expanded read-only diagnostics showing load, tick, and version lines with a
  clearly synthetic `commit 0000000` placeholder;
- open overlays: the base task-details modal over a dimmed board, the Fleet
  actions menu, the unified `Sort columns` dialog (design deviation), the
  Narrow popup `More ↓` menu, Board sync settings, and the command palette.

The component catalog sheet pairs reusable shell, toolbar, lane, card, badge,
button, and dialog variants with their normal, hover, focus, disabled, loading,
and blocked forms. Labels always appear alongside status, risk, size, and
severity color.

## Design tokens

The `.fig` defines 51 color variables in a `Theme` collection: 26 dark
reference roles and 25 light reference roles. The previews use the dark
reference as their working canvas; the components sheet includes a light theme
sample. Product code must map these semantic roles to the host's semantic
tokens (`text-base`, `text-weak`, `border-weak`, `status-info`,
`status-success`, `status-danger`, and their peers) rather than hardcoding the
reference hex values where a host token exists.

### Dark reference roles

| Token | Value | Role |
| --- | --- | --- |
| `surface-canvas` | `#0B1120` | Board canvas behind lanes |
| `surface-panel` | `#111827` | Shell and header surface |
| `surface-raised` | `#182235` | Card and dialog surface |
| `surface-hover` | `#202D44` | Hovered control or card |
| `surface-inset` | `#0E1626` | Inputs, inset wells, code |
| `border-subtle` | `#2A3A52` | Single card and divider outline |
| `border-control` | `#5B7091` | Control outline |
| `border-strong` | `#7D93B4` | Emphasized outline |
| `text-base` | `#E8EEF7` | Primary text |
| `text-weak` | `#A9B7CB` | Secondary text and metadata |
| `text-muted` | `#8E9DB3` | Quietest text |
| `text-inverse` | `#FFFFFF` | Text on accent fills |
| `accent` | `#2563EB` | `Run tick` primary fill |
| `accent-hover` | `#1D4ED8` | Primary hover |
| `accent-soft` | `#1B2C4B` | Primary-tinted surface |
| `focus-ring` | `#7CB7FF` | Focus outline and ring |
| `status-info` | `#7CC4FF` | In progress and information |
| `status-success` | `#86E0A3` | Done and trivial risk |
| `status-danger` | `#FF9494` | Blocked, risky, and S1 severity |
| `status-warn` | `#FCD34D` | Warning and S2 severity |
| `status-neutral` | `#A9B7CB` | Backlog, cancelled, unclassified, S3 |
| `status-info-bg` | `#12283F` | Information badge tint |
| `status-success-bg` | `#12301F` | Success badge tint |
| `status-danger-bg` | `#3A1A20` | Danger badge tint |
| `status-warn-bg` | `#352A12` | Warning badge tint |
| `scrim` | `#060A12` | Modal scrim over the board |

### Light reference roles

| Token | Value | Role |
| --- | --- | --- |
| `light-surface-canvas` | `#F3F6FB` | Board canvas |
| `light-surface-panel` | `#FFFFFF` | Shell and header surface |
| `light-surface-raised` | `#FFFFFF` | Card and dialog surface |
| `light-surface-hover` | `#EEF2F8` | Hovered control or card |
| `light-surface-inset` | `#EEF2F8` | Inputs and inset wells |
| `light-border-subtle` | `#D5DEEA` | Outline |
| `light-border-control` | `#6B7F99` | Control outline |
| `light-border-strong` | `#51637A` | Emphasized outline |
| `light-text-base` | `#0F172A` | Primary text |
| `light-text-weak` | `#4B5B73` | Secondary text and metadata |
| `light-text-muted` | `#5E6E85` | Quietest text |
| `light-text-inverse` | `#FFFFFF` | Text on accent fills |
| `light-accent` | `#1D4ED8` | Primary fill |
| `light-accent-soft` | `#E4ECFB` | Primary-tinted surface |
| `light-focus-ring` | `#1D4ED8` | Focus outline and ring |
| `light-status-info` | `#155EAF` | In progress and information |
| `light-status-success` | `#166534` | Done and trivial risk |
| `light-status-danger` | `#B42318` | Blocked, risky, and S1 severity |
| `light-status-warn` | `#8A4B08` | Warning and S2 severity |
| `light-status-neutral` | `#4B5B73` | Backlog, cancelled, unclassified, S3 |
| `light-status-info-bg` | `#E5F0FC` | Information badge tint |
| `light-status-success-bg` | `#E6F4EA` | Success badge tint |
| `light-status-danger-bg` | `#FBEAE8` | Danger badge tint |
| `light-status-warn-bg` | `#FBF1DC` | Warning badge tint |
| `light-scrim` | `#0F172A` | Modal scrim |

### Status, risk, size, and severity mapping

Color is never the only signal: every badge carries its text label.

| Dimension | Values and semantic color |
| --- | --- |
| Status | Backlog, Ready, Review, Cancelled → neutral; In progress → info; Blocked → danger; Done → success |
| Risk | trivial → success; standard → info; risky → danger; unclassified → neutral |
| Size | XS, S, M, L → neutral outlined badges with labels |
| Severity | S1 → danger; S2 → warning; S3 → neutral |
| Rule severity | Must → danger accent text and label; Should → neutral label |

### Typography, spacing, and radii

Type uses the Inter family (or the host's default interface font when mapped to
the product). No text is smaller than 12 px.

| Role | Size / line height | Weight |
| --- | --- | --- |
| Board title | 18 / 24 | 600 |
| Dialog title | 16 / 22 | 600 |
| Card, lane, and section title | 13 / 18 | 600 |
| Body | 12 / 18 | 400 |
| Control and badge | 12 / 16 | 600 |
| Metadata | 12 / 16 | 400–500 |

Spacing uses a 4 px base scale: 4, 8, 12, 16, 20, 24. Lane gap is 12, card
padding 12, card gap 8, panel padding 16 (12 compact), and dialog section gap
12 with 4–6 between rows. Radii are 4 for badges, 6 for controls, 8 for cards,
12 for sheets and dialogs, plus a 2 px focus ring. Cards use one border level;
no nested decorative borders or shadows are added. Elevation, focus styling,
motion, controls, popovers, and destructive confirmations remain host-owned.

### Contrast checks

Measured pairs on the reference palette meet WCAG AA for text (4.5:1) and
non-text focus/control contrast (3:1):

- Dark: `text-base` on `surface-canvas` 16.1:1; `text-weak` on
  `surface-raised` 7.8:1; `text-inverse` on `accent` 5.2:1; `focus-ring` on
  `surface-raised` 7.6:1; `status-info` on `status-info-bg` 8.0:1;
  `status-danger` on `status-danger-bg` 7.4:1.
- Light: `light-text-base` on `light-surface-panel` 17.9:1; `light-text-weak`
  on `light-surface-panel` 6.9:1; `light-text-inverse` on `light-accent` 6.7:1;
  `light-focus-ring` on `light-surface-panel` 6.7:1.

Accent blue is not used for body text on dark surfaces; informational text uses
`status-info` so it keeps AA contrast.

## Component catalog

The components sheet holds reusable OpenPencil component sets and examples:

- **Buttons**: Primary, Primary hover, Secondary, Ghost, Focus, Disabled, and
  Loading.
- **Badges**: status badges (Backlog, Ready, In progress, Review, Blocked, Done,
  Cancelled), risk badges (trivial, standard, risky, unclassified), size badges
  (XS, S, M, L), task severity badges (S1, S2, S3), and rule severity badges
  (Must, Should).
- **Task cards**: Default, Hover, Focus, and Blocked.
- **Lanes**: Populated, Empty, Loading, No matches, and Unavailable.
- **Shell headers**: Default, Paused, and Loading.
- **Toolbars**: Wide and Narrow.
- **Dialogs**: Task details, Project rules, Project glossary, and Board sync
  settings. The Task details variant shows the base pinned-header, single-body
  shell; secondary detail states are deferred and listed under Limitations.
- **Host-owned controls**: text input, select, checkbox, and destructive
  confirmation examples, noting that the host renders the live controls.

## Accessibility and interaction contract

- **Keyboard order**: `Run tick`, then `Add task`, then the remaining toolbar
  controls, then the sort row, then Diagnostics after the sort row, then the
  lane row left to right, then cards top to bottom within each lane. `Enter` or
  `Space` activates focused controls and cards. In the Narrow popup layout,
  `More ↓` is the single entry point for utility actions after the two primary
  buttons.
- **Visible focus**: every interactive element shows the 2 px `focus-ring` on
  keyboard focus; focused cards keep their 1 px outline plus the 2 px ring. Focus
  is never removed without a replacement indicator.
- **Dialog dismissal and focus return**: `Escape` and the close control dismiss
  a dialog or menu; focus returns to the control that opened it. Task detail
  keeps its header pinned while the body scrolls, and focus can move into the
  scrolling body.
- **Labels alongside color**: all status, risk, size, severity, paused, and
  blocked signals include visible text labels; color is supplementary.
- **Narrow-width clipping**: labels wrap or truncate only with an accessible
  full value in the detail view; controls keep at least a 24 px target, and
  toolbars wrap or collapse into `More ↓` instead of clipping. No half lane is
  shown at rest.
- **Diagnostics**: opening or reading the read-only diagnostics disclosure
  performs no request. Errors and `Retry` stay visible outside it.
- **Host ownership**: the host supplies text inputs, selects, checkboxes,
  popovers, focus management inside host dialogs, destructive confirmations,
  motion, and elevation. The design supplies layout, hierarchy, semantic
  tokens, labeled states, and the dialog structure those host primitives fill.

## Design rationale and deliberate choices

The artifact records the current Fleet board design decisions directly:

- **Core visual system**: title-first cards; semantic status, risk, size, and
  severity tokens with labels; a single accent `Run tick` primary action; a
  quiet utility action group; a single border level on cards; whole-lane sizing
  from usable width; consolidated diagnostics behind a disclosure; and
  host-owned controls and dialogs.
- **Whole-lane pages with a scroll cue**: `Tabs/Sidebar side panel` shows two
  whole lanes at its known width, while `Popup` and `Narrow popup` show one
  full-width whole lane page with `Scroll sideways for more columns →` instead
  of a clipped partial lane as a teaser.
- **Minimum 12 px metadata and badges**: all text is at least 12 px to meet the
  lint minimum and keep labels legible at narrow widths, accepting slightly
  larger cards.
- **`Restart loop` remains reachable**: it stays visible in the wide utility
  group and inside `More ↓` in the Narrow popup toolbar, rather than being
  removed or hidden behind an extra submenu, so every existing board action
  remains reachable in the active GUI's action inventory.
- **Shared dialog pattern for settings and rules**: task details, project rules,
  project glossary, and board sync settings use the same pinned-header,
  single-scroller dialog structure, dropping nested border frames.
- **Narrow sorting and sync**: the compact toolbar hides utility actions under
  `More ↓`, while the sort row, lane sort controls, tag filters, and the
  `Fleet actions → Board sync` path stay reachable without expanding the
  toolbar.
- **Light theme documented and sampled**: dark is shown in the working previews
  and all 25 light roles plus a light sample appear on the components sheet.
- **Current layouts only**: the artifact shows `Tabs/Sidebar side panel`,
  `Popup`, and `Narrow popup`, and excludes retired layouts.

## Human review and approval checklist

1. **Human OpenPencil Desktop inspection (required):** on an unlocked console,
   open `docs/design/fleet-board.fig` in OpenPencil Desktop:
   ```sh
   open -a OpenPencil docs/design/fleet-board.fig
   ```
   The CLI inspect, lint, and pixel-identical re-export checks do not replace
   this visual inspection. When the console is locked, record that limitation
   and perform this step on an unlocked console before approval.
2. Inspect all four frames (`fleet-board-side-panel`, `fleet-board-popup`,
   `fleet-board-narrow-popup`, `fleet-board-components`) in OpenPencil Desktop
   and compare them with their committed PNG previews.
3. Confirm tokens, type and spacing scales, component variants, every current
   layout, and the States and interactions shown list are present, and that the
   deferred states listed in Limitations are not claimed as shown.
4. Check labels alongside color, text and control contrast, keyboard order
   (including `Diagnostics` after the sort row), visible focus, dialog dismissal
   and focus return, and narrow-width behavior.
5. Confirm the narrow toolbar keeps every action reachable, sorting remains
   available, sync is reachable through `Fleet actions → Board sync`, forced
   placement disables the view switch as `Popup only`, and the palette route
   opens the board without a shell tab.
6. Confirm the artifact contains only synthetic content and no retired layouts.
7. Request revisions by updating the `.fig` source and regenerating every
   affected preview together; record approval through the normal review flow.
8. Start implementation only after the design is approved. Reverting the design
   artifact commit alone has no runtime effect.

## Verified commands and outputs

These commands were run from the repository root with OpenPencil 0.19.0 on
macOS. Re-run `openpencil --version` and `openpencil --help` after upgrading the
CLI.

### Inspect, lint, and locate frames

```sh
openpencil --version
openpencil --help
openpencil info docs/design/fleet-board.fig
openpencil tree docs/design/fleet-board.fig --depth 1
openpencil variables docs/design/fleet-board.fig
openpencil tokens docs/design/fleet-board.fig
openpencil lint docs/design/fleet-board.fig
openpencil find docs/design/fleet-board.fig --name fleet-board-side-panel --type FRAME --json
```

Observed exit codes and results:

- `--version` (exit 0): `0.19.0`. `--help` (exit 0): listed the available
  commands including `find`, `info`, `lint`, `tree`, `variables`, `tokens`, and
  `export`.
- `info` (exit 0): `1 pages`, `3914 nodes` — `2503 FRAME`, `1355 TEXT`,
  `11 COMPONENT_SET`, `45 COMPONENT`; fonts `Inter`.
- `tree --depth 1` (exit 0): page `Fleet board` containing the four top-level
  frame names listed above.
- `variables` (exit 0): a `Theme` collection with the 51 color variables listed
  in this document; `tokens` (exit 0) prints the same values as CSS custom
  properties.
- `lint` (exit 0): `Lint issues: 0 errors, 0 warnings, 963 info`. The
  informational notices are layout-style hints (mostly deep nesting and mixed
  style notices from imported layers), not contrast or target-size errors.
- `find` (exit 0): returned the frame's node id in JSON; resolve ids at run
  time as shown below rather than copying them.

### Re-export every frame and compare pixels

Run this from the repository root. It writes only into a temporary scratch
directory and compares each re-export against the committed preview:

```sh
scratch="$(mktemp -d)"
for frame in fleet-board-side-panel fleet-board-popup fleet-board-narrow-popup fleet-board-components; do
  node_id="$(openpencil find docs/design/fleet-board.fig --name "$frame" --type FRAME --json | node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>console.log(JSON.parse(s).nodes[0].id))')"
  openpencil export docs/design/fleet-board.fig -f png -s 1 --node="$node_id" -o "$scratch/$frame.png"
  file "$scratch/$frame.png"
  cmp "docs/design/$frame.png" "$scratch/$frame.png"
done
echo "scratch: $scratch"
```

Observed results: every `find`, `export`, `file`, and `cmp` exited 0. Export
targeted each named frame's node id at scale 1 and wrote
`$scratch/<frame>.png`. `file` reported `PNG image data, 1536 x 3564`, `1536 x
3522`, `1536 x 4024`, and `1536 x 4671` for the four frames respectively, all
8-bit/color RGBA and non-interlaced. `cmp` produced no output and exited 0 for
all four frames, confirming each committed preview is byte-identical to a fresh
render of the committed `.fig`.

To export a single named frame directly into the committed preview paths (update
the source and previews together):

```sh
node_id="$(openpencil find docs/design/fleet-board.fig --name fleet-board-side-panel --type FRAME --json | node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>console.log(JSON.parse(s).nodes[0].id))')"
openpencil export docs/design/fleet-board.fig -f png -s 1 --node="$node_id" -o docs/design/fleet-board-side-panel.png
file docs/design/fleet-board-side-panel.png
```

## Limitations and re-verification

- These are OpenPencil design sheets and CLI-rendered previews, not captures of
  the live OpenCode Desktop host. Host-owned controls, fonts, focus rings, and
  motion are sketched as examples and must follow host semantics in product
  code.
- Missing states are deferred and not designed in this artifact: task-detail
  secondary states (loading and error placeholders), missing-board and
  uninitialized-workspace states (`No Fleet board in this workspace`, `Check
  again`), attachment action states (`Add attachment`, `Open`, `Remove` on
  task detail), and linked-task/trail-link rendering. The Task details dialog
  shows only the base pinned-header and single scrolling body; these states are
  not claimed as shown and need a later design pass.
- Interactive desktop inspection requires an unlocked macOS console. In the
  verification environment used for this artifact, `open -a OpenPencil
  docs/design/fleet-board.fig` exited 0 and the app process started, but the
  console session was locked (`CGSSessionScreenIsLocked = Yes`) and
  accessibility exposed zero windows, so the Desktop window could not be
  activated or captured. The source was verified with the CLI inspect, lint,
  and pixel-identical re-export checks above. On an unlocked console, open the
  committed `.fig` in OpenPencil Desktop and inspect every frame; re-run the
  commands above after any edit or OpenPencil upgrade.
- Keep offline checks and previews reproducible by using the built-in Inter
  font or locally installed fonts, and optionally prefix CLI commands with the
  network-denial `sandbox-exec` profile described in the
  [design workflow guide](../design-workflow.md).
- If the host exposes fewer semantic tokens than the roles listed here, map to
  the closest host token and record the fallback in the implementation change;
  do not hardcode reference palette hex values into product styles.
