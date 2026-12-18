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
`remeda`, and the other runtime modules listed in `build.mjs`) external so the
fixture shares one runtime with the plugin under test. The bundle omits the
host's unrelated context hooks (client/data/route/runtime/location/attention/
storage/session tabs/local) and the full plugin discovery/lifecycle provider
rather than duplicating the whole TUI application; the fixture supplies those
services as typed adapters and a small reactive slot registry with the same
registration store shape and resolution path (`resolveSlots`) that the upstream
plugin provider uses. The session panel itself is rendered by the upstream
`PanelHost` component through the upstream `Slot` component. Board data is
served through the owned `BoardDataPort` in `../../harness/board-data.ts` via
the real OpenCode client's RPC transport.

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

The checked-in regeneration inputs are:

- `host-entry.jsx` — the entry module that re-exports the host symbols declared
  in `host.d.ts` from the pinned `packages/tui/src` sources and the local
  slot-provider shim.
- `slot-provider.jsx` — the local Solid context shim for `PluginSlotProvider`
  and `usePlugin`. The pinned upstream source does not export
  `PluginSlotProvider`; `plugin/render.tsx` imports its private context hook
  from `./context`. The shim provides the fixture-facing provider and the same
  missing-provider error contract, and the build script aliases only that
  `./context` import from `plugin/render.tsx` to the shim. `Slot`,
  `resolveSlots`, `PanelHost`, and the other host providers still come from
  the pinned upstream source.
- `build.mjs` — the Bun build script. It resolves `@opencode-tui/*` to
  `packages/tui/src`, substitutes the shim and small throwing stubs for the
  unrelated context hooks (client/data/route/runtime/location/attention/
  storage/session-tabs/local), applies the `@opentui/solid` JSX transform, and
  builds the bundle with `target: "bun"`, `format: "esm"`, and
  `minify: true`. It keeps the runtime packages listed in `build.mjs` external
  and writes the minified output to `host.js` with the leading lint-disable
  comment.

Regenerate `host.js` from a checkout of the pinned revision using the
repository's Bun devDependency (run from the `plugin` directory):

```sh
./node_modules/bun/bin/bun.exe test/e2e/fixtures/opencode-host/build.mjs <path-to-opencode-v2.5.1-checkout>
```

If `bun` is on your `PATH`, the same script is runnable as:

```sh
bun test/e2e/fixtures/opencode-host/build.mjs <path-to-opencode-v2.5.1-checkout>
```

The fixture imports `@opencode/client` directly, so it is declared as a direct
`devDependency` in `plugin/package.json` rather than relying on the transitive
dependency from `@opencode/plugin`.
