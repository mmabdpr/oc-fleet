# Automated visual and layout regression checks

Part of the [testing guide](TESTING.md). The gate catches what interaction tests
do not: horizontal overflow, clipped columns or headers, card text spilling
outside borders, overlapping controls or text, and broken geometry at
representative panel and terminal sizes. It captures real frames and screenshots
for the Desktop Fleet GUI and the Fleet TUI, runs deterministic geometry
assertions, and compares reviewed baselines. It uses isolated browser profiles
and fixture host adapters only and never asks the user to change OpenCode's
Interface layout or edits `drafts.sqlite`. It runs only in the selected VM
([VM runner](testing-vm-runner.md)).

## Harness and fixtures

- `plugin/test/e2e/harness/visual-layout.ts`: deterministic analyzers and review
  rendering. `GUI_GEOMETRY_EXPRESSION` runs in the real page and records element
  rectangles, scroll/client sizes, computed `overflowX` and `flexWrap`, text
  color, and ancestor keys. `analyzeGuiLayout` checks document and container
  horizontal overflow (board panel, board dialog, select dialog, task dialog
  overlay and frame), viewport overflow, the column contract (`column-layout`,
  `column-wrap`), clipped columns and headers, wrapped column header controls
  (`column-header-wrap`, requiring the title, sort, flip, and count to share one
  row), card bounds and text spill, column/card overlap, overlapping leaf
  controls/text, and rejects a `fleet-detail`
  element not descended from both `host-dialog-task` and `host-dialog-task-frame`
  (`task-detail-overlay`). `analyzeTuiLayout` parses the captured terminal frame
  and checks row bounds, broken borders, panel header controls/context, footer
  hints and close control, whole-lane 37-cell columns with a one-cell gap
  (stride 38), lane header sort/count padding, flat card rows with status glyphs
  and a selected-card `▌` gutter, card spill into lane padding or gaps, and
  missing lanes, cards, or selection. Popup frames keep the bordered host
  surface contract: box bounds, side and bottom borders, footer overlap, and
  content outside the popup. Lanes clipped at the viewport edge by horizontal
  scrolling are accepted while they preserve the whole-lane grid.
  `normalizeTuiFrame` makes frames diffable; `renderTerminalFrameSvg` renders a
  frame as a standalone monochrome SVG with an explicit dark background and fixed
  monospace cells (`Menlo, 'DejaVu Sans Mono', monospace`), placing each code
  point with an explicit `x` position (`padding + index * 8.4`, one decimal) so
  box borders and lane cells stay aligned; empty lines keep only the left padding
  position. PNG conversions use the same Chromium rasterizer for before/after
  captures (frames carry no ANSI color, so color and contrast review uses the GUI
  PNGs and the TUI host-theme state tests).
- `harness/visual-baseline.ts`: platform-tolerant GUI layout fingerprint
  (scenario, viewport width, container width from the panel, board dialog, or task
  dialog frame, column widths and card order, sorted rendered element keys) and
  GUI/TUI baseline comparison.
- `harness/design-tokens.ts`: reviewed card design-token probes.
  `DESIGN_TOKEN_PROBES` address the size badge (`XS`/`S`/`M`/`L`), risk badge
  (trivial/standard/risky/unclassified), and priority badge and value through
  stable `[data-key]` selectors; `GUI_DESIGN_TOKEN_EXPRESSION` records exact
  computed `text`, `color`, `fontSize`, border width/style/color, `borderRadius`,
  and `padding`. `diffDesignTokens` reports unexpected or missing probes and each
  mismatch as `probe.field: expected ..., got ...`, with no tolerance.
- `harness/visual-review.ts`: baseline review manifest. `collectBaselineEntries`
  SHA-256 hashes every file under `plugin/test/e2e/visual/baselines/` except the
  manifest (forward-slash sorted); `normalizeBaselineReviewNote` requires at least
  12 trimmed characters; `createReviewManifest` writes version 1 with
  `reviewed: true`, the note, and entries; `diffReviewManifest` reports malformed
  manifests, short or missing notes, missing or extra files, and hash mismatches.
- `visual-regression.test.tsx`: true external-boundary checks. GUI scenarios drive
  the packaged `plugin/gui` modules in a real Chromium-family browser through
  `DesktopGuiHost`, capture PNGs over CDP, and compare layout fingerprints, exact
  token snapshots, and the manifest. TUI scenarios launch the real OpenTUI
  fixture on a real PTY. `visual-harness.test.tsx` holds the state-based unit and
  contract tests for analyzers, diffing, manifest hashing, SVG rendering, and
  fixture states.
- `fixtures/plugin-host.js` maps the `@opencode/ui` layout props the GUI uses
  (`"full"`, numeric and percentage sizes, `minW`, `shrink`, `grow`, `gap`, `pad`,
  `border`, `radius`, `clip`, `scrollX`, `scrollY`, `wrap`, `align`, text
  properties including `lineHeight` and `textAlign`, button
  variant/pressed/loading) to CSS and
  supports deterministic states through query parameters:
  `mode=side|popup|no-shell-tab|no-session|error`, `width=<px>` (default 623); removed or unknown modes fail closed instead of falling back to a default layout,
  `placement=mobile`, `state=loading|error`, the opt-in loop scenarios
  `loop=orchestrator-open|orchestrator-return`, and the seeded regressions
  `layout=broken|stacked`, `detail=inline`, `design=drift`. Short-window
  fixture sizing is declarative CSS in `fixtures/plugin-host.html`: a
  `@media (max-height: 330px)` rule matching the test's short viewport gives
  the shell a definite viewport-bounded height so the sidebar and board dialog
  flex into the space below the command bar; taller windows keep their existing
  sizing. The loop parameters
  return a running Fleet loop with an orchestrator parent so the GUI
  scenarios prove the toolbar has no loop or orchestrator buttons while the
  Fleet actions menu still offers the orchestrator entry; the default loop
  reply stays idle. It emulates CSS box
  layout but does not measure host fonts, so font metrics and text height are
  excluded from baseline geometry. It exposes `dismissDialog()` for host
  dismissal tests and never calls the task dialog callback from `Dialog.Close()`.
  `fixtures/tui-host.tsx` reads `TUI_HOST_STATE`
  (`populated|empty|loading|error|blocked`), the optional `TUI_HOST_ACTION`
  (`glossary` waits for the `oc-fleet.open` keymap command and runs
  `/fleet glossary` through the real keymap dispatch), and the opt-in
  `TUI_HOST_SCENARIO`
  (`orchestrator-open|orchestrator-return`).
- `harness/board-data.ts` owns the fixture data: populated, empty, blocked (with a
  reason), a token-variant board covering `XS`/`S`/`M`/`L` sizes and
  trivial/standard/risky/unclassified risks, and glossary rows with active terms,
  aliases, a long definition and alias list, and one archived term that the view
  filters out. Fixtures never touch the user's board, layout, or `drafts.sqlite`.

## Covered scenarios

- GUI: side panel (~623px) populated, empty, loading, error, blocked, and open
  sort dialog; narrow 360px side panel, 500px mobile placement, wide popup dialog
  (~623px), and narrow popup (~360px), each populated.
  Mobile asserts `mobile` placement at 500px and whole columns in one row: one
  476px column from the responsive formula, same vertical position, left to
  right, `overflowX: auto` with `scrollWidth > clientWidth`, no wrap.
- Long-list header and board view: a populated fixture with 18 long-title Done
  tasks is checked at 360px, 500px, and 623px after switching to Board view.
  The analyzer reports no layout violations, the Fleet loop chip stays inside
  the header bounds, columns remain in one horizontal row, all 18 Done cards
  render, and the panel and Done card list keep their vertical scroll
  configuration.
- Task detail: `gui-side-task-detail` (overlay `host-dialog-task` with the board
  mounted: `fleet-columns` and `host-dialog-task-frame` present) and
  `gui-narrow-popup-task-detail` (board dialog and `fleet-columns` absent,
  `host-dialog-task` present), both with full-size screenshots and baselines.
- `gui-tokens`: side panel against the token-variant board, comparing the layout
  baseline and the exact design-token baseline.
- Glossary: `gui-glossary-side`, `gui-glossary-popup`, and
  `gui-glossary-narrow-popup` open **Fleet actions → Open glossary** in the
  sidebar, popup, and 360px narrow popup layouts. They assert the glossary panel
  replaces the board region, active terms
  and avoid aliases render while the archived term is omitted, the layout analyzer
  reports no violations, and the browser RPC journal contains only the glossary
  query for the open action. `tui-glossary` runs the TUI glossary action, analyzes
  the dialog as an overlay, and asserts the rendered terms, definitions, and avoid
  aliases.
- GUI actions and menus: captured evidence scenarios cover Fleet actions, the
  rules menu, the rule kind picker, the workspace context dialog, and the
  loop-parent scenarios asserting the toolbar keeps no loop or orchestrator
  buttons, each asserting no layout violations and canonical labels.
- TUI: 150x45 populated panel, empty, loading, error, blocked, open sort dialog,
  tag chips and overflow, board and lane tag filters, glossary, orchestrator open
  and return actions, the TUI help dialog, and the 150x45 popup; the narrow
  80x50 panel is also covered. The populated, blocked, and tag-overflow captures
  are checked for flat borderless lanes, status glyphs, and a selected-card `▌`
  gutter. Populated frames include the `[ restart loop ]` toolbar control, and
  the `/fleet restart-loop` footer hint appears in the popup, narrow, loading,
  and error frames. A real-terminal interaction case clicks `[ restart loop ]`
  and asserts both the rendered running-loop state and the persisted fresh loop
  session.
- Seeded regressions run through the real plugin and are asserted directly
  (see [seeded fixtures](#seeded-regression-fixtures)).

## Structural design contracts

Real-host tests assert these contracts directly, alongside screenshot
review; `gui-presentation-regression.test.tsx` holds the true-browser checks and
`visual-harness.test.tsx` the analyzer and baseline tests:

- **Board columns stay in one horizontally scrollable row.** The analyzer rejects
  a column row that is not a horizontal `auto`/`scroll` scroller (`column-layout`),
  a wrapped row or columns at different vertical positions (`column-wrap`), and
  columns out of left-to-right order (`column-layout`). Browser tests assert
  whole-column sizing (289px each at the 623px side width, 336px at 360px, and a
  non-shrinking full-width column when the surface width is absent for the popup
  and narrow popup), one row, increasing positions, `overflowX: auto`, no wrap,
  `flexWrap: nowrap`, and `scrollWidth > clientWidth`, probing all seven columns.
- **Each column scrolls its own cards vertically.** The row is bounded to the
  viewport and scrolls horizontally only (`overflow-y` not `auto`/`scroll`); every
  column has a fixed header (`fleet-column-header-<id>`) and a card list
  (`fleet-column-cards-<id>`) that owns the vertical scroll. The analyzer rejects
  a vertically scrolling row and a card list that is missing or not an
  `auto`/`scroll` vertical scroller (`column-layout`). The presentation suite
  launches a short host with an opt-in CDP CSS viewport of 1280x330 and opens the
  fixture in the side and popup layouts; the fixture's
  `@media (max-height: 330px)` CSS supplies the definite height chain at that
  height. It asserts the 330px
  viewport, a positive-height row that contains its content at zero vertical
  offset, all seven columns on one horizontal line, and a positive-height,
  overflowing Done list. It then scrolls Done into view, sends a real CDP
  `mouseWheel` over its card list, and asserts only that list's `scrollTop`
  changes, the row stays at `scrollTop` 0, and headers keep position.
- **Task detail is a host-owned modal overlay,** never inline at the page bottom:
  `host-dialog-task` and `host-dialog-task-frame` exist (board mounted in the side
  layout; board dialog and columns absent in the narrow popup task detail
  scenario). Host dismissal
  tests verify `onDismiss` clears the detail state, removes the overlay, and
  restores the board popup in the narrow layout.
- **Task detail opens with its top action bar above the title and description
  visible.** When the dialog opens, back, previous/next, change request
  reference, refresh, actions, and close share the pinned top bar above the
  title, and the Overview description is visible without scrolling.
  `desktop-workflow.test.tsx` asserts both in the sidebar and popup layouts
  against a task with a long acceptance list and checkpoint log, switches to
  the Reviews, Activity, and Files tabs to assert their content, and separately
  wheel-scrolls the Files tab to its last attachment. The 360px narrow popup
  task detail and glossary scenarios are covered by
  `visual-regression.test.tsx`.
- **Risk and size badges use reviewed semantic tokens.** The board model maps
  standard risk to the `status-info` token, risky to `status-danger`, trivial
  to `status-success`, and unclassified to `text-weak`; the browser fixture
  resolves those dark-theme roles to sRGB (`rgb(111, 200, 255)`,
  `rgb(255, 141, 143)`, `rgb(124, 221, 147)`, `rgb(181, 191, 203)`), and
  the `gui-tokens` baseline records those resolved colors. The view renders
  risk badge text with the semantic `riskTone` token as its color (the model
  also keeps a `riskColor` CSS-variable field for state assertions), and a dedicated
  browser check compares every fixture dark-theme CSS variable against the
  OKLCH roles in `PANEL_DESIGN_TOKENS`. Risk badges render a visible subtle
  border; badge text uses the 12 px metadata size in bordered, 4 px-radius,
  4 px-padded rows, while the rest of the card metadata is 12 px, with size text
  in the weak text token and priority text in the base text token.
- **The Fleet TUI uses the flat mockup hierarchy directly.** State-based render
  tests load the active `./tui` package export (`plugin/src/tui.tsx`) through the
  owned plugin host ports and assert borderless lanes and cards (no border
  attribute), eight whole 37-cell lanes, bold header, lane, card, and section
  titles, muted metadata, a single selected-card `▌` gutter inside the selection
  surface, the status glyph set (`◌○◐◕⊘●✕` beside the `▌` gutter), wrapped card
  titles up to two lines, wrapped detail headers up to three lines, and the
  mockup palette resolved through host theme roles with WCAG AA contrast fallback
  for normal and selected surfaces. Host prompts, selects, dialogs, focus,
  keyboard and mouse controls, filters, sorts, help, glossary, attachments, and
  status lines stay on their existing ports. The contract analyzer accepts
  150x45, 80x50, and narrow 40x14 popup frames and rejects seeded overflow,
  overlap, header, footer, selection, card-spill, and popup defects. A contract
  check confirms the `./tui` export resolves to the same entry the terminal
  fixture imports. Collaboration tests cover mouse press/release dialog timing,
  keyboard sort/filter/view/refresh, attachment selection, logging, and dialogs
  through the owned host ports. External PTY interaction, workflow, and visual
  suites run only in the selected VM.
- **The active GUI adopts the reviewed design tokens directly.**
  `plugin/gui/board-model.js` owns `PANEL_DESIGN_TOKENS` as the single source:
  the 51 OKLCH semantic roles (26 dark, 25 light), type scale 12/14/16/20/25/31
  with line heights 18/20/24/24/30/36, weights 400/600/700, spacing
  4/8/12/16/24/32/48/64, radii 4/8/12, two elevation levels, 40 px desktop and
  44 px touch targets, the 272/12/16/12 column math, and the eight-state
  interaction contract. `gui/init.js` injects those tokens into
  `createPsychoscriptHost`, which passes them to `createView(tokens)`;
  `gui/view.js` has no `require` and no ESLint allowance. State-based tests
  check the token values, column math, and projected list/board/detail models;
  contract tests check the header loop chip and stage menu, load label, paired
  notice action, All-plus-seven lane strip with inert Archived, Search/Filter/
  Sort/List/Board toolbar, collapsed Done/Cancelled list groups, row and board
  card fields, single version footer without sync, detail top bar, four stage
  cards, next-action card, switching Overview/Reviews/Activity/Files tabs,
  two-column properties, per-lane tag filter detail and visible filtered lanes,
  humanized review labels, lane-scoped previous/next order, loop chip loading
  and disabled states during ticks/restarts, square 40 px compact desktop icon
  controls, narrow header icons and omitted diagnostics, loading/empty/error/
  no-match cards, canonical "Fleet loop" copy, and the absence of banned
  aliases. Collaboration tests through the owned view and controller
  ports render default, disabled, loading, empty, and error states, show that
  view/lane/group/tab/filter/sort and menu cancel actions make zero bridge calls; Filter count and Clear filters include per-lane tag filters
  or only reuse existing commands/queries, and observe their output. Real-browser
  tests in `gui-presentation-regression.test.tsx` assert the computed
  typography and exact line heights, spacing, 40 px desktop control heights,
  square 40 px compact desktop icon controls and 44 × 44 px mobile touch
  targets, 192 px minimum column height at short panel
  heights, card surface, header/notice/toolbar hierarchy, one-row lane strip,
  detail hierarchy, delivery stage values, default/active/hover/focus states,
  and that every fixture dark-theme CSS color resolves from
  `PANEL_DESIGN_TOKENS`. The fixture also defines the reviewed hover, active,
  and focus-visible CSS colors for computed-style probes; those fixture rules
  prove focusability and reviewed state wiring, not real OpenCode host styling.
  Real host hover, active, and focus styling is not automatically verified. Host
  text nodes map to the closest `@opencode/ui` semantic token; product code
  does not hardcode raw hex fallbacks. Mobile placement applies 44 × 44 px
  targets to every board, detail, and text-dialog button; a dialog opened before
  the mobile panel render keeps 40 px targets. Scope and intentional limits:
  List is the default view with Board switching columns; Done and Cancelled
  start collapsed unless filtered or selected as a lane; lane, view, group,
  risk-filter, and tab state live only in controller memory; All plus seven
  lanes and an inert Archived entry stay in one horizontal strip; detail stages
  project task/delivery data with "—" only without delivery; the next-action
  button opens Task actions; narrow widths at or below 520 px omit load bars,
  size badges, and footer engine/protocol text and use icon actions and "+";
  host dialogs stand in for anchored or context menus; there are no keyboard
  shortcuts, Undo toasts, inline search, tag search input, Run architect
  action, external change request link, Archived list or count, sync time, or
  add-task form; wide actions stay text for accessible names; container nodes
  have no surface fill prop so cards use border, radius, and padding. The GUI view uses the canonical
  "Fleet loop" name. Installed-panel real-host
  checks cover shipped Desktop labels, selecting Board before scrolling, task
  dialog, popup, narrow popup, focus, and scroll behavior; container fill,
  status-warn color, and touch-target rendering on real host nodes are not
  directly measured there and are covered by fixture/token tests.

### Design inputs and reviewed constraints

Design inputs are local and untracked: a reviewed HTML/CSS mockup or reference
screenshot supplies the authoritative layout, hierarchy, density, and
interaction review material, but mockups and reference screenshots are never
committed to the repository. Keep them outside version control as board/task
attachments or in ignored artifact output/local workspace. They are design
inputs, not acceptance evidence; they are not runtime code, build inputs, or
acceptance requirements, and no runtime file imports or executes them. Use
synthetic or scrubbed content only; never include real user data, credentials,
or secrets. Reference screenshots from other sources are design inputs under
the same boundary and must be labelled as design inputs, not acceptance
evidence. Future mockups and reference screenshots from any source are design
inputs under the same boundary, archived as board/task attachments or ignored
artifact output, never committed to the product repository.

`docs/design/` tracks authored Markdown design contracts and policy only.
Maintained test fixtures are intentional tracked inputs: reviewed baseline
snapshots and their manifest under `plugin/test/e2e/visual/baselines/`, seeded
visual fixtures under `plugin/test/e2e/visual/fixtures/`, end-to-end host
fixtures under `plugin/test/e2e/fixtures/`, and golden/spec fixtures.
Screenshots, review captures, VM or launch evidence, spike probes and reports,
and other testing or verification artifacts are never tracked; they belong in
ignored artifact directories or local workspace. `.gitignore` and
`tests/OcFleet.Tests/RepositoryArtifactGuardrailTests.cs` enforce the boundary.

The reviewed token, grid, type, color, target, and state constraints live in
`docs/design/README.md` and in each UI task's `UI DESIGN:` brief.
`docs/UI-DESIGN-EVIDENCE.md` maps all seven UI design principle groups, recorded
constraints, contrast results, surviving checks, and the sole approved TUI
cell/full-row target exception to reviewed evidence. Design changes update the reviewed constraints
and evidence before implementation code or visual baselines change. Keep
design inputs separate from observable real-host visual evidence captured from
the shipped host path through the guarded VM runner.

The active Fleet board GUI implementation, its structural/interaction tests,
and its GUI visual baselines follow the reviewed constraints, approved
exceptions, and `docs/UI-DESIGN-EVIDENCE.md`. Update affected real-host
interaction, structural, and visual baseline tests through the reviewed update
workflow below; never silently normalize a regression or copy reference mockup
values into the reviewed contract.

### Red-first and selected-VM Desktop verification

Earlier UI changes were developed red-first. Before that view update, the
selected VM command `bash scripts/oc-fleet-vm.sh run --guest-root
/var/tmp/oc-fleet-ui --suite e2e` failed in
`gui-presentation-regression.test.tsx`:

- `applies the mockup type scale, spacing, card surface, and toolbar hierarchy
  in the rendered panel` failed with expected `{ size: "14px", weight: "600" }`
  and received `{ size: "18px", weight: "600" }`.
- `applies the mockup detail title, metadata, and section hierarchy in the task
  dialog` failed with expected size `17px` and received `16px`.
- Local state/contract tests failed on the old 18/600 header, old risk color
  fallbacks, missing design-token export, and old view spacing before the
  implementation; the same suites passed after the mockup view and token
  changes.

The reviewed board token adoption was also developed red-first: contract and
state tests were updated to reviewed spacing, type, weights, radii, targets,
OKLCH roles, semantic risk variables with no raw fallback, lane strip, footer,
and detail stages/tabs before implementation, failed against the old view and
model, and passed after the single board-model token source, model projection,
view, and fixture token mapping landed. The selected VM `--suite e2e` and
`--suite visual` runs passed, and GUI baselines were regenerated only through
the reviewed update workflow with the note recorded in `review.json`.

The same selected VM command runs the installed-panel suite for the actual
OpenCode Desktop 2.6.1 renderer:

```sh
bash scripts/oc-fleet-vm.sh run --guest-root /var/tmp/oc-fleet-ui --suite installed-panel
```

That harness installs the built plugin into a fresh profile, verifies the
installed package, opens the board in the Desktop Tabs/Sidebar and
popup/narrow-popup layouts, and records scroll, focus, detail-overlay, and
layout observations with screenshots under `artifacts/installed-panel`. The
browser fixture tests remain a supplement for computed typography, token, and
spacing assertions; installed Desktop captures and focus observations are the
real-renderer evidence for the current supported layouts.

Message-only variants are covered by the real Desktop interaction suite rather
than dedicated screenshot baselines. The long deadline text uses the same
error-line layout as `gui-side-error`, with its exact wording and Retry control
asserted on the rendered panel, and the missing-board empty state has its own
`gui-side-missing` baseline. A baseline per message length would repeat the same
layout coverage without a new layout risk.

Geometry thresholds are deterministic and platform tolerant:

- GUI layout uses `LAYOUT_TOLERANCE_PX = 1` CSS pixel for viewport, panel, and
  column widths; scenario name, column ids and order, card order within each
  column, and sorted rendered element keys must match exactly. Font-dependent
  heights and text widths are not compared. The fixture maps layout props to CSS
  flex/overflow rules, so widths follow those rules rather than font metrics.
- Card design-token assertions are exact with no tolerance; any changed color
  token, font size, border, radius, or padding fails with a field-level diff.
- TUI assertions operate on terminal cells. Panel frames must keep a complete
  header with view and close controls, footer hints and close control, whole
  37-cell lanes on a 38-cell stride with lane header sort/count padding, flat
  card rows with status glyphs, and exactly one selected-card `▌` gutter when
  cards are expected. Card content may not enter lane padding or the gap between
  lanes, and edge lanes clipped by horizontal scrolling must preserve the
  whole-lane grid. Popup frames must keep their bordered box, complete side and
  bottom borders, and all content inside the popup. The open sort dialog and
  host dialogs are intentional overlays, so their checks verify row bounds
  without treating occlusion as a defect. Host theme role and AA contrast
  fallback checks are exact state-level assertions over normal and selected
  surfaces, including dark and light palettes.

## Reviewed baselines and run artifacts

Under `plugin/test/e2e/visual/baselines/`:

- `gui/<scenario>.json`: reviewed GUI layout fingerprint (widths within 1px; ids,
  order, and element keys exact).
- `gui/design-tokens.json`: exact computed token snapshot for the token-variant
  board (all four sizes and four risk tones).
- `tui/<scenario>.txt`: normalized terminal frame compared line by line.
- `review.json`: manifest with version, `reviewed: true`, the review note, and a
  sorted path plus SHA-256 entry for every other baseline file. Normal runs
  recompute digests and fail on a missing, changed, or unexpected file or a
  malformed manifest; update runs rewrite it with the supplied note.

The baselines directory contains only those reviewed JSON and TXT snapshots and
the manifest; screenshots and review captures are run artifacts and are never
tracked. Every baseline-checked scenario writes fresh screenshots, geometry
reports, and normalized frames to the gitignored
`plugin/test/e2e/visual/artifacts/` before assertions run, so a failing capture
can be inspected without touching tracked files. GUI captures are full-resolution
PNGs from the packaged GUI in real Chromium via the isolated fixture host
(browser-fixture renders, not Desktop captures) under
`plugin/test/e2e/visual/artifacts/screenshots/gui/`; TUI captures are monochrome
SVGs under `plugin/test/e2e/visual/artifacts/screenshots/tui/`.

Reviewers (human or agent) inspect those GUI PNGs for hierarchy, spacing,
alignment, contrast, wrapping, clipping, overflow, overlap, and affordance
clarity, and the TUI SVGs for hierarchy, spacing, clipping, overflow, overlap,
wrapping, and footer/selection geometry. TUI frames carry no ANSI color, so
contrast and semantic role review uses the host-token state tests rather than the
SVGs. Before and after TUI captures from the selected VM in every affected
layout (150x45 panel, 80x50 narrow panel, 150x45 popup, and overlays) are
attached as review evidence, and the monochrome limit is recorded with the
review note. Mobile-placement attribute and
rectangle assertions run before that scenario writes artifacts; seeded regression
captures are asserted directly and not persisted.

## Seeded regression fixtures

The gate is proven against seeded failure modes through the real rendered plugin:

- `?layout=broken`: non-scrollable column row (`overflow: visible`), 400px columns
  exceeding the panel, overflowing card titles; asserts `horizontal-overflow` and
  `card-spill`. If real layout constraints are removed, the normal populated
  scenarios fail `column-layout`, `column-wrap`, or `card-spill`.
- `?layout=stacked`: wrapped columns (`overflow: visible`, `flex-wrap: wrap`, 48%
  width); asserts `column-layout` on `fleet-columns` and `column-wrap`.
- `?detail=inline`: detail appended into the board panel instead of the host
  dialog; asserts `task-detail-overlay` on `fleet-detail` (message: task detail
  must render inside the host task dialog overlay).
- `?design=drift`: removes badge borders, radius, and padding, uses 11px metadata
  and one neutral color for every risk level; the token diff must report the size badge
  border width and style, the size text font size, and the risky, standard,
  trivial, and unclassified risk colors.
- `plugin/test/e2e/visual/fixtures/broken-tui-panel.txt` and
  `broken-tui-popup.txt`: seeded broken frames; `analyzeTuiLayout` must report
  `header-defect`, `clipped-column`, `card-spill`, `footer-defect`, and
  `selection-defect` for the flat panel fixture, and `border-overlap` and
  `popup-overflow` for the popup fixture. Seeded `frame-overflow` and
  `horizontal-overflow` cases cover overflow, and the analyzer contract tests
  cover every header, footer, selection, spill, and popup branch.

## Running the gate and updating baselines

Run from the repository root through the VM runner:

```sh
bash scripts/oc-fleet-vm.sh run --guest-root /var/tmp/oc-fleet-ui --suite visual
```

The runner executes the gate in the guest with `OC_FLEET_UI_ISOLATION=vm` and the
root-owned run channel; the same tests also run under `--suite e2e`,
`--suite coverage`, `--suite all`, and the local plugin `npm run test:coverage`
inside that guest. Hosted CI runs only the headless suites. GUI scenarios need a
Chrome or Chromium executable (or `OPENCODE_GUI_BROWSER`/`CHROME_PATH`) in the
guest; TUI scenarios need macOS or Linux via `supportsRealTerminalHost` and skip
elsewhere while analyzer unit/contract tests still run.

For an intentional layout, design, or visual change, update the baselines with an
explicit review note that explains the design change, for example:

```sh
bash scripts/oc-fleet-vm.sh run \
  --guest-root /var/tmp/oc-fleet-ui \
  --update-baselines \
  --review-note "Reviewed Fleet board OKLCH roles, quantized type/spacing/radii, targets, lane strip, footer, and detail stages with refreshed layout baselines"
```

The runner executes `plugin/test/e2e/run-visual-regression.mjs --update` with the
`--review-note` inside the guest and copies the baselines back only when the whole
run succeeds. The script accepts only `--update` and `--review-note <text>`,
requires a note of at least 12 trimmed characters when updating, rejects unknown
arguments with a nonzero exit, and sets `VISUAL_UPDATE=1` plus the trimmed
`VISUAL_REVIEW_NOTE`. Update mode rewrites GUI fingerprints, token snapshots, TUI
snapshots, and the final `plugin/test/e2e/visual/baselines/review.json` manifest;
fresh PNG/SVG review captures are written only under the ignored
`plugin/test/e2e/visual/artifacts/` tree and are not tracked. If any layout
assertion or test fails the command exits nonzero: fix the regression first and
never commit baselines from a failing run.

Inside a kept guest, direct invocation in a POSIX shell must provide both
variables:

```sh
VISUAL_UPDATE=1 VISUAL_REVIEW_NOTE="Reviewed refreshed screenshots and tokens" npx vitest run test/e2e/visual-regression.test.tsx
```

The test module requires a valid `VISUAL_REVIEW_NOTE` whenever `VISUAL_UPDATE=1`
and fails rather than overwrite baselines without one. A normal run deletes both
variables so stale shell values cannot overwrite baselines, and its manifest test
fails if any baseline file changed, was removed, or was added without a matching
reviewed `review.json`.

Update mode is only for reviewed intentional changes. Before committing, inspect
the refreshed PNG and SVG screenshots in the ignored artifacts directory and
`git diff -- plugin/test/e2e/visual/baselines` for hierarchy, spacing, alignment,
contrast, wrapping, clipping, overflow, overlap, affordance clarity, layout
fingerprints, token values, and the `review.json` note and hash changes. Commit
the layout change, reviewed JSON/TXT baselines, and manifest together; never
commit review screenshots or artifacts. Never update baselines to hide a layout
violation: fix the layout first. After committing, run
`bash scripts/oc-fleet-vm.sh run --suite visual` without the update trigger and
confirm it passes without modifying tracked files.
