import assert from "node:assert/strict"
import test from "node:test"
import { loopRestartToast, type LoopRestartReply, type RestartToastVariant } from "../src/loop-restart.ts"
import { createBoardController, createFleetActions } from "../src/tui-controller.ts"
import type { BoardPorts, EnsureResult, FleetActionPorts, TickResult, PauseResult } from "../src/tui-controller.ts"
import type { LoopInfo } from "../src/tui-types.ts"
import { loadPsychoscript, psychoscriptPath, type BoardModelModule } from "./support/psychoscript.ts"

const guiBoardModel = loadPsychoscript<BoardModelModule>(psychoscriptPath("board-model.js"))

// Boundary kind (R-0003): contract tests for the restart mapping both front ends rely on.
const cases: ReadonlyArray<readonly [string, LoopRestartReply, RestartToastVariant, string]> = [
    ["restarted", { ok: true, action: "restarted", session: "S-new" }, "success", "Loop restarted. New session S-new."],
    [
        "restarted with a failed retirement",
        { ok: true, action: "restarted", session: "S-new", retirement_failed: true, next_step: "Archive it." },
        "default",
        "Loop restarted. New session S-new. The old session could not be retired. Archive it.",
    ],
    [
        "restarted without a session",
        { ok: true, action: "restarted" },
        "success",
        "Loop restarted. New session unknown.",
    ],
    [
        "already replaced",
        { ok: true, action: "already_replaced", session: "S-live" },
        "default",
        "Loop already replaced. Live session S-live.",
    ],
    [
        "already replaced without a session",
        { action: "already_replaced" },
        "default",
        "Loop already replaced. Live session unknown.",
    ],
    ["busy", { action: "busy", next_step: "Retry." }, "default", "Another loop operation is running. Retry."],
    ["no session", { action: "no_session" }, "default", "No live loop session."],
    [
        "failure with error",
        { action: "failed", error: "boom", next_step: "Retry." },
        "error",
        "Loop restart failed: boom. Retry.",
    ],
    ["failure with action only", { action: "config-error" }, "error", "Loop restart failed: config-error."],
    ["empty reply", {}, "error", "Loop restart failed: unknown error."],
]

for (const [name, reply, variant, text] of cases) {
    test(`shared restart mapper maps ${name}`, () => {
        // Arrange
        const input = reply

        // Act
        const toast = loopRestartToast(input)

        // Assert
        assert.deepEqual(toast, { text, variant })
    })
}

// Test kind: state-based unit tests for the active GUI mapper cases.
for (const [name, reply, variant, text] of cases) {
    test(`active GUI restart mapper maps ${name}`, () => {
        // Arrange
        const input = reply

        // Act
        const toast = guiBoardModel.loopRestartToast(input)

        // Assert
        assert.deepEqual(toast, { text, variant })
    })
}

// Test kind: collaboration tests for the TUI board restart toast.
const toastVariant: Record<RestartToastVariant, string> = { default: "info", success: "success", error: "error" }

for (const [name, reply, variant, text] of cases) {
    test(`TUI board restart shows the shared restart toast for ${name}`, async () => {
        // Arrange
        const toasts: Array<{ message: string; variant?: string }> = []
        const controller = createBoardController(boardPorts({ reply, toasts }))

        // Act
        await controller.restartLoop()

        // Assert
        assert.deepEqual(toasts, [{ message: text, variant: toastVariant[variant] }])
    })
}

function boardPorts(options: {
    reply?: unknown
    toasts: Array<{ message: string; variant?: string }>
    restarts?: unknown[]
}): BoardPorts {
    return {
        call: async (method) => (method === "list" ? [] : method === "status" ? { root: "/repo", counts: {} } : {}),
        ensure: async (): Promise<EnsureResult> => ({ initialized: true }),
        loop: async (): Promise<LoopInfo> => ({ paused: false }),
        tick: async (): Promise<TickResult> => ({ started: true }),
        pause: async (): Promise<PauseResult> => ({ paused: true }),
        resume: async () => ({}),
        restartLoop: async (input) => {
            options.restarts?.push(input)
            return options.reply
        },
        toast: (message, variant) => options.toasts.push({ message, variant }),
        focusSession: () => true,
        navigateSession: () => {},
        currentSession: () => undefined,
    }
}

test("slash restart reads the live session and passes it as the expected session", async () => {
    // Arrange
    const restarts: unknown[] = []
    const toasts: Array<{ message: string; variant?: string }> = []
    const ports = actionPorts({ restarts, toasts, session: "S-old" })

    // Act
    await createFleetActions(ports).restartLoop()

    // Assert
    assert.deepEqual(restarts, [{ expectedSession: "S-old", parent: "S-parent" }])
    assert.deepEqual(toasts, [{ message: "Loop restarted. New session S-new.", variant: "success" }])
})

test("slash restart proceeds without an expected session when the loop read fails", async () => {
    // Arrange
    const restarts: unknown[] = []
    const toasts: Array<{ message: string; variant?: string }> = []
    const ports = actionPorts({ restarts, toasts, loopFails: true })

    // Act
    await createFleetActions(ports).restartLoop()

    // Assert
    assert.deepEqual(restarts, [{ parent: "S-parent" }])
})

function actionPorts(options: {
    restarts: unknown[]
    toasts: Array<{ message: string; variant?: string }>
    session?: string
    loopFails?: boolean
}): FleetActionPorts {
    return {
        root: () => "/repo",
        viewMode: () => "panel",
        setViewMode: () => {},
        routeIsSession: () => true,
        openPanel: () => true,
        closePanel: () => {},
        dialog: {
            alert: async () => {},
            confirm: async () => true,
            prompt: async () => undefined,
            select: async () => undefined,
        },
        toast: (message, variant) => options.toasts.push({ message, variant }),
        logError: () => {},
        currentSession: () => "S-parent",
        focusSession: () => true,
        navigateSession: () => {},
        call: async (method) => (method === "list" ? [] : method === "status" ? { root: "/repo", counts: {} } : {}),
        initDirect: async () => ({}),
        ensure: async () => ({}),
        loop: async () => {
            if (options.loopFails) throw new Error("loop down")
            return { paused: false, session: options.session }
        },
        tick: async () => ({ started: false }),
        pause: async () => ({ paused: false }),
        resume: async () => ({}),
        restartLoop: async (input) => {
            options.restarts.push(input)
            return { ok: true, action: "restarted", session: "S-new" }
        },
        inboxList: async () => [],
        inboxCancel: async () => ({}),
    }
}
