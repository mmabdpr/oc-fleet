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
  properties including `textAlign`, button variant/pressed/loading) to CSS and
  supports deterministic states through query parameters:
  `mode=side|popup|no-shell-tab|no-session|error`, `width=<px>` (default 623); removed or unknown modes fail closed instead of falling back to a default layout,
  `placement=mobile`, `state=loading|error`, the opt-in loop scenarios
  `loop=orchestrator-open|orchestrator-return`, and the seeded regressions
  `layout=broken|stacked`, `detail=inline`, `design=legacy`. Short-window
  fixture sizing is declarative CSS in `fixtures/plugin-host.html`: a
  `@media (max-height: 330px)` rule matching the test's short viewport gives
  the shell a definite viewport-bounded height so the sidebar and board dialog
  flex into the space below the command bar; taller windows keep their existing
  sizing. The loop parameters
  return a running loop session with an orchestrator parent so the GUI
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
- Long-list toolbar: a populated fixture with 18 long-title Done tasks is checked
  at 360px, 500px, and 623px. The analyzer reports no layout violations, the
  `Restart loop` control stays inside the toolbar row (wrapping at 360px and
  500px, single row at 623px), columns remain in one horizontal row, all 18
  Done cards render, and the panel and Done card list keep their vertical scroll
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
  session. The 150x45 TUI help test checks both lines of the closing mouse hint, which previously fell off-screen.
- Settings view: the fleet command menu opens Settings in the side, popup, and
  narrow-popup layouts for the GUI (`gui-settings-side`, `gui-settings-popup`,
  `gui-settings-popup-narrow`) and the panel, popup, and narrow-popup views for
  the terminal board (`tui-settings-panel`, `tui-settings-popup`,
  `tui-settings-popup-narrow`, and the VM text/SVG artifacts
  `tui-settings-popup-narrow-effort` and `tui-settings-popup-narrow-model`). The
  captured menus show the per-role effective models and effort levels, the
  compact `· override` marker, the `Model differs` recovery option, and the full
  conflict explanation in the title; the narrow-popup picker captures show the
  effort choices with no Default entry and the model choices. Settings menus are
  captured in every listed layout. Effort and model pickers are captured only in
  the terminal narrow popup (tui-settings-popup-narrow-effort,
  tui-settings-popup-narrow-model); these two VM text/SVG captures have no
  baseline.
  Workflow tests run one-Act scenarios for effective values, model and effort
  dropdowns without a Default entry, invalid-selection rejection with unchanged
  fixture state, saving a model and an effort, recovery success and forced
  failure, and restart success and forced failure in the GUI side, popup, and
  narrow-popup layouts and the terminal panel and popup views; the narrow-popup
  terminal case covers opening Settings and the effective role values. The
  fixture offers forced failure options so recovery and restart error messages
  and `next_step` guidance are exercised without a live engine.
  Before/after evidence was captured in the selected VM for the GUI side, popup,
  and narrow-popup layouts and the terminal panel, popup, and narrow-popup
  views: the before captures show the pre-feature base without the Settings
  view, and the after captures show the Settings menus in those layouts and the
  effort and model pickers in the terminal narrow popup, with no layout
  violations. Workflow artifacts also capture the invalid-save error, unreadable
  override file, recovery and restart confirmations, and failed recovery and
  restart states in each GUI layout.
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
- **Task detail opens on its description, with one header row.** When the dialog
  opens, the description is visible without scrolling, and the title, Back,
  Refresh, and Close share one row even when the title wraps.
  `desktop-workflow.test.tsx` asserts both in the sidebar and popup layouts
  against a task with a long acceptance list and checkpoint log, and separately
  wheel-scrolls the dialog to its last attachment. The 360px narrow popup task
  detail and glossary scenarios are covered by `visual-regression.test.tsx`.
  Earlier checks read field text and confirmed the overlay existed, but not
  where anything sat, so they passed while the description opened below the
  visible dialog area and the header actions wrapped away from the title.
- **Risk and size badges use reviewed semantic tokens.** The semantic host
  risk-tone mapping resolves standard risk to `status-info`
  (`rgb(77, 163, 255)`), risky to `status-danger` (`rgb(248, 113, 113)`),
  trivial to `status-success` (`rgb(152, 195, 121)`), and unclassified to
  `text-weak` (`rgb(154, 160, 166)`); the `gui-tokens` baseline records these
  resolved host colors. Browser-rendered badges keep CSS variable fallbacks from
  the mockup dark palette (`var(--text-link, #829ff2)`,
  `var(--text-danger, #e4716c)`, `var(--text-success, #69b582)`,
  `var(--text-weak, #737373)`) for hosts without those variables. Risk badges
  render a visible border; badge text stays 10px in bordered, rounded, padded
  rows, while the rest of the card metadata is 12px, with size text in the weak
  text token and priority text in the base text token. State-based view tests
  assert the semantic host risk roles and the CSS token fallbacks.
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
- **The mockup visual language is asserted directly.** State-based tests check
  the exported panel design tokens (dark and light palettes, 13/1.45 body,
  14/600 board header, 17/600 detail title, 13/600 column titles, 13/500 card
  titles, 12 metadata, 6/8/10/12/16 spacing, 8px cards, 6px control corners,
  hairline border, and 272/12/16/12 column math). Contract tests check the view
  props for the same scale, title-first cards, one grouped diagnostics row, and
  preserved controls. Real-browser tests in
  `gui-presentation-regression.test.tsx` assert the computed typography, card
  surface, spacing, toolbar hierarchy, and detail hierarchy after opening the
  packaged GUI in the isolated browser fixture.

### Mockup design contract and reconciliation

`docs/design/fleet-panel-mockup.html` is the authoritative visual and layout
reference for the current supported layouts. It stays a documentation-only
reference copied byte-for-byte; its demo scripts, sample data, network calls,
icons, drawer, command palette, list/board toggle, keyboard shortcuts, resize
affordance, 1px four-up lane grid, shadows, and motion are not product runtime
or acceptance requirements. No runtime file imports or executes the mockup.

The product view maps the mockup to the host's supported semantic props:

- **Palette:** dark `#0c0c0c`/`#161616`/`#1d1d1d`, `#ececec`/`#a3a3a3`/`#737373`,
  `#d6a04c`/`#829ff2`/`#e4716c`/`#69b582`; light `#e9e9e9`/`#fcfcfc`/`#f3f3f3`,
  `#191919`/`#575757`/`#808080`, `#9a6a12`/`#3b5fc4`/`#b8433f`/`#2f7d4a`. Host
  text keeps semantic tokens (`text-base`, `text-weak`, `status-info`,
  `status-success`, `status-danger`) so it follows the active host theme; the
  exact palette values are exported as the design-token contract and used as the
  CSS variable fallbacks.
- **Typography and spacing:** 13px/1.45 body, 14px/600 board header, 17px/600
  detail and missing-state titles, 13px/600 column/rule/glossary titles,
  13px/500 card titles, 12px metadata and section headings (12px/500), 6-12px
  content spacing rhythm (with 16px panel padding and 12px compact padding), a
  compact 3px gap in the dense eight-control toolbar so it keeps one row at the
  623px side width, hairline card borders, 8px card corners, and 6px chip/control
  corners. Host buttons, inputs, selects, popovers, focus traversal, and
  destructive confirmations remain host-owned.
- **Layout:** whole columns use the existing 272px minimum, 12px gap, and
  16px/12px panel padding formula; columns stay in one horizontal row with each
  card list scrolling vertically, pinned lane headers, and a visible sideways
  cue outside the scroller. Task detail remains a host modal with a pinned
  header and one scrolling body; rules and glossary reuse the same panel
  structure.
- **Reconciled differences from earlier directions:** the earlier synthesized
  direction and OpenPencil sheet established whole-lane fit, one primary Run tick
  action, title-first cards, semantic status tones, and simplified dialogs. The
  mockup's compact 14/17/13/12 type scale, dark/light palette, hairline cards,
  and tighter spacing replace the earlier 18/16/13/12 scale. The mockup header
  copy `oc-fleet` and proposed collapsed navigation are not adopted because the
  installed Desktop harness and existing product copy expect the shipped
  `Fleet board` title and all existing controls; no legacy layout support is
  retained.

The earlier gates missed wrapped columns, inline detail, and restyled badges
because baselines recorded no row positions, no overlay ancestry, and no computed
styles, and `--update` accepted any change silently; the analyzers, token probes,
and review manifest above close each gap. The TUI reference is reconciled against
the mockup and OpenPencil direction: the panel adopts the flat borderless lane and
card hierarchy, bold titles, muted metadata, whole-lane sizing, selection gutter,
status glyphs, wrapped titles, footer hints, and host-token AA fallback while
keeping the current single horizontally scrollable lane row, `v` popup/panel
toggle, full-panel detail with `[ ← back ]` and `[ actions ]`, host prompts and
selects, and `/fleet` commands. The mockup's alternate list/split views, tabs,
boxed filters, creation forms, command palette, and quiet-gray `#6e6e6e` text are
not adopted; the latter falls back to an AA-valid muted token. Popup remains a
bordered surface, marks and task identifiers stay synthetic, and the terminal
baselines are monochrome cell captures rather than OpenPencil renders, so color
and contrast are covered by the state-level role and contrast tests. The 330px short-window regression had
two causes. A 330px `--window-size` window produced only a 243px CSS viewport,
leaving a zero-height board row with 2025px of content. Setting a true 330 CSS
pixel viewport through CDP alone produced a 71-79px row that still overflowed
vertically and missed the wheel, because the fixture shell only set a
`max-height` while the panel and board dialog stayed auto-height, leaving the
shipped board, row, and columns without a definite containing height. The
opt-in CDP viewport and the fixture's declarative `@media (max-height: 330px)`
height chain close both test-fixture gaps without changing shipped layout
props, default visual fixtures, or wheel dispatch. The opt-in CDP viewport
branch in `harness/chrome-host.ts` has 100% harness coverage, and the four
short-window regressions cover the row and wheel behavior in the side and
popup layouts. The browser fixture suite loads the actual packaged GUI modules
in real Chromium and screenshots remain browser-fixture renders; installed
Desktop renderer verification runs only inside the selected VM through the
installed-panel harness described in
[Installed-panel operator verification](testing-tui-harness.md#installed-panel-operator-verification).

### Red-first and selected-VM Desktop verification

Mockup design changes are developed red-first. Before the view update, the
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

## Reviewed baselines and screenshots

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
- `screenshots/gui/<scenario>.png`: full-resolution PNG from the packaged GUI in
  real Chromium via the isolated fixture host (browser-fixture renders, not
  Desktop captures).
- `screenshots/tui/<scenario>.svg`: monochrome SVG of the captured frame.

Reviewers (human or agent) inspect the GUI PNGs for hierarchy, spacing,
alignment, contrast, wrapping, clipping, overflow, overlap, and affordance
clarity, and the TUI SVGs for hierarchy, spacing, clipping, overflow, overlap,
wrapping, and footer/selection geometry. TUI frames carry no ANSI color, so
contrast and semantic role review uses the host-token state tests rather than the
SVGs. Before and after TUI captures from the selected VM in every affected
layout (150x45 panel, 80x50 narrow panel, 150x45 popup, and overlays) are
attached as review evidence, and the monochrome limit is recorded with the
review note. Every baseline-checked scenario writes fresh screenshots, geometry
reports, and normalized frames to the gitignored
`plugin/test/e2e/visual/artifacts/` before assertions run, so a failing capture
can be inspected without touching tracked files. Mobile-placement attribute and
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
- `?design=legacy`: removes badge borders, radius, and padding, uses 11px metadata
  and the legacy plain risk palette; the token diff must report the size badge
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
  --review-note "Flat borderless TUI with gutter/glyph cards and AA host tokens; SVGs are monochrome so contrast is state-tested"
```

The runner executes `plugin/test/e2e/run-visual-regression.mjs --update` with the
`--review-note` inside the guest and copies the baselines back only when the whole
run succeeds. The script accepts only `--update` and `--review-note <text>`,
requires a note of at least 12 trimmed characters when updating, rejects unknown
arguments with a nonzero exit, and sets `VISUAL_UPDATE=1` plus the trimmed
`VISUAL_REVIEW_NOTE`. Update mode rewrites GUI fingerprints, token snapshots, TUI
snapshots, and PNG/SVG artifacts; the final manifest test writes
`plugin/test/e2e/visual/baselines/review.json`. If any layout assertion or test
fails the command exits nonzero: fix the regression first and never commit
baselines from a failing run.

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
the refreshed PNG and SVG screenshots and
`git diff -- plugin/test/e2e/visual/baselines` for hierarchy, spacing, alignment,
contrast, wrapping, clipping, overflow, overlap, affordance clarity, layout
fingerprints, token values, and the `review.json` note and hash changes. Commit
the layout change, reviewed baselines, and manifest together. Never update
baselines to hide a layout violation: fix the layout first. After committing, run
`bash scripts/oc-fleet-vm.sh run --suite visual` without the update trigger and
confirm it passes without modifying tracked files.
