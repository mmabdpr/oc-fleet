# End-to-end click-through UI workflow suite

Part of the [testing guide](TESTING.md). The workflow suite drives complete user
journeys through the real Desktop GUI and real TUI host paths, asserting both the
visible UI and the isolated fixture state. It complements the
[interaction harnesses](testing-tui-harness.md) (input mechanics) and the
[visual regression checks](testing-visual-regression.md) (baselines and
geometry); it replaces neither. Workflow tests are true external-boundary
integration tests backed by deterministic fixture ports and contract cases,
without mocking unowned host APIs.

## Fixtures and isolation

- `plugin/test/e2e/harness/board-data.ts` exports `createWorkflowBoardPort`, a
  mutable isolated board fixture on the same seed data as the read-only port. It
  also returns a deterministic project-rules response (`{ count, rules, markdown }`)
  with one fixture rule (`R-0001`). Each instance owns its board, loop
  controls, call journal, and `snapshot()`; `add`, `claim`, `tick`, `pause`,
  `resume`, and `restartLoop` mutate only that instance and notify an optional
  observer. Query read models are cached until a mutation invalidates them, so
  silent refreshes keep object identities and do not recreate cards while a test
  clicks them; `snapshot()` returns isolated copies. A restart returns a fresh
  loop session and the loop query reports it so the GUI refresh updates the
  visible loop state.
- Desktop GUI workflows start a fresh loopback fixture server and workflow port
  per scenario. The fixture query string selects the layout: `?mode=side`
  (default, routed session with a shell tab), `?mode=popup` (narrow, no session
  tab), `?mode=no-shell-tab` (wide, no session tab; opening the board uses the
  forced popup), `?mode=no-session`, and `?mode=error`. Removed or unknown modes
  fail closed.
  Workflow tests exercise the side panel, popup, and wide no-shell-tab forced
  popup paths; interaction tests cover no-session.
- TUI workflows launch the real OpenTUI/Solid host fixture in a new PTY per
  scenario with a temporary `TUI_HOST_STATE_PATH` snapshot, which selects the
  mutable workflow port; tests assert the rendered screen and persisted fixture
  state (tasks, counts, controls, loop) together.
- Every test uses its own deterministic workspace/board and temporary files,
  cleaned up in `finally` or teardown. Nothing depends on the user's OpenCode
  Interface layout or `drafts.sqlite`, and no test edits user layout files or
  opens real session storage. The popup fixture models the popup/narrow-popup
  layout without a shell tab, so the board opens through the layout-independent
  popup path without a user layout change.

## Scenarios

`plugin/test/e2e/desktop-workflow.test.tsx` (real Chromium via CDP):

- opens the board side panel from the command palette and renders fixture cards;
- opens a task detail and checks title, status, metadata, acceptance/description;
- filters through the search prompt, then clears the filter;
- adds a task through the add-task prompts and checks card, toast, and counts;
- runs a forced tick and checks the notice plus tick and loop counters;
- pauses from the toolbar and checks the Resume label, paused counts, tick line,
  and fixture pause state;
- restarts the loop from the sidebar and popup toolbars and checks
  the `restart_loop` RPC call, the fresh-session toast, and the refreshed loop
  state in the tick line and fixture snapshot; a restart reply or board reload
  that arrives after the workspace changes is ignored so one workspace never
  publishes another workspace's board;
- claims a task via the actions menu, select dialog, and owner prompt and checks
  the moved card, flags, toast, and fixture state;
- switches side panel and popup with the view control with fixture state unchanged;
- opens the board popup in the popup/narrow-popup layout and checks the disabled
  `Popup only` control, card order, and unchanged state;
- opens the board in the wide no-shell-tab layout and checks the forced popup,
  disabled `Popup only` control, card order, and unchanged state;
- opens the project rules panel and checks the `R-0001` row and query arguments.

`plugin/test/e2e/tui-workflow.test.tsx` (real PTY, macOS and Linux):

- opens a task detail (header, status, owner, metadata, acceptance) with
  unchanged persisted state;
- filters through the host prompt and checks the indicator and cards;
- runs a tick and checks the loop tick count and fixture tick state;
- pauses and resumes from the toolbar with rendered controls and pause state;
- claims a task via the select dialog and owner prompt and checks the detail
  header/status/owner plus fixture tasks and counts;
- toggles panel and popup with the keyboard shortcut with unchanged state.

## Artifacts, cleanup, and regeneration

Per-scenario artifacts go to `artifacts/e2e/desktop-workflow/<scenario>/` and
`artifacts/e2e/tui-workflow/<scenario>/`; `OC_FLEET_E2E_ARTIFACTS` overrides the
root. Desktop scenarios capture PNG screenshots at key stages and write
`workflow.log`; TUI scenarios write terminal text snapshots and `workflow.log`.
A failed scenario keeps its artifacts and captures `failure.png` or
`failure.txt` where the host is still readable (desktop failure capture and
cleanup run in a nested `finally` even if closing the fixture server fails).
Successful scenarios remove their directory unless
`OC_FLEET_E2E_KEEP_ARTIFACTS=1`. Each run recreates its scenario directory, so
stale artifacts do not accumulate; delete `artifacts/e2e/` to clean up manually.

## Running

From the repository root, through the VM runner:

```sh
bash scripts/oc-fleet-vm.sh run --suite e2e
```

The runner runs `npm ci`, executes `npm run test:e2e` with
`OC_FLEET_UI_ISOLATION=vm`, and copies evidence to `artifacts/ui-vm/<run-id>/`.
To iterate on one surface, start with `--keep` and use the guest shell; these
commands are guest-only because they launch a browser or terminal UI:

```sh
npx vitest run test/e2e/desktop-workflow.test.tsx
npx vitest run test/e2e/tui-workflow.test.tsx
```

Hosted CI runs only headless suites (`npm run test:jsx:headless`,
`npm run test:coverage:headless`) with no isolation marker, alongside
`npm run typecheck`, `npm run lint`, `npm run lint:boundaries`,
`npm run format:check`, `npm run test`, `npm run test:guard:coverage`,
`npm run test:harness:coverage`, the C# VM runner gate. Real UI suites are
never launched by generic hosted CI; run them only through
`bash scripts/oc-fleet-vm.sh run --suite e2e` or
`--suite coverage`. Desktop workflows require Chrome or Chromium (or
`OPENCODE_GUI_BROWSER`/`CHROME_PATH`) in the guest; TUI workflows skip where
`supportsRealTerminalHost` is false while harness contract and collaboration
tests still run.
