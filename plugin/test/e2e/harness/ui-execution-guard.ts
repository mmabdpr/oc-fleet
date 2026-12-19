/**
 * Host-execution guard for the real UI test suites.
 *
 * The real TUI, Desktop GUI, visual-regression, and click-through suites launch
 * browser and terminal UI processes. Running them on a developer machine can
 * steal focus, change the visible desktop, or attach to a live session, so the
 * launch composition roots require both an explicit isolation marker and
 * runtime isolation verification before they spawn anything. The isolated VM
 * runner writes a run-scoped attestation file inside the guest and sets
 * `OC_FLEET_UI_ISOLATION=vm`; the disposable CI runner proves its
 * GitHub-hosted ephemeral environment and sets `OC_FLEET_UI_ISOLATION=ci`.
 * Every other environment fails with a clear error instead of launching a
 * host UI process.
 */

import {
    createRuntimeIsolationVerifier,
    ISOLATION_MARKERS,
    readIsolationProofFile,
    systemVirtualizationProbe,
    type IsolationMarker,
    type IsolationVerifier,
} from "./runtime-isolation.ts"

/** The unowned UI process families the guard protects. */
export type UiSurface = "browser" | "terminal"

export const UI_ISOLATION_ENV = "OC_FLEET_UI_ISOLATION"

/** Environment marker values that declare a disposable, isolated execution environment. */
export const ISOLATED_UI_ENVIRONMENTS = ISOLATION_MARKERS

const RUNNER_COMMAND = "python3 scripts/run_ui_tests_vm.py"

function actionableFailure(surface: UiSurface, detail: string): string {
    return (
        `refusing to launch a host ${surface} UI process: ${detail}. ` +
        `From the repository root, run "${RUNNER_COMMAND}" to execute the real suites inside a disposable VM.`
    )
}

export class HostUiExecutionError extends Error {
    constructor(surface: UiSurface, detail = "real UI tests must run inside a disposable VM") {
        super(actionableFailure(surface, detail))
        this.name = "HostUiExecutionError"
    }
}

/** Raised when a marker is present but the runtime did not prove isolation. */
export class HostUiIsolationUnverifiedError extends HostUiExecutionError {
    constructor(surface: UiSurface, reason: string) {
        super(surface, `the isolation marker is not backed by runtime isolation verification (${reason})`)
        this.name = "HostUiIsolationUnverifiedError"
    }
}

/**
 * The owned port the launch composition roots depend on. Tests that inject a
 * fake process adapter may pass the permit guard; real suites never do.
 */
export type UiExecutionGuard = {
    assertAllowed(surface: UiSurface): void
}

function isIsolationMarker(value: string | undefined): value is IsolationMarker {
    return ISOLATION_MARKERS.some((allowed) => allowed === value)
}

/**
 * Builds the guard at a composition root from an environment snapshot and an
 * injected runtime verifier. A recognized marker alone never permits a launch.
 */
export function createUiExecutionGuard(
    env: Record<string, string | undefined>,
    verifier: IsolationVerifier,
): UiExecutionGuard {
    return {
        assertAllowed(surface) {
            const isolation = env[UI_ISOLATION_ENV]
            if (!isIsolationMarker(isolation)) throw new HostUiExecutionError(surface)
            const reason = verifier.verify(isolation)
            if (reason !== null) throw new HostUiIsolationUnverifiedError(surface, reason)
        },
    }
}

/**
 * Composition-root convenience that wires the production attestation reader
 * and the process environment into the guard.
 */
export function createEnvironmentUiExecutionGuard(
    env: Record<string, string | undefined> = process.env,
): UiExecutionGuard {
    return createUiExecutionGuard(
        env,
        createRuntimeIsolationVerifier({
            env,
            cwd: process.cwd(),
            readProof: { read: readIsolationProofFile },
            probe: systemVirtualizationProbe,
        }),
    )
}

/**
 * The permit guard exists only for tests that inject their own process double
 * (the fake browser and the fake PTY process). It proves that no host process
 * can be spawned through the port under test.
 */
export const permitUiExecutionGuard: UiExecutionGuard = {
    assertAllowed() {},
}
