# TUI and Desktop GUI interaction harnesses

Part of the [testing guide](TESTING.md). This page describes the real-host
interaction harnesses under `plugin/test/e2e/`, the plugin coverage boundaries,
and the host-safe plugin gates. Real UI suites run only inside the selected VM
(see [VM runner](testing-vm-runner.md)); mouse, keyboard, focus, popover,
panel, and sorting changes need interaction-level coverage here, while unit and
component tests remain the first place for state and collaboration coverage.

## Real TUI harness

The harness drives the actual plugin TUI through a real pseudoterminal and
terminal emulator, covering behavior jsdom cannot observe: mouse press and
release routing, host dialog dismissal, OpenTUI key dispatch, focus changes, and
layout-dependent clicks.

| Module (`harness/` unless noted) | Role                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| -------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `input.ts`                       | Encodes keyboard bytes and SGR mouse press (`M`) and release (`m`) at 1-based cells.                                                                                                                                                                                                                                                                                                                                                            |
| `pty.ts`                         | Owned `TerminalProcess` port and `@lydell/node-pty` adapter; `graceful` or `force` termination.                                                                                                                                                                                                                                                                                                                                                 |
| `pty-supervisor.ts`              | Supervisor control protocol (see below).                                                                                                                                                                                                                                                                                                                                                                                                        |
| `screen.ts`                      | Owned `TerminalScreen` port and `@xterm/headless` adapter; 1-based cell coordinates.                                                                                                                                                                                                                                                                                                                                                            |
| `terminal-host.ts`               | Composition root: launches the fixture with the native Bun executable (`node_modules/bun/bin/bun.exe`), exposes `press`, `release`, `click`, `key`, `sync`, `waitForText`, `waitForTextGone`.                                                                                                                                                                                                                                                   |
| `sync.ts`                        | OSC request/acknowledgment markers; strips acknowledgments from PTY output.                                                                                                                                                                                                                                                                                                                                                                     |
| `board-data.ts`                  | Deterministic read-only board port, mutable `createWorkflowBoardPort`, and a fetch adapter serving RPC without network.                                                                                                                                                                                                                                                                                                                         |
| `fixtures/tui-host.tsx`          | Real OpenTUI/Solid host fixture: pinned OpenCode TUI host dependency (`fixtures/opencode-host/`, built from the OpenCode TUI sources, MIT; see its `README.md` and `LICENSE`), real plugin `setup`, real `session.panel` slot and `PanelHost`. Board data comes from the read-only port, or from the workflow port when `TUI_HOST_STATE_PATH` (launch option `statePath`) is set, in which case it atomically persists its snapshot after each port operation. |

Supervisor design: on POSIX a small supervisor process (spawned through node-pty)
owns the target through Node's `ChildProcess` handle and listens on a per-spawn
Unix-domain control socket in a private temp directory kept under the socket
path limit (falling back to short system temp roots). On Windows the same
supervisor uses a named pipe and node-pty's bundled ConPTY path
(`useConptyDll: true`). The harness sends a one-character command; the
supervisor maps it to `SIGTERM` or `SIGKILL` on its own child and reports the
real exit code or terminating signal over the channel, so a numeric PID is never
signaled (no PID-reuse window). Bind errors reject channel creation before the
PTY launches; a synchronous launch failure unwinds the channel and temp
directory; if the supervisor never connects, teardown fails rather than falling
back to a PID, and if it disconnects without a status the node-pty exit is used.
A kill after recorded exit is a no-op, and completion is reported only after the
PTY child exits so trailing output drains. `dispose()` releases the exit
subscription, channel, and socket directory. `terminal-host.ts` teardown asks
for graceful exit, escalates to a forced kill after the deadline, fails if exit
cannot be confirmed, and returns the same promise for repeated `dispose()`.
`sync` waits until the fixture acknowledges input and a frame painted strictly
after it was presented.

Tests (each classified per [the test kinds](TESTING.md#the-four-boundary-test-kinds)):

- `tui-interaction.test.tsx`: true external-boundary integration. A press alone
  does not open the sort dialog; a full press and release keeps it open (waiting
  for a frame painted after the release); mouse or keyboard selection applies the
  named sort label and exact card order; a shortcut toggles the view label and
  host panel presentation. Each test has a 45-second budget above the 15-second
  PTY wait so failures report the captured screen.
- `adapters.test.tsx`: contract tests for the `TerminalScreen` adapter against the
  real emulator (wide glyph cell mapping, cursor-created blanks); collaboration
  tests for the PTY wrapper and spawner (termination forwarding, no-op after
  exit, supervisor status overriding process exit, Windows ConPTY routing, POSIX
  bounded socket path, bind failure and launch-failure unwinding); true
  external-boundary tests of the `TerminalProcess` adapter on a real PTY
  (input/output, graceful and forced termination, stall before output, `SIGPIPE`
  on POSIX).
- `harness.test.tsx` and `supervisor.test.tsx`: state-based unit tests (input
  encoding, screen lookup, ack scanning, platform selection, socket path
  bounding, exit-status mapping, literal wire encoding/decoding, board port
  queries) and collaboration tests (fetch adapter against a contract-backed port
  stub, control channel, supervised child adapter, process loop with literal
  newline-terminated wire lines); real-socket integration tests live in their own
  describe and use the owned `fixtures/socket-peer.ts` adapter with the bounded
  allocator, covering command delivery, flush, bind failure (Unix sockets and
  named pipes), spawn failure, and kill after exit.
- `terminal-host.test.tsx`: collaboration tests of the composition root with
  owned process and screen ports (idempotent shutdown, disposal on launch
  failure).

Sort-menu regression: dialog-opening controls must act on mouse release. A
control that opens on press has its matching release land on the new dialog or
backdrop and dismiss it. The PTY test proves the real path; deterministic
press-only and press-plus-release cases live in `plugin/test/tui.test.tsx`.

Platform scope: `supportsRealTerminalHost` is true on macOS and Linux. The full
OpenTUI suites (`tui-interaction.test.tsx`, `tui-workflow.test.tsx`) run only
there; Windows still runs the unit, collaboration, adapter-contract, and
control-channel bind-failure tests. The allocator uses `/tmp` and `/var/tmp`
fallbacks on Unix and the system temp directory on Windows.

## Real Desktop GUI harness

Drives the packaged `plugin/gui` modules in a real Chromium-family browser over
the Chrome DevTools Protocol, for interactions that depend on real browser event
ordering (opening the board through the command palette, mouse press/release
sorting, dialogs). It uses an isolated temporary profile and loopback fixture
host and never changes the user's OpenCode layout or edits `drafts.sqlite`.

- `harness/chrome-host.ts`: owned `DesktopGuiHost` port and CDP adapter (isolated
  profile, loopback debugging port, real mouse press/release/click, text
  insertion via `Input.insertText`, screenshots via `Page.captureScreenshot`,
  SIGTERM-to-SIGKILL teardown, profile removal with retries).
- `harness/plugin-host-server.ts`: serves the fixture page, the composed fixture
  host script, packaged GUI modules, and deterministic board RPC over loopback.
  The composed host script embeds the manifest-selected packaged GUI modules as
  ordinary CommonJS factories, so the fixture boots without runtime string
  compilation and without requesting module sources, using the manifest entry
  and contract from `plugin/gui/plugin.toml`. `createBoardDataPort({ state:
  "tagged" })` adds deterministic tags to some backlog tasks for fixture
  coverage.
- `fixtures/plugin-host.js`: browser-side host adapter emulating the Desktop host
  services the GUI uses (prompt, confirm, alert, select, toast, layout, sessions,
  dialogs, tabs). It is not the real Desktop host. The server-composed script
  runs it with synchronous `require`/cache semantics and injected host modules
  (`@opencode/plugin`, `@opencode/ui`), preserving the script URL, readiness,
  and manifest entry. It accepts only the supported fixture modes and rejects
  removed or unknown modes. Task detail renders as a
  host-owned overlay (`host-dialog-task` with scrollable `host-dialog-task-frame`)
  independent of the board panel and exposes host dismissal that invokes the
  registered `onDismiss`. Its declared contract version is checked against
  `plugin/gui/plugin.toml`; the service surface follows the pinned contract
  fixtures in `plugin/test/contracts/psychoscript.ts` and
  `plugin/test/support/psychoscript.ts`. Any new host service the GUI uses needs
  matching contract coverage.
- `fixtures/fake-browser.cjs`: test-only browser double for adapter contract and
  failure-class coverage (startup failure, socket errors, timeouts, close, mouse
  validation, text input, screenshots) so the adapter stays covered without a
  browser; `harness.test.tsx` also covers the fixture host's observable service
  contract in jsdom.
- `desktop-interaction.test.tsx`: true external-boundary tests for the command
  palette path, narrow popup without a shell tab, press-only versus release/click
  sorting, the sort dialog, task detail as an overlay with the board mounted,
  closing via the UI control and host dismissal, and restoring the narrow popup.
  Narrow-width cases in the sidebar and popup layouts also filter the
  whole board and a single column by tag, asserting non-matching cards are
  hidden, matching cards remain, and card tag chips stay inside card bounds. A `?state=timeout` scenario returns the host's bare `timeout` RPC
  failure and asserts the panel shows the bounded, actionable retry message instead
  of the opaque host text. A `?state=missing` scenario returns an uninitialized
  `ensure` result and asserts the missing-board guidance, while
  `?directory=<path>` routes the fake session to another project and asserts every
  board RPC carries that directory; a Check again interaction then initializes the
  fixture and reloads the columns.
  `desktop-workflow.test.tsx` extends this to
  [click-through journeys](testing-e2e-workflow.md).

Set `OPENCODE_GUI_BROWSER` (preferred) or `CHROME_PATH` to a Chrome or Chromium
executable when it is not in a standard macOS or Linux location. The real-browser
suite fails with an unavailability message instead of skipping silently; the
adapter contract and failure-class tests still run without a browser.

### Installed-panel operator verification

The fixture suite proves the packaged GUI modules, but the installed plugin is
what users load. This click-through launches a live Desktop host, so it must run
only inside the single assigned clone through the fail-closed allowlist guard
described in [the isolated VM runner](testing-vm-runner.md), never against a
user's live Desktop, OpenCode session, config, layout, or `drafts.sqlite`.

Runner support for live installed-panel verification is tracked in
[Commands](testing-vm-runner.md#commands),
[Provisioning probes](testing-vm-runner.md#provisioning-probes), and
[Verification](testing-vm-runner.md#verification).

Both the C# runner isolation guard and the plugin harness isolation guard
accept the `Apple Virtualization Generic Platform` DMI value through the
`apple virtualization` phrase. The C# guard is used by the runner CLI and the
installed-panel check, and the plugin harness guard is
`plugin/test/e2e/harness/runtime-isolation.ts`. The value is unverified in a
live guest until a live pass captures the actual guest DMI value; the channel,
nonce, run, and repository checks still fail closed when they are missing or
mismatched.

#### macOS guest provisioning

The suite runs in the arm64 macOS clone (macOS 13 or later) with OpenCode
Desktop 2.6.1 installed as `/Applications/OpenCode.app`, plus `git`, `node`,
`npm`, `dotnet`, and `zsh`. Provision the app once per clone through the guarded
runner's `exec` command; the check never installs or updates it.

1. In a new guest scratch directory, download `opencode-desktop-mac-arm64.zip`
   and `SHA256SUMS` from the
   [2.6.1 publisher release](https://github.com/anomalyco/opencode/releases/tag/v2.6.1)
   and require the archive to match its `SHA256SUMS` entry.
2. Extract with `ditto -x -k`, then require `codesign --verify --deep --strict`
   and `spctl --assess --type execute` to accept the bundle. Never remove
   quarantine attributes or otherwise bypass Gatekeeper.
3. With `exec --as-root`, confirm `/Applications/OpenCode.app` does not exist,
   copy the verified bundle there with `ditto`, verify it again, and remove the
   scratch directory. The clone's base image stays unchanged.

Do not execute the bundled CLI, including `--version`; the probe reads its
`.version` file.

The read-only probe checks the guest and the installed bundle without writing
to either. Run it inside the guest through the runner's guarded `exec` command,
with `--cwd` naming a checkout of this repository that already exists in the
guest (building the runner there writes its build output):

```sh
bash scripts/oc-fleet-vm.sh exec --cwd GUEST_CHECKOUT -- \
  dotnet run --project src/OcFleet.VmRunner/OcFleet.VmRunner.csproj -c Release -- installed-panel probe
```

It requires the bundle identifier `ai.opencode.desktop`, version 2.6.1 for both
the app and its bundled CLI, executable arm64 binaries, and a signature from the
publisher's Developer ID team. The check also still accepts an Ubuntu 26.04
arm64 guest with the packaged Desktop.

#### What the suite does

The guarded `installed-panel` suite attests the installed-panel surface before
any profile write, then installs the checkout into an isolated temporary profile
with `bash install.sh` and `bash install.sh --verify`, launches the bundled
server and Desktop against an ephemeral loopback port, and fails closed when
required UI nodes, snapshots, scroll or overlay behavior, `fleet_init` creation
or seeding, screenshots, route selection, or teardown evidence is missing or
invalid. Preflight failures write an error diagnostic and no `failure=` record
or evidence files, while the no-launch teardown receipt still lets the runner
discard its owned guest state. Failure evidence that cannot be written fails
with `write run evidence failed` instead of reporting success. See
[Verification](testing-vm-runner.md#verification) for runner evidence and
teardown behavior.

On macOS each launch runs in its own process group, with the profile as its home
directory. Teardown signals a group only after confirming that the launched
process is a child of the supervising shell and leads that group. The receipt is
withheld when ownership is unconfirmed, a group still has members, or any
process command line still names the temporary profile. A helper that leaves its
group without naming the profile in its command line is not detected.

## Coverage boundaries

`npm run test:coverage` merges the Vitest V8 report and the `node:test` c8
report and enforces 100% statements, branches, functions, and lines per file and
in total. Both runners are restricted to the hand-written roots `plugin/src` and
`plugin/gui` (listed in `plugin/scripts/coverage-merge.mjs`): Vitest gets them as
`--coverage.include` patterns, c8 as `--src`/`--include`, the merge rejects files
outside them, and its expected-file completeness check fails when an expected
product file is absent.

The hand-written harness modules under `plugin/test/e2e/harness/` have two
complete source boundaries, each enforced at 100% on all four metrics:

- `test:harness:coverage` runs the headless harness, terminal-host,
  visual-harness, adapter, and supervisor suites and measures `board-data.ts`,
  `chrome-host.ts`, `design-tokens.ts`, `input.ts`, `plugin-host-server.ts`,
  `pty.ts`, `pty-supervisor.ts`, `screen.ts`, `sync.ts`, `terminal-host.ts`,
  `visual-baseline.ts`, `visual-layout.ts`, and `visual-review.ts`.
- `test:guard:coverage` measures the isolation guard, channel, CLI, agent,
  probe, and runtime attestation modules.

Neither boundary depends on which files a run imported, so a module cannot leave
the denominator when a suite stops loading it, and a state-based test fails when
a harness module of any hand-written extension (`.ts`, `.tsx`, `.js`, `.mjs`,
`.cjs`) belongs to neither gate. `c8` replaces its default exclusions whenever
any `--exclude` is passed and its defaults exclude `test/**`, so the guard
command passes an explicit `--exclude "**/node_modules/**"` and the
`--src`/`--include` boundary limits the report to exactly the declared files.

Documented exclusions from metric coverage (test-only or generated, never
hand-written product code); the product-code floor is unaffected:

- `plugin/test/e2e/fixtures/tui-host.tsx` runs in a spawned Bun process, which
  emits no V8 coverage; it is exercised by the real-terminal tests and checked by
  typecheck, lint, and formatting.
- `plugin/test/e2e/fixtures/plugin-host.js` and `fake-browser.cjs` are plain
  JavaScript/CJS test adapters exercised by harness contract tests and real
  browser tests; they are checked by typecheck, lint, and formatting.
- `plugin/test/e2e/fixtures/plugin-host.html` and the baselines, screenshots, and
  seeded broken-frame data under `plugin/test/e2e/visual/` are test data, not
  checked by typecheck, lint, or formatting.
- The pinned OpenCode TUI host dependency tarball
  (`plugin/test/e2e/fixtures/opencode-host/opencode-tui-host-2.5.1.tgz`) and its
  generated package contents are outside the metric report and are not checked by
  typecheck, lint, or formatting. The checked-in build inputs are covered as
  follows: `host-entry.jsx`, `slot-provider.jsx`, and `build.mjs` are checked by
  typecheck, lint, and formatting through the fixture JavaScript glob
  `test/e2e/fixtures/**/*.{js,cjs,mjs,jsx}`; `host.d.ts` is checked by typecheck,
  lint, and formatting through the TypeScript globs; `README.md` and `LICENSE`
  are provenance documentation and are not checked by typecheck, lint, or
  formatting. `scripts/coverage-merge.mjs` and `eslint.config.js` are checked by
  lint and formatting as well as typecheck.

## Host-safe plugin gates

These are safe on the host (headless; no real browser or TUI):

```sh
cd plugin
npm ci
node scripts/gen-log-catalog.mjs
npm run typecheck
npm run lint
npm run lint:boundaries
npm run format:check
npm run test
npm run test:jsx:headless
npm run test:coverage:headless
npm run test:guard:coverage
npm run test:harness:coverage
npm run test:logging:coverage
git status --short
```

The harness uses dev dependencies from `npm ci`: the `bun` package supplies a
native Bun executable on every platform (OpenTUI needs its FFI; no global Bun is
required), `@lydell/node-pty`, `@xterm/headless`, and the OpenTUI/OpenCode host
packages. No terminal application or display server is needed. The pinned host
dependency tarball records its upstream revision, verification steps, and
regeneration command in
`plugin/test/e2e/fixtures/opencode-host/README.md`; it is installed from the
lockfile as the local `opencode-tui-host` devDependency.

- The catalog generator must be idempotent: `git status --short` after catalog
  generation must be clean (`src/log-catalog.generated.ts` unchanged).
- `test:logging:coverage` enforces 100% line, branch, function, and statement
  coverage for `src/plugin-log.ts` and `src/log-catalog.generated.ts`.
- `npm test` runs the `node:test` suite. `test:jsx:headless` runs the Vitest
  selections listed in its script: `test/*.test.tsx` plus
  `test/e2e/adapters.test.tsx`, `test/e2e/harness.test.tsx`,
  `test/e2e/supervisor.test.tsx`, `test/e2e/terminal-host.test.tsx`, and
  `test/e2e/visual-harness.test.tsx` (component, GUI, harness, adapter,
  supervisor, terminal-host, fake-browser adapter, and visual-harness tests
  with fake processes or fixtures). It does not include the real-browser or
  real-TUI suites; those run only through the selected-VM gate.
- `test:coverage:headless` runs the same headless selection with coverage
  enabled, then merges the `node:test` c8 report.
- The complete `npm run test:jsx` selection includes the real UI suites and runs
  only through the selected-VM gate. Hosted CI runs `test:jsx:headless` and
  `test:coverage:headless`, never the real UI suites.
- The same host-safe suite includes the boundary-event manifest contract tests
  and the logging guardrails described in [logging tests](#logging-tests).
- CLI, daemon, and standalone board-application logging are not part of catalog
  v1.1 or these gates; they are deferred to a separate collector/spool owner,
  with no `board.*` events, and `FatalSpool` and other unused limits stay outside
  the current logging scope until that owner defines them.

## Logging tests

Boundary classification of the logging suites (budgets, failure accounting,
retention, and the exact CI and strict gate commands are in
[LOGGING.md](LOGGING.md)):

- `LoggingRealSinkStressTests`: real adapters on temporary roots
  (`LoggingComposition.CreatePipeline`, `LogStoreComposition.Create`,
  `ILogQuery.ReadPage`). Concurrent producers, mixed-severity ordering, bounded
  queue, drop counters, and read-path byte stability are collaboration/stress
  tests; read-only directory, store-root-replaced-by-file, and tiny-retention
  cases are true external-boundary tests with real filesystem faults asserting the
  producer path does not throw and the sink failure is counted. No unowned type
  is mocked.
- `LoggingBenchmarkTests` and `LogStorageBenchmarkTests`: benchmark tests under
  `Category=Benchmark` asserting CPU, memory, queue, segment, and throughput
  budgets. CI runs default ceilings and requires at least one recorded test;
  strict budgets run only on the performance runner behind
  `OC_FLEET_STRICT_PERF=1` and `OC_FLEET_STRICT_STORAGE_PERF=1`. The blocked-sink
  benchmark uses the owned `TestLogSink`, backed by the pipeline contract suite.
- `EngineLoggingProcessTests`: true external-boundary test. Starts the built
  `oc-fleet-engine.dll` over stdio with isolated `HOME` and `XDG_STATE_HOME`,
  sends one query and one command, asserts exit zero, and reopens the default
  store through `LogStoreComposition.Create(...)` and `ILogQuery.ReadPage` to
  assert the persisted debug dispatch record. Skipped on Windows, where the
  default root is local application data.
- Plugin suites (host-safe `npm test`): `plugin-log.test.ts` (state-based: catalog
  validation, bounded `PluginLog` producer, token normalization, `tracedPort`);
  `logging-boundary-manifest.test.ts` (contract: every registered RPC method and
  GUI/TUI action maps to a valid catalog event; missing or stale entries fail;
  negative probes); `logging-guardrails.test.ts` (collaboration: a query RPC stays
  mutation-free and logs only through `PluginLog`; contract source guardrail
  rejecting manual `plugin.port.call` emissions and engine port calls that bypass
  `tracedPort`); `boundary-guard.test.ts` (every source module classified, ESLint
  rejects Node and host imports, pure-core runtime imports outside the pure-core
  set are rejected while type-only references to owned ports are allowed, with
  negative probes for unowned package imports and runtime adapter coupling).
