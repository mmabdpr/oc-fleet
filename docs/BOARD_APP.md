# Fleet Board Desktop App

The standalone Fleet board app is a native desktop client for macOS, Windows, and Linux. This document describes the current read-only board client in `apps/board-prototype/`, its architecture, build/run/test workflow, read-only storage behavior, measured performance budgets, and the selected Avalonia UI stack.

The app opens an existing Fleet root and renders the authoritative board through the existing Fleet core query path. It reuses the SQLite board data and query models instead of maintaining a second copy of board state. This slice is intentionally read-only: it has no write actions, mutations, or persistence of its own.

## Architecture

The solution is split into a framework-neutral owned core and thin host adapters:

- `BoardPrototype.Core` contains the read-only client, ports, projections, and framework-neutral views. It references `OcFleet.Core` and has no UI framework reference.
  - `IBoardSnapshotReadPort` and `IBoardTaskDetailReadPort` are narrow read-only ports. Each exposes a single `Read` operation.
  - `BoardQuerySnapshotReadAdapter` implements the snapshot port over the existing `BoardQueryHandler`, reading status and task lists and projecting them into columns and cards. Each read calls the existing `Status` and `List` queries separately; a write that lands between those two reads can transiently mix counts and cards from different instants until the next refresh tick recomputes the projection from a fresh pair of reads. The app keeps no persisted copy of the projection.
  - `BoardQueryDetailReadAdapter` implements the detail port over `BoardQueryHandler.Show` with reviews and attachments enabled.
  - `BoardReadComposition` is the single composition root. It wires the real SQLite board source, the core query handler, both read adapters, and the board client.
  - `BoardProjection` maps core read models into six canonical read-only columns in the same order and with the same labels and summary line as the core text and HTML board renderers: Doing, Ready, Review, Blocked, Backlog, and Done. This read-only slice intentionally omits Cancelled and Archived tasks from its columns and counts; the terminal board and in-host GUI additionally render a Cancelled lane and an Archived lane, so that is a documented parity delta for the standalone app. Projection also maps card metadata, dependencies, blocked reasons, and lease-expired/unmerged warnings. `BoardDetailProjection` maps a task detail into the read-only detail snapshot, including grouped metadata for Task, Timeline, Code, and Tracking (with head, branch, touches, attempts, and remote reference), acceptance/checkpoint/description text, dependencies, children, reviews, verification, attachments, sync metadata, delivery metadata, and recent activity.
  - `BoardSortModel` and `BoardFilter` implement the pure read-only sorting, synced sorting, and filtering behavior shared with the other board surfaces. Default sorting is synchronized last-changed descending with id tie-breaking; per-column choices, full sort labels, sort dialog titles, labeled direction hints (`Asc ↑`/`Desc ↓`), link-sort labels (`Link sorts: on`/`Link sorts: off`), direction flips, and grouped detail metadata match the shared terminal and in-host GUI terminology, and cross-surface contract tests compare those semantics with the shared TypeScript UI model. The launch `--sort` option applies a synchronized shared sort choice across every column and validates the same choice keys as the interactive controls. Filtering checks task id, title, owner, and each touch independently and case-insensitively, matching the terminal filter semantics; the list read model does not carry a task's sync reference, which remains visible in the task detail panel. Missing sort values stay last in both directions.
  - `BoardClient` owns presentation state (sort state, filter query, selected detail, last error) and turns every interaction or refresh into a new framework-neutral view. `Refresh` re-reads the board and refreshes or clears selected detail: a successful snapshot read reloads a selected task's detail, clears it when the task disappeared, and clears it when the detail reload fails. When the snapshot read fails, the client keeps the last good board and any selected detail visible with the mapped error, and a later successful refresh reloads the selected detail. Domain `FleetException` messages are shown directly; infrastructure exceptions such as SQLite, I/O, or JSON failures are mapped to a `board_read_failed` error message in the error banner while the last good view remains visible. The banner uses the neutral `Board read failed:` prefix for both snapshot refresh and detail read failures. Out-of-memory failures are not swallowed. Unexpected infrastructure failures during startup or native launch are reported on standard error as `board read failed: ...` with exit code 1 instead of escaping the process entry point.
  - `BoardFileSnapshotReadGuard` and `BoardFileDetailReadGuard` decorate the read adapters with a board-file existence check before every refresh or detail read. They prevent a disappearing board file from reaching the core SQLite `ReadWriteCreate` connection and recreating an empty database; the client keeps the last good view and reports the standard missing-board error instead. A very narrow race remains between the existence check and the core connection open; the guard minimizes that window without changing the core connection mode.
  - `BoardHostController` owns the host policy in measured Core code behind the owned `IBoardHostSurface`, `IBoardHostScheduler`, `IBoardHostTimer`, `IBoardHostEnvironment`, and `IBoardHostDiagnostics` ports: initial attach rendering, fingerprint-based rebuild skipping, wiring all read-only view callbacks to the client, refresh timer lifecycle, ready-file updates, one-time screenshot capture, and the bounded exit timer. A failed screenshot capture or unwritable ready file is reported through the diagnostics port without escaping the host loop; the screenshot attempt stays marked complete so it is not retried on every refresh. Out-of-memory failures still propagate. `SystemBoardHostEnvironment` supplies the process ID and UTC clock, and `SystemBoardHostDiagnostics` writes host failures to its configured text writer, which the native composition root points at standard error.
  - `BoardViewBuilder` maps snapshots and view state into `BoardView` descriptors: heading, status line, footer, toolbar state, full sort labels with labeled direction hints and column sort dialog titles, columns, counts, cards, optional detail panel with grouped Task/Timeline/Code/Tracking metadata (head and touches included, delivery facts kept in the Delivery section), and optional error banner.
  - `BoardViewFingerprint` produces a deterministic view fingerprint so the host controller can skip rebuilding the control tree and skip ready-file rewrites when a refresh produces unchanged content.
  - `BoardHostOptions`, `BoardHostStartup`, `BoardHostEntry`, and `BoardReadyPayload` own command-line parsing, startup composition, entry-point exit codes, and the ready-signal payload. Launch options can seed the initial read-only filter, detail selection, shared sort, refresh interval, screenshot, ready file, and exit timer.
- `BoardPrototype.Avalonia` is the native Avalonia host. `AvaloniaBoardViewAdapter` translates framework-neutral view descriptors into Avalonia controls and wires read-only filter, sort, sync, refresh, detail-open, and detail-close events through owned callbacks. `AvaloniaBoardHost.CreateWindow` composes the measured `BoardHostController` with the Avalonia surface and scheduler adapters; `AvaloniaBoardHostSurface` replaces the control tree on view changes and restores the focused control's tag, text caret/selection, and board/detail scroll offsets across rebuilds; `AvaloniaBoardHostScheduler` and `AvaloniaBoardHostTimer` adapt Avalonia's dispatcher timer API to the owned scheduler port. Only the unavoidable native launch calls are excluded: the `AvaloniaBoardHost.Run` method (Avalonia `AppBuilder` and desktop lifetime loop), `AvaloniaHostLauncher` (launch handoff), and `BoardApplication` (Avalonia `Application` theme/lifetime entry).
- `BoardPrototype.Fixture` seeds a deterministic 10-card demo board with synthetic `example-task-*` IDs into a SQLite database using the real board schema and entities. The app never invokes the fixture; it only reads an existing board root.
- `BoardPrototype.Tests` contains state-based unit tests for projections, sort/filter/model state, view mapping, options, ready payload, and fingerprints; collaboration tests for `BoardClient`, `BoardHostController`, host entry, and the Avalonia host surface/scheduler adapters through owned ports; contract tests over real temporary SQLite boards for both read adapters, the composition root, missing-board guards, fixture seeding, and read-only file invariance; architecture tests for the read-only ports, controller/guard/adapter dependencies, and absence of UI framework references from Core; and deterministic headless render/interaction tests for the Avalonia view adapter and host loop using `Avalonia.Headless`, including sequential typing in the filter box that proves focus and caret survive each render.
- `scripts/launch-check.sh` is the true external-boundary integration check. It builds the solution, seeds temporary boards, launches the real native window in default and filtered/detail states, validates ready-signal payloads and clean exits, decodes both PNG screenshots, and asserts dimensions, antialiased color count, background/panel/card/text palettes, column accent pixels, warning palette pixels, and that the two rendered states differ. It also launches a short-refresh native window, verifies that an unchanged board leaves the ready payload untouched (fingerprint skip), mutates the real board and observes the refreshed 9-card ready state, then removes the board file and observes the missing-board error state with the last good board preserved and no recreated database file. When an evidence directory is passed, it updates each file only when its bytes differ from the generated artifact, so repeated runs on the same host leave committed evidence unchanged.
- `scripts/measure.sh` and `scripts/measure.py` publish Release artifacts, launch the native host, sample startup, settled idle and 1 Hz refresh resource use, and write footprint and runtime measurements. The host-RID publish restores store their generated NuGet lock file in each project's ignored `obj/` directory, so the tracked portable lock files stay unchanged and the publish step leaves the worktree clean.

## Read-only storage behavior and schema dependency

The client exposes only read ports and never calls a write path, command handler, or persistence API directly. Opening a board root delegates to the existing core `SqliteBoardSource`/`SqliteBoardStore` read path:

- The core open path depends on the current board schema and performs its idempotent schema reconciliation (`CREATE TABLE IF NOT EXISTS "attachments"` and `CREATE INDEX IF NOT EXISTS "idx_attachments_task"`) when the schema is behind. This dependency is owned by `OcFleet.Core`; the app does not add schema writes or tables of its own. On a current-schema board, loading and detail reads leave every board file byte-identical; on an older board missing the `attachments` table, the core reconciliation runs before reads. Both behaviors are pinned by contract tests.
- Opening a root with no board throws the core `not_initialized` error before creating a directory or database. A contract test verifies that an empty root remains unchanged.
- If the board file disappears while the app is running, the read guards throw the same missing-board domain error before the core SQLite connection opens. Refresh keeps the last good board visible, shows the error, and leaves the filesystem without a recreated empty database; detail reads fail without stale detail. Contract tests and the native launch check cover both refresh and detail behavior.
- A missing task detail read throws the core task error and leaves board files unchanged. `BoardClient` catches that domain failure, clears any stale detail, and shows the error state instead of stale metadata.
- Infrastructure exceptions from reads (for example SQLite, I/O, or JSON failures) are mapped to a clear `board read failed: ...` error state with the last good board preserved, and stale detail is cleared if its reload fails. The underlying core SQLite connection keeps its 30-second busy timeout, so a blocked database can delay the refresh tick before the mapped error appears.
- The snapshot projection reads the status summary and the task list through separate core queries on each tick, as described under Architecture. This tick-level eventual consistency is intentional for the read-only client: the next refresh recomputes both from one fresh status read and one fresh list read, and the app never writes a second copy of the board.

## Coverage scope and exclusions

The app test suite uses `coverlet.collector` with the `XPlat Code Coverage` collector and `apps/board-prototype/coverlet.runsettings`. The runsettings measures `BoardPrototype.Core`, `BoardPrototype`, and `BoardFixture`, and excludes only the test assembly itself. The view adapter, host surface and scheduler adapters, window creation adapter, host controller, options, startup, entry point, ready payload, client, sort/filter model, projections, fixture, and view mapping are all measured at 100% line, branch, and method coverage. Headless tests cover controller-driven rebuild skipping, timer/post wiring, screenshot capture, focus/caret/selection restoration, scroll restoration, redundant filter change suppression, and sequential filter typing through the real headless host loop; host-controller tests cover the controller policy through owned ports, including ready-file and screenshot failure containment and out-of-memory propagation.

`[ExcludeFromCodeCoverage]` is limited to unavoidable native platform entry points: the `AvaloniaBoardHost.Run` method (the Avalonia `AppBuilder` configuration and `StartWithClassicDesktopLifetime` loop), `AvaloniaHostLauncher` (the native launch handoff), and `BoardApplication` (the Avalonia `Application` theme/lifetime entry). The measured `AvaloniaBoardHost.CreateWindow`, surface adapter, scheduler adapter, and timer adapter are covered headless; the real launch check exercises the excluded native lifetime and launch path at the external boundary. The test assembly is excluded by the runsettings filter. No hand-written Core, Fixture, view-adapter, controller, or host-adapter logic is excluded.

The repository coverage checker `scripts/check_dotnet_coverage.py` requires the expected package set to include both core assemblies and the app assemblies (`BoardPrototype.Core`, `BoardPrototype`, `BoardFixture`) and enforces 100% line/branch/method coverage for every included class and method. Its unit tests include checks for full reports, missing package failures (including an app assembly), below-100 line/branch/method failures, and generated-code handling. The checker skips only generated EF compiled models (`CompiledModels` directory segment) and source-generator `obj/` output; hand-written code has no exclusions.

## Build, test, format, launch, and measure

Run these commands from the repository root. The solution uses locked restore files.

```sh
dotnet restore apps/board-prototype/BoardPrototype.slnx --locked-mode
dotnet build apps/board-prototype/BoardPrototype.slnx -c Release --no-restore
dotnet test apps/board-prototype/BoardPrototype.Tests/BoardPrototype.Tests.csproj -c Release --no-build
dotnet format apps/board-prototype/BoardPrototype.slnx --verify-no-changes --no-restore
./apps/board-prototype/scripts/launch-check.sh
./apps/board-prototype/scripts/measure.sh artifacts/measurements.json
```

The launch check accepts an optional `--evidence-dir <dir>` to write the two screenshots and normalized deterministic ready evidence, updating each file only when its bytes differ. The measurement command writes the raw measurement JSON to the requested path and isolates host-RID restore lock files under ignored `obj/` directories. Control-tree rebuilds preserve filter focus/caret/selection and board/detail scroll offsets; the active native window uses the measured host controller.

To run the window interactively, seed a temporary demo board root with the fixture, then launch the native executable with `--root` pointing at it. The app also accepts a board root directly when `--root` is omitted by using the current directory.

```sh
dotnet run --project apps/board-prototype/BoardPrototype.Fixture/BoardPrototype.Fixture.csproj -c Release -- --root /path/to/demo-root
dotnet run --project apps/board-prototype/BoardPrototype.Avalonia/BoardPrototype.Avalonia.csproj -c Release -- --root /path/to/demo-root
```

The host accepts:

- `--root <dir>`: fleet root to open; defaults to the current directory.
- `--refresh-ms <ms>`: positive refresh interval; defaults to 3000 ms.
- `--filter <query>`: initial read-only card filter.
- `--detail <task-id>`: initial selected task detail.
- `--sort <choice>`: initial synchronized shared sort choice applied across all columns; accepted choices are `default`, `priority`, `created`, `updated`, `completed`, `started`, `title`, and `size`. `--sort-direction <asc|desc>` overrides the choice's default direction and requires `--sort`.
- `--ready-file <path>`: write a runtime ready-signal JSON payload with board shape, filter/detail/sync/error state, process ID, timestamp, and screenshot name; changed view renders rewrite the payload, while unchanged refresh ticks leave it untouched.
- `--screenshot <png>`: capture a PNG of the first rendered window frame.
- `--exit-after-ms <ms>`: close the window after a bounded interval for launch and measurement checks.

Committed evidence lives in `apps/board-prototype/evidence/`:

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
  --results-directory artifacts/coverage
dotnet test apps/board-prototype/BoardPrototype.Tests/BoardPrototype.Tests.csproj -c Release --no-build \
  --collect:"XPlat Code Coverage" \
  --settings apps/board-prototype/coverlet.runsettings \
  --results-directory artifacts/coverage
python3 scripts/check_dotnet_coverage.py artifacts/coverage
```

The checker requires every expected core and app package to be present, so both test reports must be in `artifacts/coverage`. Its own unit tests run with:

```sh
python3 -m unittest scripts/test_check_dotnet_coverage.py
```

Python bytecode caches (`__pycache__/` and `*.pyc`) are ignored so running the checker and its tests leaves the worktree clean.

## Measured performance and budgets

Measurements in `apps/board-prototype/evidence/measurements.json` were taken on an Apple Silicon macOS arm64 host (macOS 27.2.0, .NET SDK 11.0.100) using the Release, framework-dependent native host and the 10-card, 6-column demo fixture. Startup is measured from process launch until the first rendered frame signals ready over five runs. Idle uses the default 3000 ms refresh interval over 15 samples after a 0.7-second settle period. Active refresh uses a 1000 ms interval over the same sampling window; each tick re-reads the board, and unchanged content skips rebuilding the control tree and rewriting the ready payload through the view fingerprint.

| Metric | Measured | Published budget |
| --- | --- | --- |
| Startup, 5 runs | median 1.29 s (range 1.09–2.06 s) | median ≤ 2.0 s |
| Idle memory, 15 samples at 3 s refresh | 225.2 MiB median, 226.9 MiB peak RSS | median and peak ≤ 250 MiB |
| Idle CPU | 4.79% average, 0.70% `ps` median, 22.60% `ps` peak | average ≤ 8% |
| Active refresh memory, 15 samples at 1 Hz | 227.5 MiB median, 228.8 MiB peak RSS | median and peak ≤ 260 MiB |
| Active refresh CPU, 1 Hz | 16.32% average, 12.00% `ps` median, 64.90% `ps` peak | average ≤ 20% |
| Framework-dependent artifact | 38.0 MiB across 52 files, requires shared .NET runtime | ≤ 45 MiB |
| Self-contained artifact | 123.5 MiB across 247 files | ≤ 140 MiB |

The framework-dependent footprint is dominated by `libSkiaSharp.dylib` (14.5 MiB), EF Core assemblies, `libHarfBuzzSharp.dylib`, Avalonia assemblies, Inter font data, and SQLite. The self-contained footprint adds the .NET runtime and framework assemblies. The `ps` peaks reflect short CPU bursts during a periodic board read and control update; average CPU remains under the budgets at the documented intervals. Measurements are specific to the recorded host and fixture, so Windows and Linux should be re-measured on their target hosts before relying on these ceilings there.

## NativeAOT and trimming

A NativeAOT publish of the solution is still blocked during analysis of `OcFleet.Core` under warnings-as-errors. The failures are `IL2026`/`IL3050` trim/AOT warnings in core files using EF Core `DbContextOptions`/model APIs and reflection-based `System.Text.Json` serialization. Compilation does not reach the Avalonia UI layer, so this is a shared core composition constraint rather than evidence that the Avalonia host cannot compile with NativeAOT. Normal framework-dependent and self-contained publishing succeed; trimming and NativeAOT remain unverified and would require core trim annotations, JSON source generation, and an AOT-safe read path for the SQLite board.

## Stack selection

The implemented app uses **Avalonia**, a mature MIT-licensed native .NET UI stack with native desktop backends for macOS, Windows, and Linux, Skia-rendered controls, Fluent theming, and a clean adapter seam that keeps UI APIs out of the framework-neutral Core project. Avalonia was preferred over alternatives such as AwAUI and Uno Platform because its desktop packages and project templates are aligned, its widget and accessibility foundation is established, and its MIT-licensed Skia backend runs natively on all three desktop targets; AwAUI's widget and accessibility maturity was unverified, and Uno Platform's stable WinUI and desktop host package versions were not aligned when evaluated. The current client uses Avalonia 12.1.2 and has verified native macOS launch, rendering, interaction, and performance on the recorded fixture. Windows and Linux native launches, distribution packaging, code signing, and accessibility verification are outside this read-only slice and remain follow-up work.

The app deliberately stops at read-only board viewing: columns, cards, counts, filtering, sorting/synced sorting, task detail, safe refresh, and bounded resource use. Board actions, sync editing, full TUI parity, packaging/signing, and accessibility verification are outside this slice.
