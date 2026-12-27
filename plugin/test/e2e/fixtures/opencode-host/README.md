# OpenCode TUI host dependency

This directory contains the checked-in build inputs and reproducible build for
the `opencode-tui-host` package, a local devDependency tarball used by the
terminal interaction fixture. It packages the host-side OpenCode TUI code
needed by `fixtures/tui-host.tsx` from OpenCode v2.5.1 (`@opencode/plugin`
2.5.1), MIT licensed; see `LICENSE`.

The package exports the real host plugin context factory, dialog provider and
select dialog, keymap provider/layer implementation, config resolution, theme
provider, toast provider, clipboard provider, the plugin boundary and slot
renderer (`Slot`, `resolveSlots`), and the session-panel implementation
(`PanelProvider`, `PanelHost`, `usePanel`, and `createPanelState`). It is
compiled with the `@opentui/solid` Solid JSX transform and leaves shared
packages (`solid-js`, `@opentui/*`, `@opencode/*`, `effect`, `fuzzysort`,
`remeda`, and the other runtime modules listed in `build.mjs`) external so the
fixture shares one runtime with the plugin under test. The package declares
those shared runtimes as exact `peerDependencies` in its generated
`package.json`, exports `index.js` with `index.d.ts` declarations, and includes
the MIT license notice. The bundle omits the host's unrelated context hooks
(client/data/route/runtime/location/attention/storage/session tabs/local) and
the full plugin discovery/lifecycle provider rather than duplicating the whole
TUI application; the fixture supplies those services as typed adapters and a
small reactive slot registry with the same registration store shape and
resolution path (`resolveSlots`) that the upstream plugin provider uses. The
session panel itself is rendered by the upstream `PanelHost` component through
the upstream `Slot` component. Board data is served through the owned
`BoardDataPort` in `../../harness/board-data.ts` via the real OpenCode client's
RPC transport.

The package is only imported by the terminal fixture; it is not part of the
plugin runtime. It is installed as the local devDependency `opencode-tui-host`
from `opencode-tui-host-2.5.1.tgz` and locked by `plugin/package-lock.json`.

## Provenance

- Upstream repository: <https://github.com/anomalyco/opencode>
- Release: tag `v2.5.1`, commit `d98c6c183c72d0f9aa66108721b2a27c04936df2`
- Source directory: `packages/tui/src`
- License: MIT (see `LICENSE`)

The matching `@opencode/plugin@2.5.1` npm package (tarball
`https://registry.npmjs.org/@opencode/plugin/-/plugin-2.5.1.tgz`, integrity
`sha512-51K7/SGyMPfeEaWfzP6qRGGIkOvP7CxVq6JbonDukEwDNB+23Z0hfGtqmG3XDhzP7MGAhXF9vJp4x7MSrPd6Xw==`)
was published from upstream commit
`c02dec9e3229ed24a4b9554a1e7af5385a83dd0c` according to its npm provenance
attestation. The package tracks the v2.5.1 release tag commit above and its MIT
notice is verified independently from the SDK npm package.

## Checked-in build inputs

- `host-entry.jsx` — the typed export table that maps each exported host symbol
  to its pinned `packages/tui/src` module or the local slot-provider shim. The
  build generates the Bun entry from this table; it does not use unresolved
  alias re-exports.
- `slot-provider.jsx` — the local Solid context shim for `PluginSlotProvider`
  and `usePlugin`. The pinned upstream source does not export
  `PluginSlotProvider`; `plugin/render.tsx` imports its private context hook
  from `./context`. The shim provides the fixture-facing provider and the same
  missing-provider error contract, and the build script aliases only that
  `./context` import from `plugin/render.tsx` to the shim. `Slot`,
  `resolveSlots`, `PanelHost`, and the other host providers still come from
  the pinned upstream source.
- `host.d.ts` — the TypeScript declarations packaged as `index.d.ts`.
- `build.mjs` — the Bun build script. It verifies the checkout is at the pinned
  clean commit, verifies the upstream TUI package version and MIT license
  checksum against the checked-in `LICENSE`, resolves `@opencode-tui/*` to
  `packages/tui/src`, substitutes the shim and small throwing stubs for the
  unrelated context hooks (client/data/route/runtime/location/attention/
  storage/session-tabs/local), applies the `@opentui/solid` JSX transform, and
  builds the bundle with `target: "bun"`, `format: "esm"`, and
  `minify: true`. It keeps the shared runtime packages external, builds twice
  from fresh unique temporary entry staging directories (created with
  `mkdtemp` and removed in `finally`), compares both bundles and archives, and
  writes a deterministic gzip-compressed ustar archive with normalized
  metadata (sorted entries, mode 0644, uid/gid 0, mtime 0) to
  `opencode-tui-host-2.5.1.tgz`. The emitted bundle has no lint directives.
  Running the script twice from separate pinned Bun invocations produces
  identical tarball bytes; compare the printed SHA-256 and the tarball bytes
  with `package-lock.json` integrity when regenerating.

Regenerate `opencode-tui-host-2.5.1.tgz` from a clean checkout of the pinned
revision using the repository's Bun devDependency (run from the `plugin`
directory):

```sh
./node_modules/bun/bin/bun.exe test/e2e/fixtures/opencode-host/build.mjs <path-to-opencode-v2.5.1-checkout>
```

If `bun` is on your `PATH`, the same script is runnable as:

```sh
bun test/e2e/fixtures/opencode-host/build.mjs <path-to-opencode-v2.5.1-checkout>
```

The script fails if the checkout is not at the pinned clean revision, if the
upstream license does not match, or if the two clean rebuilds differ.

The fixture imports `@opencode/client` directly, so it is declared as a direct
`devDependency` in `plugin/package.json` rather than relying on the transitive
dependency from `@opencode/plugin`.
