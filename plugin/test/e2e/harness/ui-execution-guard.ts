/**
 * Host-execution guard for the real UI test suites.
 *
 * The real TUI, Desktop GUI, visual-regression, and click-through suites launch
 * browser and terminal UI processes. Running them on a developer machine can
 * steal focus, change the visible desktop, or attach to a live session, so the
 * launch composition roots require an explicit isolation marker before they
 * spawn anything. The isolated VM runner sets
 * `OC_FLEET_UI_ISOLATION=vm` inside the guest, and the disposable CI runner
 * sets `OC_FLEET_UI_ISOLATION=ci`; every other environment fails with a clear
 * error instead of launching a host UI process.
 */

/** The unowned UI process families the guard protects. */
export type UiSurface = "browser" | "terminal"

export const UI_ISOLATION_ENV = "OC_FLEET_UI_ISOLATION"

/** Environment marker values that declare a disposable, isolated execution environment. */
export const ISOLATED_UI_ENVIRONMENTS = ["vm", "ci"] as const

/**
 * The owned port the launch composition roots depend on. Tests that inject a
 * fake process adapter may pass the permit guard; real suites never do.
 */
export type UiExecutionGuard = {
    assertAllowed(surface: UiSurface): void
}

export class HostUiExecutionError extends Error {
    constructor(surface: UiSurface) {
        super(
            `refusing to launch a host ${surface} UI process: real UI tests must run inside a disposable VM. ` +
                `From the repository root, run "python3 scripts/run_ui_tests_vm.py" (it sets ${UI_ISOLATION_ENV}=vm ` +
                `inside the guest), or run in the disposable CI environment with ${UI_ISOLATION_ENV}=ci.`,
        )
        this.name = "HostUiExecutionError"
    }
}

/** Builds the guard at a composition root from an explicit environment snapshot. */
export function createUiExecutionGuard(env: Record<string, string | undefined>): UiExecutionGuard {
    return {
        assertAllowed(surface) {
            const isolation = env[UI_ISOLATION_ENV]
            if (ISOLATED_UI_ENVIRONMENTS.some((allowed) => allowed === isolation)) return
            throw new HostUiExecutionError(surface)
        },
    }
}

/**
 * The permit guard exists only for tests that inject their own process double
 * (the fake browser and the fake PTY process). It proves that no host process
 * can be spawned through the port under test.
 */
export const permitUiExecutionGuard: UiExecutionGuard = {
    assertAllowed() {},
}
