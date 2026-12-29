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
    ["restarted", { ok: true, action: "restarted", session: "S-new" }, "success", "Fleet loop restarted."],
    [
        "restarted with a failed retirement",
        { ok: true, action: "restarted", session: "S-new", retirement_failed: true, next_step: "Archive it." },
        "default",
        "Fleet loop restarted. The previous Fleet loop could not be retired.",
    ],
    ["restarted without a session", { ok: true, action: "restarted" }, "success", "Fleet loop restarted."],
    [
        "already replaced",
        { ok: true, action: "already_replaced", session: "S-live" },
        "default",
        "Fleet loop already replaced. Nothing was changed.",
    ],
    [
        "already replaced without a session",
        { action: "already_replaced" },
        "default",
        "Fleet loop already replaced. Nothing was changed.",
    ],
    [
        "busy",
        { action: "busy", next_step: "Retry." },
        "default",
        "Another Fleet loop operation is running. Try again.",
    ],
    [
        "no session",
        { action: "no_session", next_step: "Run a tick first." },
        "default",
        "No Fleet loop is running. Run a tick first.",
    ],
    [
        "failure with error",
        { action: "failed", error: "boom", next_step: "Retry." },
        "error",
        "Fleet loop restart failed. Check Fleet loop status, then try again.",
    ],
    [
        "config error",
        { action: "config-error", error: "invalid loop model", next_step: "Check config." },
        "error",
        "Fleet loop restart failed. Check the Fleet loop model configuration.",
    ],
    [
        "unknown action",
        { action: "mystery", error: "boom" },
        "error",
        "Fleet loop restart failed. Check Fleet loop status, then try again.",
    ],
    [
        "empty reply",
        {},
        "error",
        "Fleet loop restart failed. Check Fleet loop status, then try again.",
    ],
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

test("shared restart mapper treats a null reply as a restart failure", () => {
    // Arrange
    const input = null

    // Act
    const toast = loopRestartToast(input)

    // Assert
    assert.deepEqual(toast, {
        text: "Fleet loop restart failed. Check Fleet loop status, then try again.",
        variant: "error",
    })
})

test("active GUI restart mapper treats a null reply as a restart failure", () => {
    // Arrange
    const input = null

    // Act
    const toast = guiBoardModel.loopRestartToast(input)

    // Assert
    assert.deepEqual(toast, {
        text: "Fleet loop restart failed. Check Fleet loop status, then try again.",
        variant: "error",
    })
})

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
    restartLoop?: BoardPorts["restartLoop"]
}): BoardPorts {
    return {
        call: async (method) => (method === "list" ? [] : method === "status" ? { root: "/repo", counts: {} } : {}),
        ensure: async (): Promise<EnsureResult> => ({ initialized: true }),
        loop: async (): Promise<LoopInfo> => ({ paused: false }),
        tick: async (): Promise<TickResult> => ({ started: true }),
        pause: async (): Promise<PauseResult> => ({ paused: true }),
        resume: async () => ({}),
        restartLoop: async (input) => {
            if (options.restartLoop) return await options.restartLoop(input)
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
    assert.deepEqual(toasts, [{ message: "Fleet loop restarted.", variant: "success" }])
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

test("TUI board restart hides thrown internal restart errors behind fixed copy", async () => {
    // Arrange
    const toasts: Array<{ message: string; variant?: string }> = []
    const ports = boardPorts({ toasts, restarts: [] })
    ports.restartLoop = async () => {
        throw new Error("socket closed at /Users/dev/project/.fleet/board.sqlite3:1:1")
    }
    const controller = createBoardController(ports)

    // Act
    await controller.restartLoop()

    // Assert
    assert.deepEqual(toasts, [
        {
            message: "Fleet loop restart failed. Check Fleet loop status, then try again.",
            variant: "error",
        },
    ])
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
