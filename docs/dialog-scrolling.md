# Dialog scrolling

Every dialog page the plugin renders scrolls vertically when its content is
taller than the viewport, in the side panel, the popup, and the Inbox layout.
This page records why that needs plugin code, which pages are covered, and the
limits that remain with the host application.

## Does the host impose a scroll limit?

No host limit prevents scrolling; the host simply does not provide it.

- The host plugin typings describe `large` and `x-large` dialogs as a
  fixed-height frame. Their body must fill that frame (full height, zero
  minimum height, allowed to shrink); the frame does not grow with its content.
- `DialogSpec` has no scroll option. Scrolling comes only from the layout nodes
  inside it: a column with `scrollY` and `clip` set.
- Layout node props include `focusable`, so a scrolling column can take focus
  and respond to the arrow keys, Page Up, Page Down, Home, and End.
- A page that does not scroll itself is therefore clipped by the frame. Before
  this change the board panel scrolled (it set `h: "full"`, `clip`, and
  `scrollY`) but the task detail page did not, so tall detail was unreachable.

## How scrolling is guaranteed

Plugin-owned dialogs are built through one shared body:

- Layout-node pages (board panel, task detail, and the text page, all in
  `gui/view.js`) use `dialogBody`, a focusable column that fills the dialog
  frame, clips, and scrolls vertically. The task detail and text page headers
  stay pinned above the scrolling content, so the title and the close action
  remain visible. Each page has exactly one scroller, so the wheel is never
  trapped by a nested one.
- JSX pages (the board popup in `src/gui.tsx`) wrap their content in
  `DialogBody` (`src/gui-dialog-body.tsx`): a keyboard-focusable region with a
  bounded height (the smaller of 64% of the viewport and 540 px) and
  `overflow-y: auto`. The dialog title and footer stay outside it, so actions
  remain visible. Focus the region to scroll with the arrow keys, Page Up, and
  Page Down; the mouse wheel works without focus.

Tests fail if a plugin-owned dialog in `src/gui.tsx` is not wrapped in
`DialogBody`, or if a page exported by `gui/view.js` does not render a clipped,
focusable scroller, so new dialogs scroll by construction.

## Long text goes to a plugin dialog

The host alert page is not under plugin control. When the plugin has to show an
alert longer than 6 lines or 400 characters (repository context, the project
rule list, the postmortem list, a board sync status or plan, an attachment, a
rule or postmortem detail), it opens the text page instead. The text page
closes with its close action or by dismissing the dialog, and then returns to
the dialog that was open before it (for example the board popup). Short alerts
still use the host alert.

## Pages audited

| Page | Owner | Wheel result | Key result |
| --- | --- | --- | --- |
| Board (side panel) | plugin, `dialogBody` | scrolls to the last card | focus the panel, arrow keys and Page Down scroll |
| Board popup | plugin, `DialogBody` and `dialogBody` | scrolls to the last card | focus the body, arrow keys, Page Down, and End scroll |
| Board in the Inbox | plugin, `DialogBody` and `dialogBody` | scrolls to the last card | focus the body, arrow keys, Page Down, and End scroll |
| Task detail | plugin, `dialogBody` with pinned header | scrolls to the last line | focus the body, arrow keys, Page Down, and End scroll |
| Text page (repository context, rules, postmortems, sync status) | plugin, `dialogBody` with pinned header | scrolls to the last line; close action stays visible | focus the body, arrow keys, Page Down, and End scroll |
| Prompt | host dialog service | host-owned, short input only | host-owned |
| Select | host dialog service | host-owned, short option lists only | host-owned |
| Confirm | host dialog service | host-owned, short question only | host-owned |
| Alert (short text) | host dialog service | host-owned, kept under the long-text threshold | host-owned |

The wheel and key results for plugin-owned pages are checked in a real
browser in the side, popup, and Inbox layouts, including a short viewport.

## Remaining host-owned limits

The host dialog service renders prompt, select, confirm, and short alert pages;
the plugin passes text and cannot style their container. Whether a very long
body in those pages scrolls is decided by the host and is not verified here.
Keep that text short and show long content in the text page.

## Verification

Run the end-to-end suite in the isolated test VM
(`bash scripts/oc-fleet-vm.sh run --suite e2e`). The presentation regression
tests open a task detail, the text pages, and the board popup with content much
taller than the viewport, then scroll them with real wheel input and real key
presses in the side, popup, and Inbox layouts until the last line is visible.
Each run keeps a frame before and after scrolling for every page and layout.
