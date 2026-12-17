/* global module */

function initialShellState() {
    return {
        phase: "idle",
        directory: "",
        initialized: false,
        loop: null,
        notice: "",
        error: "",
        busy: false,
        version: 0,
    }
}

function failureMessage(error) {
    return error instanceof Error ? error.message : String(error)
}

function beginRefresh(state, directory) {
    return { ...state, phase: "loading", directory, notice: "", error: "", version: state.version + 1 }
}

function completeRefresh(state, initialized, loop) {
    return { ...state, phase: "ready", initialized, loop, notice: "", error: "", version: state.version + 1 }
}

function failRefresh(state, message) {
    return { ...state, phase: "error", busy: false, notice: "", error: message, version: state.version + 1 }
}

function beginAction(state) {
    return { ...state, busy: true, notice: "", error: "", version: state.version + 1 }
}

function completeAction(state, notice) {
    return { ...state, busy: false, notice, error: "", version: state.version + 1 }
}

function failAction(state, message) {
    return { ...state, busy: false, notice: "", error: message, version: state.version + 1 }
}

function tickNotice(result) {
    if (result.started) {
        return result.session ? `tick started (${result.session})` : "tick started"
    }
    return result.reason || "tick was not started"
}

function actionGuard(state) {
    if (state.directory.length === 0) {
        return { allowed: false, state: failAction(state, "no workspace folder is available") }
    }
    if (state.busy) {
        return { allowed: false, state }
    }
    return { allowed: true, state: beginAction(state) }
}

function createShellController(ports) {
    if (!ports || typeof ports.onChange !== "function") {
        throw new TypeError("fleet shell requires bridge query/command ports and an onChange callback")
    }
    const bridge = ports.bridge
    if (!bridge || !bridge.query || !bridge.command) {
        throw new TypeError("fleet shell requires bridge query/command ports and an onChange callback")
    }
    const onChange = ports.onChange
    let state = initialShellState()

    const publish = (next) => {
        state = next
        onChange(state)
        return state
    }

    const perform = async (run) => {
        const guarded = actionGuard(state)
        if (!guarded.allowed) {
            return publish(guarded.state)
        }
        const active = publish(guarded.state)
        try {
            const notice = await run(active.directory)
            return publish(completeAction(active, notice))
        } catch (error) {
            return publish(failAction(active, failureMessage(error)))
        }
    }

    async function refresh(directory) {
        const root = typeof directory === "string" ? directory.trim() : ""
        if (root.length === 0) {
            return publish(failRefresh(state, "no workspace folder is available"))
        }
        const loading = publish(beginRefresh(state, root))
        try {
            const ensured = await bridge.command.ensure(root)
            const loop = await bridge.query.loop(root)
            return publish(completeRefresh(loading, ensured.initialized === true, loop))
        } catch (error) {
            return publish(failRefresh(loading, failureMessage(error)))
        }
    }

    return {
        state() {
            return state
        },
        refresh,
        runTick() {
            return perform(async (directory) => {
                const result = await bridge.command.tick(directory, { force: true })
                return tickNotice(result)
            })
        },
        pauseFleet() {
            return perform(async (directory) => {
                await bridge.command.pause(directory)
                return "fleet paused"
            })
        },
        resumeFleet() {
            return perform(async (directory) => {
                await bridge.command.resume(directory)
                return "fleet resumed"
            })
        },
    }
}

function statusText(state) {
    if (state.phase === "idle") {
        return "Open a session to inspect the fleet board."
    }
    if (state.phase === "loading") {
        return "Loading fleet…"
    }
    if (state.phase === "error") {
        return state.error
    }
    return state.initialized
        ? "Fleet board ready."
        : "Fleet is not initialized in this workspace. Run /fleet init to create a board."
}

function describeLoop(loop) {
    return `Loop: ${loop.paused ? "paused" : "running"}, ${loop.ticks} ticks`
}

function panelModel(state, signalVersion) {
    const lines = [
        {
            key: "status",
            text: statusText(state),
            color: state.phase === "error" ? "status-danger" : "text-weak",
        },
    ]
    if (state.loop) {
        lines.push({ key: "loop", text: describeLoop(state.loop), color: "text-weak" })
    }
    if (state.error && state.phase !== "error") {
        lines.push({ key: "error", text: state.error, color: "status-danger" })
    }
    if (state.notice) {
        lines.push({ key: "notice", text: state.notice, color: "text-weak" })
    }
    const canAct = !state.busy && state.phase === "ready" && state.directory.length > 0
    return {
        version: `${state.version}:${signalVersion}`,
        lines,
        busy: state.busy,
        canAct,
    }
}

module.exports = { createShellController, initialShellState, panelModel }
