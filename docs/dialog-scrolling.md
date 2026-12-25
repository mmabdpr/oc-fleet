# Dialog scrolling

Every plugin-owned dialog page scrolls vertically when its content is taller
than the viewport, in the side panel, the popup, and the Inbox layout. This
page records why that needs plugin code, which pages are covered, and the
limits that remain with the host application.

## Does the host impose a scroll limit?

No host limit prevents scrolling; the host simply does not provide it.

- The public plugin typings describe `large` and `x-large` dialogs as a
  fixed-height frame. Their body must fill that frame (full height, zero
  minimum height, allowed to shrink); the frame does not grow with its content.
- The dialog spec has no scroll option. Scrolling comes only from the layout
  nodes inside it: a column with `scrollY` and `clip` set.
- Layout node props include `focusable`, so a scrolling column can take focus
  and scroll from the keyboard.
- A page that does not scroll itself is therefore clipped by the frame. Before
  this change the board panel set its own scroll props, but the task detail and
  long-text pages did not, so tall content was unreachable.

## How scrolling is guaranteed

Plugin-owned dialogs are built through one shared body:

- The shipped plugin entry (`gui/init.js`, declared by `gui/plugin.toml`)
  renders every plugin-owned dialog page through `dialogBody` in
  `gui/view.js`: the board panel and popup, the task detail page, and the long
  text page. `dialogBody` is a focusable column that fills the dialog frame,
  clips, and scrolls vertically. The task detail and text page headers, and
  their close actions, stay pinned above the scrolling content, so the title
  and the action remain visible. Each page has exactly one vertical scroller,
  so the wheel is never trapped by a nested one.
- The separate Solid/JSX implementation (`src/gui.tsx`) is not the shipped
  plugin entry. Its board popup wraps its content in `DialogBody`
  (`src/gui-dialog-body.tsx`): a keyboard-focusable region with a bounded
  height (the smaller of 64% of the viewport and 540 px) and `overflow-y: auto`.
  The dialog title and footer stay outside it, so actions remain visible.

Tests fail if a shipped `gui/view.js` page renderer does not render a clipped,
focusable scroller, or if a plugin-owned dialog in `src/gui.tsx` is not wrapped
in `DialogBody`, so new dialogs scroll by construction.

## Long text goes to a plugin dialog

The host alert page is not under plugin control. When the plugin has to show an
alert longer than 6 lines or 400 characters (repository context, the project
rule list, the postmortem list, a board sync status or plan, an attachment, a
rule or postmortem detail), it opens the plugin-owned text page instead. The
text page closes with its close action or by dismissing the dialog, and then
returns to the dialog that was open before it (for example the board popup).
Host dismissal of a board or task dialog clears that remembered dialog, so a
dismissed dialog is not reopened when a later text page closes. Short alerts
still use the host alert.

## Pages audited

| Page                                                            | Owner                                           | Wheel result                                                                                                         | Key result                                                                     |
| --------------------------------------------------------------- | ----------------------------------------------- | -------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------ |
| Board (side panel)                                              | plugin, `dialogBody` and column list scrollers  | wheel over a column scrolls that column's cards while the board row stays horizontal                                 | focus the body or a column list; Page Down and End scroll the focused scroller |
| Board popup                                                     | plugin, shipped `dialogBody`                    | scrolls to the last card in the side, popup, and Inbox layouts                                                       | focus the body; Page Down scrolls and End reaches the last card                |
| Board in the Inbox                                              | plugin, shipped `dialogBody`                    | scrolls to the last card in the Inbox layout                                                                         | focus the body; Page Down scrolls and End reaches the last card                |
| Task detail                                                     | plugin, shipped `dialogBody` with pinned header | scrolls to the last line; title and close stay visible                                                               | focus the body; Page Down scrolls and End reaches the last line                |
| Text page (repository context, rules, postmortems, sync status) | plugin, shipped `dialogBody` with pinned header | scrolls to the last line; close action stays visible                                                                 | focus the body; Page Down scrolls and End reaches the last line                |
| Prompt                                                          | host dialog service                             | host-owned; single-line input, no plugin scroll hook                                                                 | host-owned                                                                     |
| Select                                                          | host dialog service                             | host-owned; pickers can list every task, rule, or postmortem, so lists can be long; host scrolling is unverified     | host-owned                                                                     |
| Confirm                                                         | host dialog service                             | host-owned; bodies can include task titles or free-text reasons, so bodies can be long; host scrolling is unverified | host-owned                                                                     |
| Alert (short text)                                              | host dialog service                             | host-owned; only text at or below the long-text threshold uses it, and the host does not provide a scroll hook       | host-owned                                                                     |

The wheel and key results for plugin-owned dialog pages are checked in a real
browser in the side, popup, and Inbox layouts, including a short viewport. The
end-to-end checks press Page Down and End; other keys are left to the host's
focused scroller and are not separately asserted.

## Remaining host-owned limits

The host dialog service renders prompt, select, confirm, and short alert pages;
the plugin passes text or choices and cannot style their container. Select
option lists can be long because they are built from board tasks, rules, and
postmortems, and confirm bodies can carry free-text reasons. Whether the host
scrolls those long lists or bodies is decided by the host and is not verified
here. Keep their text short where possible and read long content on the plugin
text page.

## Verification

Run the end-to-end suite in the isolated test VM
(`bash scripts/oc-fleet-vm.sh run --suite e2e`). The dialog scrolling tests in
`plugin/test/e2e/gui-dialog-scroll.test.tsx` open the task detail, the
repository context, project rules, postmortems, and sync status text pages,
and the board popup in the side, popup, and Inbox layouts with content much
taller than the viewport. They scroll each page with real wheel input and real
Page Down and End key presses until the lower line or card is visible, and
keep an opened (before scrolling) and scrolled (after scrolling) frame for
each page and layout, including the board popup in the side layout.
