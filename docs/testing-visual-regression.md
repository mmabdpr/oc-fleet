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
  and checks row bounds, lane and card borders and padding, lane header
  integrity, popup border/footer overlap, and content outside the popup.
  `normalizeTuiFrame` makes frames diffable; `renderTerminalFrameSvg` renders a
  frame as a standalone monochrome SVG with an explicit dark background and fixed
  monospace cells (`Menlo, 'DejaVu Sans Mono', monospace`), placing each code
  point with an explicit `x` position (`padding + index * 8.4`, one decimal) so
  box borders stay aligned; empty lines keep only the left padding position. PNG
  conversions use the same Chromium rasterizer for before/after captures
  (frames carry no ANSI color, so color and contrast review uses the GUI PNGs).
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
  `mode=side|popup|inbox|no-session|error`, `width=<px>` (default 623),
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
  (`populated|empty|loading|error|blocked|tag-overflow`), the optional
  `TUI_HOST_ACTION` (`glossary` waits for the `oc-fleet.open` keymap command and
  runs `/fleet glossary` through the real keymap dispatch; `inbox` switches the
  board to the popup presentation and navigates the host to the home route,
  modeling the Inbox layout; `phase` seeds the mutable workflow fixture with the
  test-first phase board when `TUI_HOST_STATE_PATH` is set), the opt-in
  `TUI_HOST_SCENARIO` (`orchestrator-open|orchestrator-return`), and
  `TUI_HOST_STATE_PATH` to opt into the isolated mutable workflow port.
- `harness/board-data.ts` owns the fixture data: populated, empty, blocked (with a
  reason), a token-variant board covering `XS`/`S`/`M`/`L` sizes and
  trivial/standard/risky/unclassified risks, tagged and tag-overflow boards, and a
  test-first phase board with `red`, `green`, `skipped`, and `none` tasks plus a
  blocked task that has a phase, a reason, and a change-request number. Glossary
  rows include active terms, aliases, a long definition and alias list, and one
  archived term that the view filters out. The mutable workflow port seeds the
  populated board by default and the phase board when `TUI_HOST_ACTION=phase`.
  Fixtures never touch the user's board, layout, or `drafts.sqlite`.

## Covered scenarios

- GUI: side panel (~623px) populated, empty, loading, error, blocked, and open
  sort dialog; narrow 360px side panel, 500px mobile placement, wide popup dialog
  (~623px), and narrow Inbox popup (~360px, no session tab), each populated.
  Mobile asserts `mobile` placement at 500px and columns in one fixed-width row:
  230px each, same vertical position, left to right, `overflowX: auto` with
  `scrollWidth > clientWidth`, no wrap.
- Long-list toolbar: a populated fixture with 18 long-title Done tasks is checked
  at 360px, 500px, and 623px. The analyzer reports no layout violations, the
  `Restart loop` control stays inside the toolbar row (wrapping at 360px and
  500px, single row at 623px), columns remain in one horizontal row, all 18
  Done cards render, and the panel and Done card list keep their vertical scroll
  configuration.
- Task detail: `gui-side-task-detail` (overlay `host-dialog-task` with the board
  mounted: `fleet-columns` and `host-dialog-task-frame` present) and
  `gui-inbox-task-detail` (board dialog and `fleet-columns` absent,
  `host-dialog-task` present), both with full-size screenshots and baselines.
- `gui-tokens`: side panel against the token-variant board, comparing the layout
  baseline and the exact design-token baseline.
- Glossary: `gui-glossary-side`, `gui-glossary-popup`, and `gui-glossary-inbox`
  open **Fleet actions → Open glossary** in the sidebar, popup, and 360px Inbox
  layouts. They assert the glossary panel replaces the board region, active terms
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
  orchestrator open and return actions, the TUI help dialog, the 150x45 popup,
  and the Inbox home-route popup; the narrow 80x50 panel is also covered.
  Populated frames include the `[ restart loop ]` toolbar control, and the
  `/fleet restart-loop` footer hint appears in the popup, Inbox, narrow, loading,
  and error frames. A real-terminal interaction case clicks `[ restart loop ]`
  and asserts both the rendered running-loop state and the persisted fresh loop
  session.
- Test-first phase: GUI scenarios cover Side tabs, Top tabs, narrow 360px side
  panel, 623px popup, and narrow Inbox without a shell tab. The fixture host maps
  Side and Top tabs to the same host state (a routed session with an open tab
  that uses the side region, `mode=side`). The active GUI forces its popup
  fallback when the region is narrow or the host has no shell tab, which the
  Inbox fixture models. Each display scenario opens the board from the command
  palette, asserts literal `TDD red`, `TDD green`, and `TDD skipped` labels while
  omitting `TDD none`, keeps the blocked reason and change-request number on the
  crowded card, checks the single horizontally scrolling column row, the
  weak-text token color, and clean geometry. Separate one-Act scenarios cover the
  card detail: one opens a card and confirms the modal overlay is clean and the
  RPC journal contains only the expected `show` read call; another starts from an
  open detail, dismisses it, and confirms the phase is still visible with no RPC
  call. The journal records attempted calls before fixture dispatch, so an
  archive `export` or any write command fails the scenario. Separate one-Act PTY
  scenarios cover the 150x45 panel, narrow 80x50 panel, popup opened with `v`,
  and card detail opening and dismissal for both the 150x45 panel and the popup;
  detail-open scenarios confirm the card detail, and dismissal scenarios confirm
  the phase remains visible with clean geometry. These scenarios write review PNG
  and TUI text/SVG artifacts under `plugin/test/e2e/visual/artifacts/` without
  new layout fingerprints.
- Seeded regressions run through the real plugin and are asserted directly
  (see [seeded fixtures](#seeded-regression-fixtures)).

The test-first phase regression came from crowding: pushing the phase flag onto
the two-slot flag line dropped it whenever a blocked or cancelled reason or a
change-request number was present, and long flags could truncate those reserved
values. Cards now reserve the reason and change-request number ahead of optional
flags, move the phase onto its own row when crowded, and count that row in
`taskCardHeight` so selection scrolling stays correct at the 28-cell card
interior. State-based unit tests assert the 28-cell fit and scroll height,
contract tests project literal engine `list` JSON through both GUI and TUI card
models, and the VM scenarios above prove the rendered layouts and interactions.

## Structural design contracts

Real-host tests assert these contracts directly, alongside screenshot
review; `gui-presentation-regression.test.tsx` holds the true-browser checks and
`visual-harness.test.tsx` the analyzer and baseline tests:

- **Board columns stay in one horizontally scrollable row.** The analyzer rejects
  a column row that is not a horizontal `auto`/`scroll` scroller (`column-layout`),
  a wrapped row or columns at different vertical positions (`column-wrap`), and
  columns out of left-to-right order (`column-layout`). Browser tests assert 230px
  fixed-width columns, one row, increasing positions, `overflowX: auto`, no wrap,
  `flexWrap: nowrap`, and `scrollWidth > clientWidth`, probing all seven columns.
- **Each column scrolls its own cards vertically.** The row is bounded to the
  viewport and scrolls horizontally only (`overflow-y` not `auto`/`scroll`); every
  column has a fixed header (`fleet-column-header-<id>`) and a card list
  (`fleet-column-cards-<id>`) that owns the vertical scroll. The analyzer rejects
  a vertically scrolling row and a card list that is missing or not an
  `auto`/`scroll` vertical scroller (`column-layout`). The presentation suite
  launches a short host with an opt-in CDP CSS viewport of 1280x330 and opens the
  fixture in side, popup, and Inbox layouts; the fixture's
  `@media (max-height: 330px)` CSS supplies the definite height chain at that
  height. It asserts the 330px
  viewport, a positive-height row that contains its content at zero vertical
  offset, all seven columns on one horizontal line, and a positive-height,
  overflowing Done list. It then scrolls Done into view, sends a real CDP
  `mouseWheel` over its card list, and asserts only that list's `scrollTop`
  changes, the row stays at `scrollTop` 0, and headers keep position.
- **Task detail is a host-owned modal overlay,** never inline at the page bottom:
  `host-dialog-task` and `host-dialog-task-frame` exist (board mounted in the side
  layout; board dialog and columns absent in the Inbox scenario). Host dismissal
  tests verify `onDismiss` clears the detail state, removes the overlay, and
  restores the board popup in the narrow layout.
- **Task detail opens on its description, with one header row.** When the dialog
  opens, the description is visible without scrolling, and the title, Back,
  Refresh, and Close share one row even when the title wraps.
  `desktop-workflow.test.tsx` asserts both in the sidebar, popup, and Inbox
  layouts against a task with a long acceptance list and checkpoint log, and
  separately wheel-scrolls the dialog to its last attachment. Earlier checks read
  field text and confirmed the overlay existed, but not where anything sat, so
  they passed while the description opened below the visible dialog area and the
  header actions wrapped away from the title.
- **Risk and size badges use reviewed semantic tokens.** The semantic host
  risk-tone mapping resolves standard risk to `status-info`
  (`rgb(77, 163, 255)`), risky to `status-danger` (`rgb(248, 113, 113)`),
  trivial to `status-success` (`rgb(152, 195, 121)`), and unclassified to
  `text-weak` (`rgb(154, 160, 166)`); the `gui-tokens` baseline records these
  resolved host colors. Browser-rendered badges keep CSS variable fallbacks
  (`var(--text-link, #4da3ff)`, `var(--text-danger, #e06c75)`,
  `var(--text-success, #98c379)`, `var(--text-weak, #888)`) for hosts without
  those variables. Risk badges render a visible border; metadata is 10px, with
  bordered, rounded, padded badge rows, size text in the weak text token, and
  priority text in the base text token. State-based view tests assert the
  semantic host risk roles and the CSS token fallbacks.

The earlier gates missed wrapped columns, inline detail, and restyled badges
because baselines recorded no row positions, no overlay ancestry, and no computed
styles, and `--update` accepted any change silently; the analyzers, token probes,
and review manifest above close each gap. The 330px short-window regression had
two causes. A 330px `--window-size` window produced only a 243px CSS viewport,
leaving a zero-height board row with 2025px of content. Setting a true 330 CSS
pixel viewport through CDP alone produced a 71-79px row that still overflowed
vertically and missed the wheel, because the fixture shell only set a
`max-height` while the panel and board dialog stayed auto-height, leaving the
shipped board, row, and columns without a definite containing height. The
opt-in CDP viewport and the fixture's declarative `@media (max-height: 330px)`
height chain close both test-fixture gaps without changing shipped layout
props, default visual fixtures, or wheel dispatch. The opt-in CDP viewport
branch in `harness/chrome-host.ts` has 100% harness coverage, and the six
real-browser regressions cover the short-window row and wheel behavior in all
three layouts. The remaining coverage gap: the plugin
suite cannot launch the real OpenCode Desktop host. It loads the actual packaged
GUI modules in real Chromium through the isolated fixture host, and screenshots
are browser-fixture renders, not Desktop application captures. The selected
isolated VM does not have an installed OpenCode Desktop, so Inbox scenarios there
are fixture-host renders, not Desktop captures. Two separate operator procedures
cover the installed-plugin boundary, and fixture renders are not a substitute for
either:

- **Guarded-VM installed-panel check.** The VM-only click-through in
  [Installed-panel operator verification](testing-tui-harness.md#installed-panel-operator-verification)
  verifies the installed panel inside the assigned VM: missing-board guidance and
  Check again, cards and columns with vertical and horizontal scrolling, and
  stalled-engine Retry. It runs only through
  [the isolated VM runner](testing-vm-runner.md) and does not verify the
  installed Desktop Inbox layout.
- **Operator-provided installed-Desktop Inbox verification.** Because the
  selected VM has no installed OpenCode Desktop, the approved operator path
  verifies the installed Desktop on a separate machine loading this commit in a
  generic Inbox workspace. The operator must record exact evidence: Desktop
  version, operating system, plugin version and commit SHA, and date;
  confirmation that the workspace is generic and contains no private names;
  separate cards in the red, green, skipped, and none phases, showing the
  `TDD red`, `TDD green`, and `TDD skipped` labels on their respective cards and
  no phase label on the none card; before and after images for the Inbox board
  and for the card detail open and dismiss states; and the result of opening and
  dismissing the card detail, including that the phase labels remain visible
  afterward.
  Until that operator evidence is attached, installed-Desktop Inbox verification
  is pending; guarded-VM fixture captures are not a substitute for it.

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
- TUI assertions operate on terminal cells: complete lane and card boxes keep
  their borders and padding, lane and card widths derive from the captured boxes
  (complete lanes match the first lane's width and header geometry; cards match
  the lane's inner width and stay inside it), and populated/blocked captures must
  contain at least one complete lane and card so an empty analysis cannot pass.
  Lanes clipped at the viewport edge are expected horizontal scrolling. The open
  sort dialog is an intentional modal overlay, so its check verifies row bounds
  without treating occlusion as a defect.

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
clarity, and the TUI SVGs for the same except contrast, since frames carry no ANSI
color. Every baseline-checked scenario writes fresh screenshots, geometry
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
  `clipped-column`, `card-spill`, `border-overlap`, and `popup-overflow`.

## Running the gate and updating baselines

Run from the repository root through the VM runner:

```sh
bash scripts/oc-fleet-vm.sh run --suite visual
```

The runner executes the gate in the guest with `OC_FLEET_UI_ISOLATION=vm` and the
root-owned run channel; the same tests also run under `--suite e2e`,
`--suite coverage`, `--suite all`, and the local plugin `npm run test:coverage`
inside that guest. Hosted CI runs only the headless suites. GUI scenarios need a
Chrome or Chromium executable (or `OPENCODE_GUI_BROWSER`/`CHROME_PATH`) in the
guest; TUI scenarios need macOS or Linux via `supportsRealTerminalHost` and skip
elsewhere while analyzer unit/contract tests still run.

For an intentional layout, design, or visual change, update the baselines with an
explicit review note:

```sh
bash scripts/oc-fleet-vm.sh run \
  --update-baselines \
  --review-note "Reviewed refreshed GUI/TUI screenshots and card badge tokens"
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
