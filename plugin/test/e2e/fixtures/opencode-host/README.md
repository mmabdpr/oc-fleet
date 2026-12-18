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

## Provenance

- Upstream repository: <https://github.com/anomalyco/opencode>
- Release: tag `v2.5.1`, commit `d98c6c183c72d0f9aa66108721b2a27c04936df2`
- Source directory: `packages/tui/src`
- License: MIT (see `LICENSE`)

The matching `@opencode/plugin@2.5.1` npm package (tarball
`https://registry.npmjs.org/@opencode/plugin/-/plugin-2.5.1.tgz`, integrity
`sha512-51K7/SGyMPfeEaWfzP6qRGGIkOvP7CxVq6JbonDukEwDNB+23Z0hfGtqmG3XDhzP7MGAhXF9vJp4x7MSrPd6Xw==`)
was published from upstream commit
`c02dec9e3229ed24a4b954a1e7af5385a83dd0c` according to its npm provenance
attestation. The vendored bundle tracks the v2.5.1 release tag commit above.

Regenerate `host.js` from a checkout of that revision by creating an entry
module that re-exports the host symbols declared in `host.d.ts` from
`packages/tui/src` and bundling it with Bun:

```sh
bun build entry.ts \
  --target=bun \
  --format=esm \
  --outfile host.js \
  --external 'solid-js' \
  --external 'solid-js/*' \
  --external '@opentui/*' \
  --external '@opencode/*' \
  --external 'effect' \
  --external 'effect/*' \
  --external 'fuzzysort' \
  --external 'remeda'
```

The entry module re-exports the host providers and helpers used by the fixture
(`ConfigProvider`, `resolveConfig`, `DialogProvider`, `useDialog`,
`PanelProvider`, `PanelHost`, `usePanel`, `ThemeProvider`, `useThemes`,
`ToastProvider`, `useToast`, `ClipboardProvider`, `Keymap`, `PluginBoundary`,
`PluginSlotProvider`, `Slot`, `resolveSlots`, `createPluginContext`, and
`InteractivityProvider`) from their `packages/tui/src` modules. The fixture
imports only the symbols declared in `host.d.ts`; additional exports from the
same upstream modules remain in the bundle.
