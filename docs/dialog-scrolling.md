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
- A dialog specification has no scroll option. Scrolling comes only from the
  layout nodes inside it: a column with `scrollY` and `clip` set.
- A page that does not scroll itself is therefore clipped by the frame. Before
  this change the board panel scrolled (it set `h: "full"`, `clip`, and
  `scrollY`) but the task detail page did not, so tall detail was unreachable.

## How scrolling is guaranteed

Plugin-owned dialogs are built through one shared body:

- Layout-node pages (board panel and task detail, `gui/view.js`) use
  `dialogBody`, a column that fills the dialog frame, clips, and scrolls
  vertically. The task detail header stays pinned above the scrolling content.
- JSX pages (the board popup in `src/gui.tsx`) wrap their content in
  `DialogBody` (`src/gui-dialog-body.tsx`): a keyboard-focusable region with a
  bounded height (the smaller of 64% of the viewport and 540 px) and
  `overflow-y: auto`. The dialog title and footer stay outside it, so actions
  remain visible. Focus the region to scroll with the arrow keys, Page Up, and
  Page Down; the mouse wheel works without focus.

A test fails if a plugin-owned dialog in `src/gui.tsx` is not wrapped in
`DialogBody`, so new dialogs scroll by construction.

## Pages audited

| Page | Opened through | Scroll mechanism |
| --- | --- | --- |
| Board (side panel) | panel specification | `dialogBody` |
| Board (popup, Inbox) | dialog specification, `BoardPopup` | `DialogBody` and `dialogBody` |
| Task detail | dialog specification | `dialogBody` with pinned header |
| Prompt, select, confirm | host dialog service | host-owned |
| Alert (long text such as repository context or a sync plan) | host dialog service | host-owned |

## Remaining host-owned limits

The host dialog service renders prompt, select, confirm, and alert pages; the
plugin passes text and cannot style their container. Whether a very long alert
body scrolls is decided by the host and is not verified here. Keep alert and
select text short, and show long content in a plugin-owned dialog built with
`DialogBody` instead.

## Verification

Run the end-to-end suite in the isolated test VM
(`bash scripts/oc-fleet-vm.sh run --suite e2e`). The presentation regression
test opens a task detail much taller than the viewport and wheels it in the
side, popup, and Inbox layouts until the last line is visible.
