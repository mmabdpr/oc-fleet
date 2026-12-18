# OpenCode TUI host bundle

This directory vendors the host-side OpenCode TUI code needed by the terminal
interaction fixture. It is a build of `packages/tui/src` from OpenCode v2.5.1
(`@opencode/plugin` 2.5.1), MIT licensed; see `LICENSE`.

The bundle exports the real host plugin context factory, dialog provider and
select dialog, keymap provider/layer implementation, config resolution, theme
provider, toast provider, clipboard provider, the plugin boundary and slot
renderer (`Slot`, `resolveSlots`), and the session-panel implementation
(`PanelProvider`, `PanelHost`, `usePanel`, and `createPanelState`). It is
compiled with the `@opentui/solid` Solid JSX transform and leaves shared
packages (`solid-js`, `@opentui/*`, `@opencode/*`, `effect`, `fuzzysort`,
`remeda`) external so the fixture shares one runtime with the plugin under
test. The bundle omits the host's unrelated context hooks
(client/data/route/storage/session tabs/panel/local) and the full plugin
discovery/lifecycle provider rather than duplicating the whole TUI
application; the fixture supplies those services as typed adapters and a small
reactive slot registry with the same registration store shape and resolution
path (`resolveSlots`) that the upstream plugin provider uses. The session
panel itself is rendered by the upstream `PanelHost` component through the
upstream `Slot` component. Board data is served through the owned
`BoardDataPort` in `../../harness/board-data.ts` via the real OpenCode client's
RPC transport.

The bundle is only imported by the subprocess fixture; it is not part of the
plugin runtime.
