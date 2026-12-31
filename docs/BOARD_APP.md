# Fleet Board Desktop App

The standalone Fleet board app is a native desktop client for macOS, Windows, and Linux. This document describes the current read-only board client in `apps/board-prototype/`: its architecture, build/run/test/package workflow, installation and usage, read-only storage behavior, measured performance budgets, and the selected Avalonia UI stack.

The app opens an existing Fleet root and renders the authoritative board through the existing Fleet core query path. It reuses the SQLite board data and query models instead of maintaining a second copy of board state. The shipped app is intentionally read-only: it has no write actions, mutations, or persistence of its own. One write action, changing a task's priority, is [proposed in the design contract](design/README.md#proposed-task-action-change-priority) and is not implemented.

## Design inputs and review status

The reviewed design contract for the standalone app is recorded in
[`docs/UI-DESIGN-EVIDENCE.md`](UI-DESIGN-EVIDENCE.md), with the shared board and
TUI systems in [`docs/design/README.md`](design/README.md). The app contract
covers the populated eight-lane board at 1440 × 900, active filter plus
read-only task detail modal overlay, last-good board with a missing-file read
error and Refresh recovery, and the OKLCH tokens, type and layout scales,
60/30/10 balance, contrast, targets, navigation, and interaction states.
HTML/CSS mockups and reference screenshots are design inputs, not acceptance
evidence; real-host visual evidence captured from the shipped host path remains
the acceptance proof.

In the reviewed design, all eight canonical lanes stay in one horizontal row,
task detail is a modal overlay, and Refresh retries the read path without
mutating the board. The current implementation in `apps/board-prototype/` is the
active read-only client. It does not implement all reviewed tokens, targets, and
states. It exposes no write actions.

The [proposed priority action](design/README.md#proposed-task-action-change-priority)
is a design proposal and is not implemented; its review status is tracked on the
board. It would add one write, with Refresh for read errors and unconfirmed
writes and Retry for rejected writes.

## Architecture

The solution is split into a framework-neutral owned core and thin host adapters:

- `BoardPrototype.Core` contains the read-only client, ports, projections, and framework-neutral views. It references `OcFleet.Core` and has no UI framework reference.
  - `IBoardSnapshotReadPort` and `IBoardTaskDetailReadPort` are narrow read-only ports. Each exposes a single `Read` operation.
  - `BoardQuerySnapshotReadAdapter` implements the snapshot port over the existing `BoardQueryHandler`, reading status and task listings with archived tasks included (`List(includeArchived: true)`) and projecting them into columns and cards. Each read calls the existing `Status` and `List` queries separately; a write that lands between those two reads can transiently mix counts and cards from different instants until the next refresh tick recomputes the projection from a fresh pair of reads. The app keeps no persisted copy of the projection.
  - `BoardQueryDetailReadAdapter` implements the detail port over `BoardQueryHandler.Show` with reviews and attachments enabled.
  - `BoardReadComposition` is the single composition root. It wires the real SQLite board source, the core query handler, both read adapters, and the board client.
  - `BoardProjection` maps core read models into eight canonical read-only columns: Doing, Ready, Review, Blocked, Backlog, Done, Cancelled, and Archived. The first six columns match the core text and HTML renderers, while Cancelled and Archived follow Done as in the TUI; the in-host GUI stops at Cancelled and does not show Archived. Archived tasks are routed to the Archived lane from the core archive overlay before their stored status is considered, so archived Done and Cancelled tasks appear only in Archived and never duplicate their stored-status lane; unarchived Cancelled tasks appear only in Cancelled. Archived tasks are excluded from the active status counts and summary line, while each lane shows the count of its displayed cards. Projection also maps card metadata, dependencies, blocked reasons, and lease-expired/unmerged warnings. `BoardDetailProjection` maps a task detail into the read-only detail snapshot, including grouped metadata for Task, Timeline, Code, and Tracking (with head, branch, touches, attempts, and remote reference), acceptance/checkpoint/description text, dependencies, children, reviews, verification, attachments, sync metadata, delivery metadata, and recent activity; archived and cancelled task details retain their stored status and history.
  - `BoardSortModel` and `BoardFilter` implement the pure read-only sorting, synced sorting, and filtering behavior shared with the other board surfaces. Default sorting is synchronized last-changed descending with id tie-breaking; choosing Priority defaults to descending (highest numeric priority most urgent), time keys default to descending, and title and size default to ascending. Per-column choices, full sort labels, sort dialog titles, labeled direction hints (`Asc ↑`/`Desc ↓`), link-sort labels (`Link sorts: on`/`Link sorts: off`), direction flips, and grouped detail metadata match the shared terminal and in-host GUI terminology, and cross-surface contract tests compare those semantics with the shared TypeScript UI model. The launch `--sort` option applies a synchronized shared sort choice across every column and validates the same choice keys as the interactive controls. Filtering checks task id, title, owner, and each touch independently and case-insensitively, matching the terminal filter semantics; the list read model does not carry a task's sync reference, which remains visible in the task detail panel. Missing sort values stay last in both directions.
  - `BoardClient` owns presentation state (sort state, filter query, selected detail, last error) and turns every interaction or refresh into a new framework-neutral view. `Refresh` re-reads the board and refreshes or clears selected detail: a successful snapshot read reloads a selected task's detail, clears it when the task disappeared, and clears it when the detail reload fails. When the snapshot read fails, the client keeps the last good board and any selected detail visible with the mapped error, and a later successful refresh reloads the selected detail. Domain `FleetException` messages are shown directly; infrastructure exceptions such as SQLite, I/O, or JSON failures are mapped to a `board_read_failed` error message in the error banner while the last good view remains visible. The banner uses the neutral `Board read failed:` prefix for both snapshot refresh and detail read failures. Out-of-memory failures are not swallowed. Unexpected infrastructure failures during startup or native launch are reported on standard error as `board read failed: ...` with exit code 1 instead of escaping the process entry point.
  - `BoardFileSnapshotReadGuard` and `BoardFileDetailReadGuard` decorate the read adapters with a board-file existence check before every refresh or detail read. They prevent a disappearing board file from reaching the core SQLite `ReadWriteCreate` connection and recreating an empty database; the client keeps the last good view and reports the standard missing-board error instead. A very narrow race remains between the existence check and the core connection open; the guard minimizes that window without changing the core connection mode.
  - `BoardHostController` owns the host policy in measured Core code behind the owned `IBoardHostSurface`, `IBoardHostScheduler`, `IBoardHostTimer`, `IBoardHostEnvironment`, and `IBoardHostDiagnostics` ports: initial attach rendering, fingerprint-based rebuild skipping, wiring all read-only view callbacks to the client, refresh timer lifecycle, ready-file updates, one-time screenshot capture, and the bounded exit timer. A failed screenshot capture or unwritable ready file is reported through the diagnostics port without escaping the host loop; the screenshot attempt stays marked complete so it is not retried on every refresh. Out-of-memory failures still propagate. `SystemBoardHostEnvironment` supplies the process ID and UTC clock, and `SystemBoardHostDiagnostics` writes host failures to its configured text writer, which the native composition root points at standard error.
  - `BoardViewBuilder` maps snapshots and view state into `BoardView` descriptors: heading, status line, footer, toolbar state, full sort labels with labeled direction hints and column sort dialog titles, columns, counts, cards, optional detail panel with grouped Task/Timeline/Code/Tracking metadata (head and touches included, delivery facts kept in the Delivery section), and optional error banner.
  - `BoardViewFingerprint` produces a deterministic view fingerprint so the host controller can skip rebuilding the control tree and skip ready-file rewrites when a refresh produces unchanged content.
  - `BoardHostOptions`, `BoardHostStartup`, `BoardHostEntry`, and `BoardReadyPayload` own command-line parsing, startup composition, entry-point exit codes, and the ready-signal payload. Launch options can seed the initial read-only filter, detail selection, shared sort, refresh interval, screenshot, ready file, and exit timer.
- `BoardPrototype.Avalonia` is the native Avalonia host. `AvaloniaBoardViewAdapter` translates framework-neutral view descriptors into Avalonia controls and wires read-only filter, sort, sync, refresh, detail-open, and detail-close events through owned callbacks. Its lane width fits all eight lanes in the default 1440×900 window while the board scroll viewer keeps horizontal scrolling at narrower window widths, and the column accent palette includes distinct colors for the Cancelled and Archived terminal lanes. `AvaloniaBoardHost.CreateWindow` composes the measured `BoardHostController` with the Avalonia surface and scheduler adapters; `AvaloniaBoardHostSurface` replaces the control tree on view changes and restores the focused control's tag, text caret/selection, and board/detail scroll offsets across rebuilds; `AvaloniaBoardHostScheduler` and `AvaloniaBoardHostTimer` adapt Avalonia's dispatcher timer API to the owned scheduler port. The launch composition is injectable without a native loop: `AvaloniaBoardHost.Run` accepts an owned `DesktopStarter` delegate (`AppBuilder`, arguments, and optional classic desktop lifetime callback) and returns the starter's exit code; `AvaloniaHostLauncher` exposes that delegate as `Start`, with the parameterless constructor passing the Avalonia `ClassicDesktopStyleApplicationLifetimeExtensions.StartWithClassicDesktopLifetime` method group and no forwarding wrapper; `BoardApplicationFactory.Create` is the application factory supplied to `AppBuilder.Configure` as a method group alongside platform detection and the Inter font. `BoardApplication` adds the Fluent theme and dark variant and assigns the board window when a classic desktop lifetime is present.
- `BoardPrototype.Fixture` seeds a deterministic 10-card demo board with synthetic `example-task-*` IDs into a SQLite database using the real board schema and entities. The app never invokes the fixture; it only reads an existing board root.
- `BoardPrototype.Tests` contains state-based unit tests for projections (including terminal-lane routing and sorting/filtering in Cancelled and Archived), sort/filter/model state, view mapping with eight lanes and empty terminal counts, options, ready payload, and fingerprints; state-based headless unit tests for application theme initialization, desktop-lifetime window assignment, null-lifetime completion, the application factory result, terminal-lane headers/counts/cards/empty states, and the eight-lane default-viewport layout; collaboration tests for `BoardClient` (including terminal-lane sort propagation when linked and local sorting when unlinked), `BoardHostController`, host entry, the native launcher's recording starter seam, terminal-card detail callbacks, and the Avalonia host surface/scheduler adapters; contract tests over real temporary SQLite boards for both read adapters (including archived and cancelled terminal tasks and byte-identical detail reads), the composition root, missing-board guards, fixture seeding, and read-only file invariance; default launch-wiring contract coverage that the launcher's `Start` delegate targets the framework `StartWithClassicDesktopLifetime` method with a null target without invoking it; architecture tests for the read-only ports, controller/guard/adapter dependencies, and absence of UI framework references from Core; and deterministic headless render/interaction tests for the Avalonia view adapter and host loop using `Avalonia.Headless`, including sequential typing in the filter box that proves focus and caret survive each render.
- `scripts/launch-check.sh` is the true external-boundary integration check. It builds the solution, seeds temporary boards, launches the real native window in default and filtered/detail states, validates ready-signal payloads (eight lanes, ten cards in the default state) and clean exits, decodes both PNG screenshots, and asserts dimensions, antialiased color count, background/panel/card/text palettes, all eight column accent pixels including the Cancelled and Archived terminal lanes in the default capture, warning palette pixels, and that the two rendered states differ. It also launches a short-refresh native window, verifies that an unchanged board leaves the ready payload untouched (fingerprint skip), mutates the real board and observes the refreshed 9-card ready state, then removes the board file and observes the missing-board error state with the last good board preserved and no recreated database file. It only runs inside the disposable VM runner: a host invocation is refused by the shared isolation guard before any build or window process starts. When an evidence directory is passed, it updates each file only when its bytes differ from the generated artifact, so repeated runs on the same guest leave existing evidence files unchanged; those files are local run artifacts and are never tracked, and new runs direct evidence to board/task attachments or ignored artifact output rather than committed files.
- `apps/board-prototype/scripts/measure.sh` publishes Release artifacts, launches the native window, samples startup, settled idle and 1 Hz refresh resource use, and writes footprint and runtime measurements. It also runs only inside the disposable VM runner; the same isolation guard refuses a host invocation before publishing or sampling. The host-RID publish restores store their generated NuGet lock file in each project's ignored `obj/` directory, so the tracked portable lock files stay unchanged and the publish step leaves the worktree clean.
- `scripts/package.sh` builds versioned self-contained release archives for macOS, Linux, and Windows runtime identifiers from the locked solution, normalizes archive metadata, writes a manifest and SHA-256 checksum file, verifies archives against them, and can smoke-launch the packaged host artifact. A smoke launch is a real UI launch, so it is refused on the host and only runs inside the disposable VM runner. `tests/OcFleet.VmRunner.Tests` contains fake-port and contract tests for version validation, runtime identifier mapping, deterministic tar/zip normalization, safe extraction, manifest generation, checksum verification, and the smoke launch isolation guard.

## Read-only storage behavior and schema dependency

The client exposes only read ports and never calls a write path, command handler, or persistence API directly. Opening a board root delegates to the existing core `SqliteBoardSource`/`SqliteBoardStore` read path:

- The core open path depends on the current board schema and performs its idempotent schema reconciliation (`CREATE TABLE IF NOT EXISTS "attachments"` and `CREATE INDEX IF NOT EXISTS "idx_attachments_task"`) when the schema is behind. This dependency is owned by `OcFleet.Core`; the app does not add schema writes or tables of its own. On a current-schema board, loading and detail reads leave every board file byte-identical; on an older board missing the `attachments` table, the core reconciliation runs before reads. Both behaviors are pinned by contract tests.
- Opening a root with no board throws the core `not_initialized` error before creating a directory or database. A contract test verifies that an empty root remains unchanged.
- If the board file disappears while the app is running, the read guards throw the same missing-board domain error before the core SQLite connection opens. Refresh keeps the last good board visible, shows the error, and leaves the filesystem without a recreated empty database; detail reads fail without stale detail. Contract tests and the native launch check cover both refresh and detail behavior.
- A missing task detail read throws the core task error and leaves board files unchanged. `BoardClient` catches that domain failure, clears any stale detail, and shows the error state instead of stale metadata.
- Infrastructure exceptions from reads (for example SQLite, I/O, or JSON failures) are mapped to a clear `board read failed: ...` error state with the last good board preserved, and stale detail is cleared if its reload fails. The underlying core SQLite connection keeps its 30-second busy timeout, so a blocked database can delay the refresh tick before the mapped error appears.
- The snapshot projection reads the status summary and the task listing through separate core queries on each tick, as described under Architecture. This tick-level eventual consistency is intentional for the read-only client: the next refresh recomputes both from one fresh status read and one fresh list read, and the app never writes a second copy of the board.

## Coverage scope

The app test suite uses `coverlet.collector` with the `XPlat Code Coverage` collector and `apps/board-prototype/coverlet.runsettings`. The runsettings measures `BoardPrototype.Core`, `BoardPrototype`, and `BoardFixture`, and excludes only the test assembly itself. The view adapter, host surface and scheduler adapters, window creation adapter, launch composition seams, host controller, options, startup, entry point, ready payload, client, sort/filter model, projections, fixture, and view mapping are all measured at 100% line, branch, and method coverage. Headless tests cover controller-driven rebuild skipping, timer/post wiring, screenshot capture, focus/caret/selection restoration, scroll restoration, redundant filter change suppression, sequential filter typing through the real headless host loop, application theme initialization, desktop-lifetime window assignment, null-lifetime completion, and the application factory result; host-controller tests cover the controller policy through owned ports, including ready-file and screenshot failure containment and out-of-memory propagation; launcher collaboration tests cover the arguments, null lifetime callback, builder application type, platform initializers, and exit code passed through the owned starter delegate, plus the default framework method-group wiring.

There are no `[ExcludeFromCodeCoverage]` attributes or other coverage exclusions on hand-written code. The native launch path enters Avalonia's message loop, so it is verified at the real external boundary: run `bash scripts/oc-fleet-vm.sh check` to validate the selected-VM allowlist policy, then `bash scripts/oc-fleet-vm.sh run --suite board` to execute the launch check, measurement, and packaged smoke launch inside the disposable VM. Headless tests alone do not substitute for that VM launch check. The test assembly is excluded by the runsettings filter only.

The repository coverage checker is the C# VM tool's `coverage` command. It requires the expected package set to include every core, board, and VM runner assembly (`OcFleet.VmRunner`, `OcFleet.Core`, `OcFleet.Diagnostics`, `fleetctl`, `fleetd`, `oc-fleet-engine`, `BoardPrototype.Core`, `BoardPrototype`, `BoardFixture`) and enforces 100% line/branch/method coverage for every included class and method. Its tests in `tests/OcFleet.VmRunner.Tests` cover full reports, missing package failures, below-100 line/branch/method failures, and generated-code handling. The checker skips only generated EF compiled models (`CompiledModels` directory segment) and source-generator `obj/` output; hand-written code has no exclusions.

## Build, test, format, launch, and measure

Run these commands from the repository root. The solution uses locked restore files.

```sh
dotnet restore apps/board-prototype/BoardPrototype.slnx --locked-mode
dotnet build apps/board-prototype/BoardPrototype.slnx -c Release --no-restore
dotnet test apps/board-prototype/BoardPrototype.Tests/BoardPrototype.Tests.csproj -c Release --no-build
dotnet format apps/board-prototype/BoardPrototype.slnx --verify-no-changes --no-restore
bash scripts/oc-fleet-vm.sh check
bash scripts/oc-fleet-vm.sh run --suite board
```

The first four commands are host-safe build, test, and format checks. The real window checks run only inside the disposable selected VM: `check` validates the local allowlist policy without starting a VM, and `run --suite board` executes the guarded launch check, measurement, and packaged smoke launch in the guest, then copies their evidence back under `artifacts/ui-vm/<run-id>/artifacts/board-prototype`. Running any of the three launch paths directly on the host exits nonzero with a clear isolation error before a build, fixture seed, measurement sample, or native window process starts.

The launch check accepts an optional `--evidence-dir <dir>` to write the two screenshots and normalized deterministic ready evidence, updating each file only when its bytes differ. The measurement command writes the raw measurement JSON to the requested path, clears stale outputs, publishes framework-dependent and self-contained outputs under the configured `BOARD_PROTOTYPE_ARTIFACTS` root (default `apps/board-prototype/artifacts`), leaves those publish trees in place for evidence collection, and isolates host-RID restore lock files under ignored `obj/` directories. Control-tree rebuilds preserve filter focus/caret/selection and board/detail scroll offsets; the active native window uses the measured host controller.

The real window is not launched from the host for development. Seed and inspect the board through the headless tests, or use `--suite board` in the disposable VM runner for a real rendered window. The app also accepts a board root directly when `--root` is omitted by using the current directory; that option applies to a packaged release or to the guest-launched executable.

The host accepts:

- `--root <dir>`: fleet root to open; defaults to the current directory.
- `--refresh-ms <ms>`: positive refresh interval; defaults to 3000 ms.
- `--filter <query>`: initial read-only card filter.
- `--detail <task-id>`: initial selected task detail.
- `--sort <choice>`: initial synchronized shared sort choice applied across all columns; accepted choices are `default`, `priority`, `created`, `updated`, `completed`, `started`, `title`, and `size`. Priority and time keys default to descending; title and size default to ascending. `--sort-direction <asc|desc>` overrides the choice's default direction and requires `--sort`.
- `--ready-file <path>`: write a runtime ready-signal JSON payload with board shape, filter/detail/sync/error state, process ID, timestamp, and screenshot name; changed view renders rewrite the payload, while unchanged refresh ticks leave it untouched.
- `--screenshot <png>`: capture a PNG of the first rendered window frame.
- `--exit-after-ms <ms>`: close the window after a bounded interval for launch and measurement checks.

Generated launch and measurement evidence is local run output and is never
tracked. New runs direct evidence to board/task attachments or ignored artifact
output; the guarded VM runner collects it under ignored `artifacts/` paths (for
example `artifacts/board-prototype/evidence/` and
`artifacts/board-prototype/measurements.json`):

- `board-prototype.png` is the default full-board screenshot rendered by the running native app.
- `board-prototype-detail.png` is the filtered task-detail screenshot rendered by the running native app.
- `ready.json` is normalized deterministic launch-check evidence with the board name, default column/card counts, sync state, and screenshot references. The runtime ready payload still carries process ID and timestamp in the temporary run directory; the launch check validates those fields before writing this stable file.
- `measurements.json` contains the raw startup, idle, active-refresh, and footprint measurements for this host.

To run the app tests through the repository's 100% coverage checker, collect the core and app coverage reports into the same `artifacts/coverage` directory, then run the checker:

```sh
dotnet restore OcFleet.slnx --locked-mode
dotnet restore apps/board-prototype/BoardPrototype.slnx --locked-mode
dotnet build OcFleet.slnx -c Release --no-restore
dotnet build apps/board-prototype/BoardPrototype.slnx -c Release --no-restore
rm -rf artifacts/coverage
dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-build \
  --collect:"XPlat Code Coverage" \
  --settings tests/OcFleet.Tests/coverlet.runsettings \
  --results-directory artifacts/coverage
dotnet test tests/OcFleet.VmRunner.Tests/OcFleet.VmRunner.Tests.csproj -c Release --no-build \
  --collect:"XPlat Code Coverage" \
  --settings tests/OcFleet.VmRunner.Tests/coverlet.runsettings \
  --results-directory artifacts/coverage
dotnet test apps/board-prototype/BoardPrototype.Tests/BoardPrototype.Tests.csproj -c Release --no-build \
  --collect:"XPlat Code Coverage" \
  --settings apps/board-prototype/coverlet.runsettings \
  --results-directory artifacts/coverage
bash scripts/oc-fleet-vm.sh coverage artifacts/coverage
```

The checker requires every expected core, app, and VM runner package to be present, so all test reports must be in `artifacts/coverage`. The checker's own tests run with:

```sh
dotnet test tests/OcFleet.VmRunner.Tests/OcFleet.VmRunner.Tests.csproj -c Release --filter "FullyQualifiedName~CoverageTests"
```

## Packaging, installation, and usage

### Packaging prerequisites and commands

Packaging runs on a checkout with the locked solution and requires:

- .NET SDK 11 (the version pinned in `global.json`)
- git, for the default archive timestamp and manifest commit metadata

The packaged app is self-contained: the published bundle includes the .NET runtime and native Avalonia, Skia, HarfBuzz, and SQLite libraries, so a machine that only installs a release archive does not need the .NET SDK or a shared .NET runtime.

Build versioned artifacts for every supported target from the repository root:

```sh
bash apps/board-prototype/scripts/package.sh --output-dir artifacts/board-app
```

`./apps/board-prototype/scripts/package.sh` is an equivalent thin wrapper. By default the version is read from `plugin/package.json`; pass `--version <version>` to override it and `--rids <comma-separated-ids>` to build a subset. The default targets are:

| Runtime ID | Platform | Architecture | Archive |
| --- | --- | --- | --- |
| `osx-arm64` | macOS | arm64 | `.tar.gz` |
| `osx-x64` | macOS | x64 | `.tar.gz` |
| `linux-arm64` | Linux | arm64 | `.tar.gz` |
| `linux-x64` | Linux | x64 | `.tar.gz` |
| `win-x64` | Windows | x64 | `.zip` |

Each archive is named `oc-fleet-board-<version>-<runtime-id>` with the platform extension and contains a single top-level directory of the same name. Archives are produced from a `Release`, self-contained publish of `BoardPrototype.Avalonia`. The script first restores `apps/board-prototype/BoardPrototype.slnx` with `--locked-mode`; runtime-specific publish restores write their generated lock file under each project's ignored `obj/` directory (`-p:NuGetLockFilePath=obj/packages.lock.json`) so tracked portable lock files stay unchanged, matching the measurement script. Builds set `ContinuousIntegrationBuild=true` and `Deterministic=true`; archive entries are sorted and use normalized permissions, `uid`/`gid` 0, and a fixed timestamp (the HEAD commit time unless `--source-date-epoch` or `SOURCE_DATE_EPOCH` is set); and zip entries use a fixed 1980 timestamp. Repeated builds of the same commit on the same toolchain produce byte-identical archives, manifest, and checksum file.

The script writes two metadata files beside the archives:

- `oc-fleet-board-<version>-manifest.json`: schema version, app name, release version, commit when available (with a `-dirty` suffix when the source tree has uncommitted tracked changes), build configuration, and for each artifact its runtime identifier, platform, architecture, format, filename, size in bytes, and SHA-256 digest.
- `oc-fleet-board-<version>-SHA256SUMS`: `sha256sum`-compatible lines for every artifact.

Verify artifacts against the manifest and checksum file (or run the same check after a build):

```sh
bash apps/board-prototype/scripts/package.sh --verify --output-dir artifacts/board-app
```

The release workflow runs the C# packaging tests, packages all five targets when a `v<version>` tag is pushed (the tag must match `plugin/package.json`), verifies the manifest and checksums, and attaches the archives, manifest, and checksum file to the GitHub release alongside the plugin and engine artifacts. CI runs the packaging unit tests and builds and verifies the Linux host artifact on Ubuntu. Code signing is not configured.

A packaged smoke launch starts the native window, so it runs only inside the disposable VM runner. The board suite performs it with the guest's own runtime identifier:

```sh
bash scripts/oc-fleet-vm.sh run --suite board
```

Behind that suite, the guest runs:

```sh
bash apps/board-prototype/scripts/package.sh \
  --rids host --smoke --output-dir artifacts/board-prototype/package
```

`--rids host` resolves to the runtime identifier of the machine running the command, so the suite smoke-launches the guest's own artifact without hardcoding the guest platform. A host invocation of `bash apps/board-prototype/scripts/package.sh --smoke` exits nonzero with the isolation error before any package output is written.

The smoke launch restores and builds the fixture from locked dependencies, runs it to seed a demo board, extracts the host archive into a temporary directory, checks the extracted contents and permissions, launches the packaged executable with `--ready-file`, `--screenshot`, and `--exit-after-ms 900`, and asserts the ready payload (8 columns, 10 cards, no error), a valid PNG screenshot, and a clean exit. Every build and `--verify` run checks each target archive's presence, byte size, and SHA-256 digest against the manifest and checksum file. Archive contents and permissions are extracted and checked only for the current host artifact during `--smoke`; the Linux packaged smoke launch and native board suite are verified in the Linux arm64 VM guest. Windows archive contents and native launches require a Windows host or guest, which this repository's runner does not provision, so Windows runtime behavior is not claimed from a macOS or Linux guest.

### Installing and running a release

Prerequisites for a packaged release:

- macOS, Linux, or Windows on an architecture from the runtime identifier table above.
- An existing Fleet root directory containing a board (typically `<project>/.fleet/board.sqlite3`). The app is read-only and does not initialize a board; to try a temporary demo root, build and seed one from source with the fixture as shown under Build, test, format, launch, and measure.
- A desktop session: macOS uses its native window server, Linux needs an X11 or Wayland session with desktop fonts, and Windows runs as a desktop application. No .NET runtime is required because the artifacts are self-contained.
- Release artifacts are unsigned: macOS Gatekeeper may require right-clicking the binary and choosing Open (or clearing the quarantine attribute), and Windows SmartScreen may show a warning. No installer, code signing, or auto-update mechanism is included.

Extract and run on macOS or Linux:

```sh
tar -xzf oc-fleet-board-<version>-osx-arm64.tar.gz
./oc-fleet-board-<version>-osx-arm64/BoardPrototype --root /path/to/fleet-root
```

Use the matching runtime identifier filename (`osx-x64`, `linux-x64`, or `linux-arm64`) and the executable inside that directory. On Windows PowerShell:

```powershell
Expand-Archive .\oc-fleet-board-<version>-win-x64.zip .
.\oc-fleet-board-<version>-win-x64\BoardPrototype.exe --root C:\path\to\fleet-root
```

When `--root` is omitted the app opens the current directory. Launch options in the build section above (`--refresh-ms`, `--filter`, `--detail`, `--sort`, `--sort-direction`, `--ready-file`, `--screenshot`, `--exit-after-ms`) work the same way for a packaged executable.

The packaged app has the same read-only scope as the source build: eight read-only lanes including the Cancelled and Archived terminal lanes, cards, counts, filtering, sorting/synced sorting, task detail, safe refresh, and bounded resource use. It opens the authoritative SQLite board through the core read path, keeps no copy of board state, and has no write actions or mutations. Measured performance budgets remain the ones recorded under Measured performance and budgets below.

## Measured performance and budgets

The figures below come from a VM run at source commit
`32bd5fd034efe24d0bf58175d3e6df8798068b34` inside the Linux arm64 VM guest
(Ubuntu 26.04 LTS, kernel 7.0.0.48). Rerunning
`apps/board-prototype/scripts/measure.sh <output-path>` takes new measurements
and writes the measurement JSON to the given output path. The run used the
Release, framework-dependent native host and the 10-card, eight-column demo
fixture (six populated lanes and two empty terminal lanes). The guest ran in an Xwayland desktop session with no ambient GC environment variables; the app's shipped `runtimeconfig.template.json` sets `System.GC.ConserveMemory=2` so transient allocations from each board refresh are returned promptly, and the measurement tool rejects any ambient `DOTNET_GCConserveMemory` override and validates the published runtime settings before sampling. Startup is measured from process launch until the first rendered frame signals ready over five runs; the first run in the clean guest was cold (6.19 s), while the four subsequent runs took 1.16–1.46 s. Idle uses the default 3000 ms refresh interval over 15 samples after a 0.7-second settle period. Active refresh uses a 1000 ms interval over the same sampling window; each tick re-reads the board, and unchanged content skips rebuilding the control tree and rewriting the ready payload through the view fingerprint.

| Metric | Measured | Published budget |
| --- | --- | --- |
| Startup, 5 runs | median 1.16 s (range 1.16–6.19 s, cold first run) | median ≤ 2.0 s |
| Idle memory, 15 samples at 3 s refresh | 245.0 MiB median, 249.1 MiB peak RSS | median and peak ≤ 250 MiB |
| Idle CPU | 5.72% average, 31.4% `ps` median, 54.0% `ps` peak | average ≤ 8% |
| Active refresh memory, 15 samples at 1 Hz | 250.8 MiB median, 251.7 MiB peak RSS | median and peak ≤ 260 MiB |
| Active refresh CPU, 1 Hz | 18.58% average, 41.6% `ps` median, 54.9% `ps` peak | average ≤ 20% |
| Framework-dependent artifact | 32.6 MiB across 51 files, requires shared .NET runtime | ≤ 45 MiB |
| Self-contained artifact | 119.2 MiB across 247 files | ≤ 140 MiB |

The framework-dependent footprint is dominated by `libSkiaSharp.so` (10.35 MiB), EF Core assemblies, `libHarfBuzzSharp.so`, Avalonia assemblies, Inter font data, and SQLite. The self-contained footprint adds the .NET runtime and framework assemblies. The packaged release archives compress the self-contained publish output; the self-contained footprint budget above applies to the extracted contents. The `ps` `%cpu` figures are process-lifetime averages that include startup, not per-refresh bursts; the budgeted CPU metric is the sampled-interval average. The memory setting is shipped with the app: `BoardPrototype.Avalonia/runtimeconfig.template.json` sets `System.GC.ConserveMemory` to `2`, which the SDK merges into the published `runtimeconfig.json`; the measurement tool rejects an ambient `DOTNET_GCConserveMemory` override and validates the published setting before sampling. Measurements are specific to the recorded guest and fixture, so macOS and Windows should be re-measured on their target hosts before relying on these ceilings there.

## NativeAOT and trimming

A NativeAOT publish of the solution is still blocked during analysis of `OcFleet.Core` under warnings-as-errors. The failures are `IL2026`/`IL3050` trim/AOT warnings in core files using EF Core `DbContextOptions`/model APIs and reflection-based `System.Text.Json` serialization. Compilation does not reach the Avalonia UI layer, so this is a shared core composition constraint rather than evidence that the Avalonia host cannot compile with NativeAOT. Normal framework-dependent and self-contained publishing succeed; trimming and NativeAOT remain unverified and would require core trim annotations, JSON source generation, and an AOT-safe read path for the SQLite board.

## Stack selection

The implemented app uses **Avalonia**, a mature MIT-licensed native .NET UI stack with native desktop backends for macOS, Windows, and Linux, Skia-rendered controls, Fluent theming, and a clean adapter seam that keeps UI APIs out of the framework-neutral Core project. Avalonia was preferred over alternatives such as AwAUI and Uno Platform because its desktop packages and project templates are aligned, its widget and accessibility foundation is established, and its MIT-licensed Skia backend runs natively on all three desktop targets; AwAUI's widget and accessibility maturity was unverified, and Uno Platform's stable WinUI and desktop host package versions were not aligned when evaluated. The current client uses Avalonia 12.1.2; its eight-lane fixture has verified native Linux guest launch, rendering, interaction, measurement, and packaged smoke launch, while the earlier six-lane fixture was verified locally on macOS. Distribution packaging for macOS, Windows, and Linux is provided by the packaging script and release workflow described above; Windows native launch and packaged smoke require a Windows host or guest because the VM runner provisions macOS and Linux guests only. Code signing is not configured, and accessibility is not verified.

The app deliberately stops at read-only board viewing: columns, cards, counts, filtering, sorting/synced sorting, task detail, safe refresh, and bounded resource use. Board actions (including the proposed priority change), sync editing, full TUI parity, code signing, and accessibility verification remain outside the shipped app.
