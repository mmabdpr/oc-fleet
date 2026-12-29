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
    return { ...state, phase: "error", notice: "", error: message, version: state.version + 1 }
}

function beginAction(state) {
    return { ...state, busy: true, notice: "", error: "", version: state.version + 1 }
}

function completeAction(state, notice, variant) {
    const next = { ...state, busy: false, notice, error: "", version: state.version + 1 }
    delete next.noticeVariant
    return variant ? { ...next, noticeVariant: variant } : next
}

// Resuming only clears the manual marker; the engine reports whether a
// scheduled pause still holds ticks, and the notice must not claim otherwise.
function resumeOutcome(result, publicText) {
    if (!result || result.paused !== true) {
        return { notice: "fleet resumed" }
    }
    const reason = typeof result.paused_reason === "string" ? publicText(result.paused_reason, "") : ""
    return {
        notice: reason
            ? `Manual pause cleared. Auto ticks remain paused: ${reason}`
            : "Manual pause cleared. Auto ticks remain paused.",
        variant: "warning",
    }
}

function failAction(state, message) {
    return { ...state, busy: false, notice: "", error: message, version: state.version + 1 }
}

function tickNotice(result, publicText) {
    if (result.started) {
        return { notice: "tick started", variant: "success" }
    }
    return { notice: publicText(result.reason, "tick was not started"), variant: "warning" }
}

function actionGuard(state) {
    if (state.directory.length === 0) {
        return { allowed: false, reason: "no workspace folder is available" }
    }
    if (state.busy) {
        return { allowed: false, reason: "" }
    }
    return { allowed: true }
}

function createShellController(ports) {
    if (!ports || typeof ports.onChange !== "function" || typeof ports.publicText !== "function") {
        throw new TypeError(
            "fleet shell requires bridge query/command ports, an onChange callback, and a publicText policy",
        )
    }
    const bridge = ports.bridge
    if (!bridge || !bridge.query || !bridge.command) {
        throw new TypeError(
            "fleet shell requires bridge query/command ports, an onChange callback, and a publicText policy",
        )
    }
    const onChange = ports.onChange
    const publicText = ports.publicText
    const errorText = (error) => publicText(failureMessage(error), "Check the Fleet log for details.")
    let state = initialShellState()
    let refreshGeneration = 0

    // Publish applies every transition to the current snapshot rather than to
    // the snapshot captured when an async operation started, so overlapping
    // refreshes and actions keep the latest directory and busy state.
    const publish = (transition) => {
        state = transition(state)
        onChange(state)
        return state
    }

    const perform = async (run) => {
        const guarded = actionGuard(state)
        if (!guarded.allowed) {
            return publish((current) => (guarded.reason ? failAction(current, guarded.reason) : current))
        }
        const active = publish(beginAction)
        try {
            const outcome = await run(active.directory)
            const done = typeof outcome === "string" ? { notice: outcome } : outcome
            return publish((current) => completeAction(current, done.notice, done.variant))
        } catch (error) {
            return publish((current) => failAction(current, errorText(error)))
        }
    }

    async function refresh(directory) {
        const root = typeof directory === "string" ? directory.trim() : ""
        if (root.length === 0) {
            return publish((current) => failRefresh(current, "no workspace folder is available"))
        }
        refreshGeneration += 1
        const generation = refreshGeneration
        publish((current) => beginRefresh(current, root))
        try {
            const ensured = await bridge.command.ensure(root)
            const loop = await bridge.query.loop(root)
            // A newer refresh owns the state now; an older request must not
            // publish its initialized or loop values over the newer directory.
            if (generation !== refreshGeneration) {
                return state
            }
            return publish((current) => completeRefresh(current, ensured.initialized === true, loop))
        } catch (error) {
            if (generation !== refreshGeneration) {
                return state
            }
            return publish((current) => failRefresh(current, errorText(error)))
        }
    }

    return {
        state() {
            return state
        },
        refresh,
        runTick(parentSession) {
            return perform(async (directory) => {
                const parent = typeof parentSession === "string" ? parentSession.trim() : ""
                const options = parent ? { force: true, parent } : { force: true }
                const result = await bridge.command.tick(directory, options)
                return tickNotice(result, publicText)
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
                return resumeOutcome(await bridge.command.resume(directory), publicText)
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
        : "Fleet is not initialized in this workspace. Create a board with the fleet_init tool, then choose Check again."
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
