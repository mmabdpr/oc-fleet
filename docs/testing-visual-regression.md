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
  rectangles, scroll/client sizes, `scrollLeft`, computed `overflowX` and
  `flexWrap`, text color, and ancestor keys. `analyzeGuiLayout` checks document
  and container horizontal overflow (board panel, board dialog, select dialog,
  task dialog overlay and frame), viewport overflow, the column contract
  (`column-layout`, `column-wrap`), clipped columns and headers, wrapped column
  header controls (`column-header-wrap`, requiring the title, sort, flip, and
  count to share one row), initial-lane fit (`partial-lane` when a column visible
  at `scrollLeft` 0 crosses the scroller client box, `clipped-lane-content` when
  content inside a visible lane leaves the lane or overflows its box
  horizontally, while fully offscreen lanes remain allowed), card bounds and text
  spill, column/card overlap, overlapping leaf controls/text, and rejects a
  `fleet-detail` element not descended from both `host-dialog-task` and
  `host-dialog-task-frame` (`task-detail-overlay`). `analyzeTuiLayout` parses the captured terminal frame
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
  (`populated|empty|loading|error|blocked`), the optional `TUI_HOST_ACTION`
  (`glossary` waits for the `oc-fleet.open` keymap command and runs
  `/fleet glossary` through the real keymap dispatch), and the opt-in
  `TUI_HOST_SCENARIO` (`orchestrator-open|orchestrator-return`).
- `harness/board-data.ts` owns the fixture data: populated, empty, blocked (with a
  reason), a token-variant board covering `XS`/`S`/`M`/`L` sizes and
  trivial/standard/risky/unclassified risks, and glossary rows with active terms,
  aliases, a long definition and alias list, and one archived term that the view
  filters out. Fixtures never touch the user's board, layout, or `drafts.sqlite`.

## Covered scenarios

- GUI: side panel (~623px) populated, empty, loading, error, blocked, and open
  sort dialog; narrow 360px side panel, 500px mobile placement, wide popup dialog
  (~623px), and narrow Inbox popup (~360px, no session tab), each populated.
  Mobile asserts `mobile` placement at 500px and columns in one horizontally
  scrollable row: 476px each, same vertical position, left to right,
  `overflowX: auto` with `scrollWidth > clientWidth`, no wrap. Known panel widths
  compute whole columns from the available width: 623px shows two 289px columns,
  360px shows one 336px column, and popup/Inbox layouts without a reported width
  use one nonshrinking full-width column (`w: "full"`) with the visible
  `Scroll sideways for more columns` cue outside the horizontal scroller. The
  cue renders whenever columns remain offscreen, including the side, mobile, and
  narrow layouts.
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
  orchestrator open and return actions, and the TUI help dialog; narrow 80x50
  panel and 150x45 popup populated only.
- Seeded regressions run through the real plugin and are asserted directly
  (see [seeded fixtures](#seeded-regression-fixtures)).

## Structural design contracts

Real-host tests assert these contracts directly, alongside screenshot
review; `gui-presentation-regression.test.tsx` holds the true-browser checks and
`visual-harness.test.tsx` the analyzer and baseline tests:

- **Board columns stay in one horizontally scrollable row.** The analyzer rejects
  a column row that is not a horizontal `auto`/`scroll` scroller (`column-layout`),
  a wrapped row or columns at different vertical positions (`column-wrap`), and
  columns out of left-to-right order (`column-layout`). The read model projects
  whole columns for a known panel width: with panel padding 16px (12px compact)
  and column gap 12px, available width `A = width - 2 * pad` fits
  `n = max(1, floor((A + 12) / 284))` columns of
  `floor((A - (n - 1) * 12) / n)` pixels, so 623px shows two 289px columns and
  360px shows one 336px column. Popup and Inbox layouts without a reported width
  use one nonshrinking `w: "full"` column per visible page instead of guessing a
  pixel width, and show the `Scroll sideways for more columns` cue outside the
  horizontal scroller whenever columns remain offscreen. Browser tests assert the
  computed column width, one row, increasing positions, `overflowX: auto`, no
  wrap, `flexWrap: nowrap`, and `scrollWidth > clientWidth`, probing all seven
  columns, and the layout analyzer reports no clipping, overlap, overflow, or
  wrapped column header at supported widths. At `scrollLeft` 0, every column
  visible inside the scroller client box must fit completely (1px tolerance) and
  its visible content must stay inside the lane; fully offscreen lanes are
  allowed. Browser checks measure the scroller client box directly, assert no
  partial initially visible lane, and scroll sideways to prove the final lane is
  reachable.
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
- **The board uses a documented visual system.** Typography is a fixed scale:
  board title 18/600, detail title 16/600, card and column titles 13/600, body 12,
  and metadata/diagnostics 11. Spacing uses 4/8/12/16px rhythm with card padding
  12px, card and row gaps 8px, panel padding 16px (12px compact), and column gap
  12px. Radius is 8px for cards, 6px for sections, and 3px for badges; card badges
  stay 10px text with 2px padding and a `border-weak` outline. Colors are semantic
  tokens only (`text-base`, `text-weak`, `status-danger`, `status-info`,
  `status-success`, `border-weak`) with no raw hex, CSS, shadows, or motion in the
  view adapter. The header carries the title, workspace directory, and counts
  (danger when paused); the toolbar keeps one contrast action (`Run tick`),
  neutral `Add task`/`Pause` controls, and ghost `Refresh`/filter/view/Fleet
  actions; load, tick, and version share one weak 11px diagnostics row; errors,
  filters, and notices remain separate rows. Columns have no border and keep one
  header row; cards put the title first, then a weak ID with size/risk/priority
  badges, tags/flags, and the blocked reason in danger. Empty and loading messages
  are centered weak text. Cards are marked focusable and keep their existing
  press handler; keyboard activation and announced roles are not claimed until
  host verification. Dialogs keep the host modal and pinned header while
  detail/rules/glossary drop nested borders and use section gap 12px with 4-6px
  row gaps. Status tones map in progress to `status-info`, done to
  `status-success`, blocked to `status-danger`, cancelled to `text-weak`, and all
  other statuses to `text-base`.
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

## Design direction and proposal provenance

The visual direction was synthesized from separately authored inputs, recorded
here separately from the synthesis:

- **Secondary design architect proposal ("Quiet frame, clear tasks").**
  Proposed a fixed type scale (18/600 board title, 16/600 detail title,
  13/600 card and column titles, 12 body, 11 metadata), a 4/8/12/16 spacing
  rhythm, one border level (bordered cards, no column or page panel borders),
  one contrast primary action (`Run tick`), small grouped diagnostics, semantic
  status tokens that follow host dark and light themes, title-first cards,
  simplified host-modal dialogs without nested borders, whole columns sized from
  a known panel width, and focusable cards with keyboard activation left
  unclaimed until real-host verification.
- **Round-2 architect decision.** Contributed responsive whole-lane sizing from
  the usable scroller width, a single nonshrinking `w: "full"` column per
  visible page when no width is reported (popup and Inbox), the visible
  `Scroll sideways for more columns` cue outside the horizontal scroller,
  initial-lane fit analysis at `scrollLeft` 0, installed Desktop verification of
  reported width, focus, keyboard activation, and dark/light rendering, and the
  proposal-provenance gate.

**Synthesis.** The chosen direction keeps the secondary proposal's title-first
cards, consolidated diagnostics, semantic tokens, spacing/type scale, and
simplified dialogs, and adopts the round-2 decision's whole-lane responsive
sizing, full-width fallback column, visible sideways cue, and analyzer checks.

**Provenance gap.** The original scope called for two independent design
proposals from the primary and secondary design architects before synthesis.
The primary design architect produced no proposal because that role was
unavailable during the design window; a fallback design architect was launched
but recorded no proposal before synthesis, and no acceptance amendment was
recorded for that substitution. The synthesis therefore rests on the secondary
proposal plus the round-2 architect decision, which are distinct and
independently authored, and no proposal is retroactively attributed to the
primary or fallback role. If two independent proposals are required for
sign-off, this remains an open scope gap to resolve with an explicit acceptance
amendment and an independently authored proposal.

The earlier gates missed wrapped columns, inline detail, and restyled badges
because baselines recorded no row positions, no overlay ancestry, and no computed
styles, and `--update` accepted any change silently; the analyzers, token probes,
and review manifest above close each gap. For the visual redesign, the model,
contract, and regression tests assert whole-column geometry at known widths,
full-width fallback columns, the visible sideways cue, semantic status tones, one
primary toolbar action, title-first focusable cards, and one diagnostics group.
The real-GUI checks fail against the pre-redesign packaged entry and the round-1
submitted entry and pass after the round-2 fix in the selected VM:

- `bash scripts/oc-fleet-vm.sh run --suite e2e` against the pre-redesign
  packaged GUI entry exited 1: `keeps every board column side by side in a
  horizontally scrollable row` expected 289px columns and received 230px;
  `does not scroll the board row vertically in the side layout` expected 289px
  and received 230px; the popup and Inbox layout cases expected column width to
  match the 607px scroller client box and received 230px (difference 377px
  against a 1px tolerance).
- The same command against the round-1 submitted entry exited 1: the side layout
  found no scroll cue (`expected null not to be null`); the popup and Inbox
  layout cases expected 599px columns and received 272px (difference 327px
  against a 1px tolerance); the analyzer reported `partial-lane` for the popup
  Doing column spanning 588..860px outside scroller client box 20..619px and the
  Inbox Ready column spanning 304..576px outside 20..356px.
- Against the fix, `bash scripts/oc-fleet-vm.sh run --suite e2e` exited 0 with
  698 tests passing, `bash scripts/oc-fleet-vm.sh run --suite visual` exited 0
  with 148 tests passing, and `bash scripts/oc-fleet-vm.sh run --suite all`
  exited 0 with 698 end-to-end tests and 1131 coverage tests passing at 100%
  statements, branches, functions, and lines. Baseline mismatches were not used
  as red evidence; the failures above are geometry and analyzer assertions.

The coverage suite runs the real GUI suites in the selected VM and enforces 100%
statements, branches, functions, and lines on the included hand-written GUI
modules, with no suppressions. The 330px short-window regression had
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
three layouts.

**Fixture and Desktop evidence are separate.** Fixture (Chromium) measurements
show the side panel reporting 623px with two whole 289px lanes, the wide popup
reporting no width with one 599px full-width lane, the 360px narrow side and
Inbox layouts rendering 336px lanes, and the 500px mobile layout rendering 476px
lanes, with the sideways cue visible outside the scroller in every case. Those
are browser-fixture renders, not Desktop application captures. The plugin suite
cannot launch the real OpenCode Desktop host; the assigned test VM does not have
OpenCode Desktop or the `opencode` CLI installed and has no graphical display
session, so the
[installed-panel operator verification](testing-tui-harness.md#installed-panel-operator-verification)
could not be executed. Desktop evidence is therefore not available: reported
panel width versus measured scroller width, default and narrow initial fit, dark
and light rendering, visible Tab focus on a card, keyboard activation outcome,
and sidebar/popup/Inbox Desktop captures remain unverified. Sign-off on Desktop
rendering and keyboard activation is blocked until that verification runs on a
host with the installed Desktop application or the scope is explicitly amended.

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
