# Fleet Board Desktop App Evaluation

The standalone Fleet board app is intended to be a native desktop application for macOS, Windows, and Linux with low memory and CPU usage. This document records a runnable read-only prototype, its measurements, a comparison of AwAUI, Avalonia, and Uno Platform, and the recommended implementation stack.

The prototype is under `apps/board-prototype/`. It opens a real native desktop window showing a Fleet board read from the existing SQLite board through the Fleet core query layer. It does not duplicate board state or add a write path.

## Prototype architecture

The prototype separates framework-independent board presentation from the UI host:

- `BoardPrototype.Core` contains the owned read projection, view model, and framework-independent host policy:
  - `IBoardSnapshotReadPort` is a read-only port that returns a `BoardSnapshot`.
  - `BoardQuerySnapshotReadAdapter` implements that port over the existing `BoardQueryHandler` and `FleetBoardReadAdapter`. It reads status and board cards from the real board database and projects them into columns and cards without writing.
  - `BoardReadComposition` is the single read-only composition root for the board query handler, SQLite source, snapshot adapter, and screen loader.
  - `BoardProjection` maps the core read models into the same six column order, status summary, card metadata, blocked reasons, and unmerged/expired warnings used by the current board view.
  - `BoardViewBuilder` maps a snapshot into framework-neutral `BoardView` descriptors.
  - `BoardScreenLoader` composes the read port with the view builder.
  - `BoardHostOptions`, `BoardHostStartup`, `BoardHostEntry`, and `BoardReadyPayload` own command-line option parsing, startup composition, entry-point error handling, and the ready-signal payload. Keeping this policy in Core lets it run without a UI framework.
- `BoardPrototype.Avalonia` is a thin native host adapter. It maps `BoardView` descriptors to Avalonia controls in a Skia-rendered native desktop window, wires the launch shim at the entry point, and runs the desktop window lifetime. The core project has no Avalonia reference.
- `BoardPrototype.Fixture` seeds a deterministic 10-card demo board with obviously synthetic `example-task-*` IDs into a temporary SQLite database so launch and measurement checks use the real board schema and query path.
- `BoardPrototype.Tests` covers option parsing, host entry, ready payload, projection, and view mapping as state-based unit tests, loader behavior as collaboration tests through the owned read port, and the query-backed adapter, read composition root, fixture seeder, and read-only SQLite file invariance as contract tests over real temporary SQLite boards. `BoardPrototypeArchitectureTests` guards the read-only port, adapter dependencies, and absence of UI framework references from `BoardPrototype.Core`.
- `scripts/launch-check.sh` is the true external-boundary integration check. It builds the projects, seeds a temporary board, launches the real native window, waits for its ready signal, verifies the rendered board shape, process ID, timestamp, and PNG screenshot, and verifies a clean process exit. It then writes normalized, deterministic evidence when `--evidence-dir` is supplied.
- `scripts/measure.sh` publishes Release artifacts, launches the native host, samples startup, idle and active resource use, and writes the footprint and runtime measurements.

### Coverage scope and exclusions

The prototype uses `coverlet.collector` with the `XPlat Code Coverage` collector and `apps/board-prototype/coverlet.runsettings` to measure `BoardPrototype`, `BoardPrototype.Core`, and `BoardFixture`. All option parsing, startup, composition, ready payload, projection, view descriptor, fixture, and entry-point code is measured at 100% line, branch, and method coverage. `BoardPrototype.Avalonia`'s `Program` entry point is also measured.

Coverage exclusions are limited to the unavoidable Avalonia native platform shims: `AvaloniaBoardHost` (and its `BoardApplication` window class), `AvaloniaBoardViewAdapter`, and `AvaloniaHostLauncher` carry `[ExcludeFromCodeCoverage]` because they directly create and run the native desktop window and render host, which cannot be exercised by an in-process state-based test. They contain no board projection, query, or host-policy logic. Their external behavior is covered by the documented launch check, while all framework-independent host policy and view mapping stay measured in Core. Tests are excluded from the app report by the runsettings filter. No hand-written Core or Fixture code is excluded, and the repository coverage checker continues to ignore only generated EF compiled models and `obj/` output.

### Build, test, launch, and measure

Run these commands from the repository root:

```sh
dotnet restore apps/board-prototype/BoardPrototype.slnx
dotnet build apps/board-prototype/BoardPrototype.slnx -c Release
dotnet test apps/board-prototype/BoardPrototype.Tests/BoardPrototype.Tests.csproj -c Release --no-build
dotnet format apps/board-prototype/BoardPrototype.slnx --verify-no-changes --no-restore
./apps/board-prototype/scripts/launch-check.sh --evidence-dir apps/board-prototype/evidence
./apps/board-prototype/scripts/measure.sh apps/board-prototype/evidence/measurements.json
```

To run the board prototype tests through the repository's 100% coverage checker, collect the app report and the existing core test report into the same `artifacts/coverage` directory, then run the checker:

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

The checker validates every included package and enforces the expected core assembly set, so both reports must be present in `artifacts/coverage`. CI runs both test commands into that directory before invoking the checker.

To run the window interactively, seed a temporary board with the fixture executable and then launch the desktop executable with `--root` pointing at that directory. The host accepts `--root`, `--refresh-ms`, `--ready-file`, `--screenshot`, and `--exit-after-ms`. `--refresh-ms` reloads and rebuilds the view on a timer for active-load measurement; evidence flags write the ready JSON and screenshot used by the checks.

Committed evidence lives in `apps/board-prototype/evidence/`:

- `board-prototype.png` is a screenshot rendered by the running native prototype.
- `ready.json` is normalized, deterministic launch-check evidence containing the board name, column/card counts, and screenshot reference. The host's runtime ready signal still carries the process ID and timestamp in the temporary run directory; the launch check validates those runtime fields before writing this stable evidence file.
- `measurements.json` contains the raw startup, idle, active, and footprint measurements.

## Measured performance

Measurements were taken on an Apple M3 Max host running macOS 27.2.0 arm64 with .NET SDK 11.0.100. The prototype was a Release, framework-dependent native host displaying the 10-card, 6-column demo fixture. Startup is the time from process launch until the window signals that its first rendered frame is ready. Idle samples are taken over 3 seconds after a 0.7-second settle period with no refresh. Active samples use the same sampling window with a 100 ms refresh timer that re-reads and rebuilds the full view each tick.

| Metric | Result |
| --- | --- |
| Startup, 5 runs | median 1.25 s (range 1.17–2.05 s) |
| Idle memory, 15 samples | 228.3 MiB median and peak RSS |
| Idle CPU | 0.32% average, 0.20% median from `ps` |
| Active refresh at 10 Hz, 15 samples | 238.6 MiB median, 246.0 MiB peak RSS |
| Active refresh CPU at 10 Hz | 47.28% average, 41.3% median from `ps` |
| Framework-dependent artifact | 37.9 MiB across 52 files, requires shared .NET runtime |
| Self-contained artifact | 123.4 MiB across 247 files |

The framework-dependent footprint is dominated by `libSkiaSharp.dylib` (14.5 MiB), core/EF assemblies, `libHarfBuzzSharp.dylib`, Avalonia assemblies, Inter font data, and SQLite. The self-contained footprint adds the .NET runtime and framework assemblies.

The idle result shows negligible CPU use but a substantial memory baseline for a board window. The active result is a worst-case full refresh that discards and rebuilds the control tree ten times per second; it is not a target design. A production app should update only changed cards through observable bindings and use a slower refresh cadence. Both memory and active-refresh behavior need explicit budgets and re-measurement before the full app is built.

### AOT and trimming

A NativeAOT publish attempt (`-c Release -r osx-arm64 -p:PublishAot=true`) fails during analysis of `OcFleet.Core` under warnings-as-errors. The failures are `IL2026`/`IL3050` trim/AOT warnings in core files that use EF Core `DbContextOptions`/model APIs and reflection-based `System.Text.Json` serialization. Compilation does not reach the Avalonia UI layer, so this is a shared core composition constraint rather than evidence that the Avalonia host cannot compile with NativeAOT. Normal framework-dependent and self-contained publishing succeed; trimming and NativeAOT remain unverified and would require core trim annotations, JSON source generation, and an AOT-safe read path for the SQLite board.

## Framework comparison

The three candidates all use .NET and can share the framework-neutral read projection, but they differ significantly in maturity and desktop host architecture. Package versions below are those observed during the evaluation in December 2026.

Avalonia was prototyped directly. Timeboxed AwAUI and Uno probes were attempted, but no AwAUI or Uno templates were available through `dotnet new list` and the corresponding packages were not present in the local NuGet cache, so neither produced a runnable desktop window inside the timebox. The AwAUI and Uno rows below therefore rely on observed NuGet package metadata (versions, licenses, and stated capabilities) and project documentation rather than a locally built probe; their runtime memory and CPU figures are unmeasured.

| Criterion | AwAUI | Avalonia | Uno Platform |
| --- | --- | --- | --- |
| macOS / Windows / Linux support | Targets macOS through AppKit, Windows through Win32, and Linux through X11/Wayland/GTK. The project also lists mobile and WebAssembly targets. | Native desktop backends for macOS, Windows, and Linux. The prototype launched and rendered on macOS; Windows/Linux were not run in this evaluation. | Windows uses native WinUI 3. Desktop macOS/Linux use Skia host packages. The stable `Uno.WinUI` 7.0.65 package line and the desktop host packages 6.7.x observed on NuGet were not aligned. |
| Low-overhead suitability | Pure C# self-drawn engine with an explicit NativeAOT/size-optimized sample and headless mode. Potential for low overhead, but no measured runtime evidence yet. | Measured baseline: low idle CPU and modest framework-dependent disk footprint, but 228 MiB idle RSS and a costly full-tree refresh. Mature controls and platform backends. | Broad WinUI/WebAssembly-oriented stack with Skia, HarfBuzz, ICU, and platform host layers. Expected to be the heaviest and most complex desktop host; not prototyped here. |
| Native UI | Native OS window with self-drawn controls. | Native OS window with Skia-rendered controls and platform integration, not OS-native widget controls. | Native WinUI controls on Windows; self-drawn/Skia-rendered WinUI API surface elsewhere. |
| Accessibility and theming | Fluent theme and controls are under active development. Accessibility maturity is unproven. | Fluent theme, theme variants, styles, and automation/accessibility support exist. The prototype uses an explicit dark palette; screen-reader behavior was not part of this launch check. | WinUI Fluent styles, high contrast, and automation peers are strongest on Windows; parity on Skia hosts varies. |
| Ecosystem maturity | 0.2.26 metapackage, first published late 2026, small download count and about 385 GitHub stars, active early development, 6 intrinsic markup elements. | 12.x stable line (12.1.2 used here, 12.2.2 latest), over 35 million NuGet downloads for the main package, established tooling and community. | Established commercial ecosystem, over 12 million NuGet downloads for `Uno.WinUI`, XAML tooling and broad platform reach. |
| Packaging and signing | Standard .NET publish and claimed NativeAOT output; no packaging/signing tooling was validated. | Standard `dotnet publish` framework-dependent and self-contained output verified. macOS app bundles/signing and Windows/Linux installers use normal .NET and platform packaging tools. | MSIX/Windows packaging and desktop bundles are supported, but multi-host setup and package version alignment add complexity. |
| Testability | Headless backend and offscreen screenshot support claimed; ecosystem and patterns are immature. | Headless package available. In this prototype, framework-neutral view descriptors are tested directly and the native host has a documented launch check, keeping tests independent of UI internals. | Runtime/UI test tooling and XAML patterns exist, but tests are coupled to the UI framework and host setup is heavier. |
| Licensing | MIT | MIT | `Uno.WinUI` package metadata declares Apache-2.0. |
| .NET and board integration | .NET 10/11 libraries with `.awaui` source-generated markup and CSS. Shared core libraries can be referenced. | .NET 8/10 assets consumed by the .NET 11 prototype; references the real core query handler and SQLite read path through owned adapters. | .NET 10/11 libraries with WinUI API/XAML and Skia hosts. Shared core libraries can be referenced, with more host setup. |

## Recommendation and risks

**Use Avalonia for the first production board app slice.** It is the only evaluated stack with a verified native window running against the real board read path, a mature MIT-licensed ecosystem, and a clean adapter seam that keeps UI APIs out of board projection code. Its measured idle CPU is very low, startup is about 1.25 seconds, and the framework-dependent artifact is 37.9 MiB. Those strengths make it the lowest-risk foundation while performance work continues against explicit budgets.

Risks and follow-up gates:

- **Idle memory is high relative to an "extremely low" goal.** Set a product RSS budget before expanding the app, profile GC and Skia allocations, and consider trimming or NativeAOT once the core composition allows it. If the product requires a hard ceiling well below the measured 228 MiB baseline, timebox an AwAUI spike after its API and controls stabilize and compare it against Avalonia on the same fixture and scripts.
- **Active full refresh is CPU-expensive.** Do not ship the 10 Hz full-tree rebuild. Introduce incremental binding/change updates, avoid re-reading unchanged data, and re-measure active CPU with a realistic refresh cadence before claiming board parity.
- **NativeAOT is currently blocked by shared core dependencies.** EF Core and reflection JSON usage raise trim/AOT analyzer errors under the repository's warnings-as-errors policy. Decide whether NativeAOT is a hard requirement; if so, make the board read path AOT-safe and add source-generated JSON serialization before publishing an AOT artifact.
- **Uno is a Windows-first fallback, not the default.** Reconsider it only if native WinUI controls on Windows outweigh its heavier host stack, version-alignment work, and higher memory/CPU risk.
- **AwAUI is the experimental low-overhead fallback.** Its direct native backends and NativeAOT claims are attractive, but 0.2.x maturity, small ecosystem, incomplete widget surface, and unverified accessibility make it too risky for the first production slice.

The prototype deliberately stops at a read-only board view. Board actions, sync, full TUI parity, distribution packaging, signing, and accessibility verification are outside this slice.
