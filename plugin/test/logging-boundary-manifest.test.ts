// Contract guardrails for the logging interaction-boundary manifest. Every
// registered RPC method and every registered or emitted UI action is paired
// with a catalog v1.1 event. The manifest is deliberately static so adding a
// method or action without pairing it fails here instead of silently drifting.
//
// Boundary kind (R-0003): contract tests for registered interaction boundaries
// and the closed log catalog.
import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import { fileURLToPath } from "node:url"
import test from "node:test"
import { LOG_EVENTS } from "../src/log-catalog.generated.ts"
import { validatePluginLogRecord } from "../src/plugin-log.ts"
import { FleetRpc } from "../src/rpc.ts"
import { uiActionRecord } from "../src/tui-types.ts"
import { commandsForSurface } from "../src/ui-actions.ts"

const RPC_EVENT_MANIFEST: Readonly<Record<string, string>> = {
    ping: "plugin.rpc.call",
    ensure: "plugin.rpc.call",
    call: "plugin.rpc.call",
    gui_log: "plugin.rpc.call",
    tui_log: "plugin.rpc.call",
    tick: "plugin.rpc.call",
    pause: "plugin.rpc.call",
    resume: "plugin.rpc.call",
    loop: "plugin.rpc.call",
    restart_loop: "plugin.rpc.call",
}

const UI_ACTION_EVENT_MANIFEST: Readonly<Record<string, string>> = {
    add: "ui.action.invoke",
    archive: "ui.action.invoke",
    attach: "ui.action.invoke",
    attachment_open: "ui.action.invoke",
    attachment_remove: "ui.action.invoke",
    block: "ui.action.invoke",
    cancel: "ui.action.invoke",
    checkpoint: "ui.action.invoke",
    claim: "ui.action.invoke",
    clear_filter: "ui.action.invoke",
    column_tag_filter: "ui.action.invoke",
    close: "ui.action.invoke",
    close_board: "ui.action.invoke",
    close_detail: "ui.action.invoke",
    context: "ui.action.invoke",
    deliver: "ui.action.invoke",
    delivery: "ui.action.invoke",
    delivery_review: "ui.action.invoke",
    dep: "ui.action.invoke",
    filter: "ui.action.invoke",
    finish: "ui.action.invoke",
    glossary: "ui.action.invoke",
    fleet_actions: "ui.action.invoke",
    handoff: "ui.action.invoke",
    handle_argument: "ui.action.invoke",
    help: "ui.action.invoke",
    init: "ui.action.invoke",
    maintenance: "ui.action.invoke",
    settings: "ui.action.invoke",
    merge: "ui.action.invoke",
    move_lane: "ui.action.invoke",
    move_task: "ui.action.invoke",
    open: "ui.action.invoke",
    open_coordinator: "ui.action.invoke",
    open_loop: "ui.action.invoke",
    open_task: "ui.action.invoke",
    pause: "ui.action.invoke",
    refine: "ui.action.invoke",
    refresh: "ui.action.invoke",
    remember: "ui.action.invoke",
    restart_loop: "ui.action.invoke",
    restore: "ui.action.invoke",
    resume: "ui.action.invoke",
    retry: "ui.action.invoke",
    review: "ui.action.invoke",
    rules: "ui.action.invoke",
    run: "ui.action.invoke",
    select_lane: "ui.action.invoke",
    select_task: "ui.action.invoke",
    select_view: "ui.action.invoke",
    show: "ui.action.invoke",
    sort: "ui.action.invoke",
    sort_direction: "ui.action.invoke",
    submit: "ui.action.invoke",
    sync: "ui.action.invoke",
    switch_view: "ui.action.invoke",
    task_actions: "ui.action.invoke",
    tag_filter: "ui.action.invoke",
    tick: "ui.action.invoke",
    toggle_sync: "ui.action.invoke",
    toggle_view: "ui.action.invoke",
    unblock: "ui.action.invoke",
    verify: "ui.action.invoke",
}

const ACTION_TOKEN = /^[a-z][a-z0-9_]*$/

function boundaryManifestCoverage(
    registered: readonly string[],
    manifest: Readonly<Record<string, string>>,
): { missing: string[]; unexpected: string[] } {
    const registeredIds = new Set(registered)
    const registeredSorted = [...registeredIds].sort()
    const manifestIds = Object.keys(manifest).sort()
    return {
        missing: registeredSorted.filter((id) => !Object.hasOwn(manifest, id)),
        unexpected: manifestIds.filter((id) => !registeredIds.has(id)),
    }
}

function callArgumentLists(source: string, callee: string): string[][] {
    const lists: string[][] = []
    const marker = `${callee}(`
    let markerIndex = 0
    while ((markerIndex = source.indexOf(marker, markerIndex)) !== -1) {
        const args: string[] = []
        let parens = 1
        let braces = 0
        let brackets = 0
        let quote: string | undefined
        let escaped = false
        let argumentStart = markerIndex + marker.length
        for (let cursor = argumentStart; cursor < source.length; cursor += 1) {
            const char = source[cursor]
            if (quote !== undefined) {
                if (escaped) escaped = false
                else if (char === "\\") escaped = true
                else if (char === quote) quote = undefined
                continue
            }
            if (char === '"' || char === "'" || char === "`") {
                quote = char
                continue
            }
            if (char === "(") parens += 1
            else if (char === "{") braces += 1
            else if (char === "[") brackets += 1
            else if (char === "}") braces -= 1
            else if (char === "]") brackets -= 1
            else if (char === "," && parens === 1 && braces === 0 && brackets === 0) {
                args.push(source.slice(argumentStart, cursor))
                argumentStart = cursor + 1
            } else if (char === ")") {
                parens -= 1
                if (parens === 0) {
                    args.push(source.slice(argumentStart, cursor))
                    lists.push(args)
                    break
                }
            }
        }
        markerIndex += marker.length
    }
    return lists
}

function quotedActionTokens(value: string): string[] {
    return [...value.matchAll(/["']([a-z][a-z0-9_]*)["']/g)]
        .map((match) => match[1])
        .filter((token) => ACTION_TOKEN.test(token))
}

function emittedUiActions(source: string): string[] {
    const actions = new Set<string>()
    for (const callee of ["uiActionRecord", "logAction"]) {
        for (const args of callArgumentLists(source, callee)) {
            for (const token of quotedActionTokens(args.join(","))) actions.add(token)
        }
    }
    for (const args of callArgumentLists(source, "withUiActionLogging")) {
        const actionMap = args[1] ?? ""
        for (const match of actionMap.matchAll(/:\s*["']([a-z][a-z0-9_]*)["']/g)) {
            actions.add(match[1])
        }
    }
    return [...actions].sort()
}

const PLUGIN_ROOT = fileURLToPath(new URL("../", import.meta.url))

// Boundary kind (R-0003): contract test that the boundary manifest covers every
// registered RPC method and every registered or emitted UI action.
test("the boundary-event manifest covers every registered RPC method and UI action", () => {
    // Arrange
    const rpcMethods = Object.keys(FleetRpc.methods)
    const uiSources = ["src/gui.tsx", "src/tui.tsx"].map((path) => readFileSync(`${PLUGIN_ROOT}${path}`, "utf8"))
    const registeredUiActions = [
        ...commandsForSurface("gui").map((command) => command.id),
        ...commandsForSurface("tui").map((command) => command.id),
        ...uiSources.flatMap((source) => emittedUiActions(source)),
    ]

    // Act
    const rpcCoverage = boundaryManifestCoverage(rpcMethods, RPC_EVENT_MANIFEST)
    const uiCoverage = boundaryManifestCoverage(registeredUiActions, UI_ACTION_EVENT_MANIFEST)

    // Assert
    assert.deepEqual(rpcCoverage, { missing: [], unexpected: [] })
    assert.deepEqual(uiCoverage, { missing: [], unexpected: [] })
})

// Boundary kind (R-0003): contract test that each manifest entry names a
// closed catalog event and records validate for that boundary.
test("every boundary-event manifest entry validates against the closed log catalog", () => {
    // Arrange
    const rpcMethods = Object.keys(FleetRpc.methods)
    const uiActions = Object.keys(UI_ACTION_EVENT_MANIFEST)

    // Act
    const rpcValidations = rpcMethods.map((method) => {
        const event = RPC_EVENT_MANIFEST[method]
        return {
            method,
            catalogEvent: Object.hasOwn(LOG_EVENTS, event),
            validated: validatePluginLogRecord({ event, attrs: { method } }) !== null,
        }
    })
    const uiValidations = uiActions.map((action) => {
        const record = uiActionRecord(action)
        return {
            action,
            eventMatches: record.event === UI_ACTION_EVENT_MANIFEST[action],
            validated: validatePluginLogRecord(record) !== null,
        }
    })

    // Assert
    assert.deepEqual(
        rpcValidations.filter((entry) => !entry.catalogEvent || !entry.validated),
        [],
    )
    assert.deepEqual(
        uiValidations.filter((entry) => !entry.eventMatches || !entry.validated),
        [],
    )
})

// Boundary kind (R-0003): state-based unit negative probe proving a missing RPC
// entry fails the manifest coverage check.
test("a missing RPC method manifest entry is reported as missing", () => {
    // Arrange
    const incomplete = { ...RPC_EVENT_MANIFEST }
    delete incomplete.ping
    const registered = Object.keys(FleetRpc.methods)

    // Act
    const coverage = boundaryManifestCoverage(registered, incomplete)

    // Assert
    assert.deepEqual(coverage.missing, ["ping"])
    assert.deepEqual(coverage.unexpected, [])
})

// Boundary kind (R-0003): state-based unit negative probe proving a missing UI
// action manifest entry is reported as missing.
test("a missing UI action manifest entry is reported as missing", () => {
    // Arrange
    const incomplete = { ...UI_ACTION_EVENT_MANIFEST }
    delete incomplete.sort
    const registered = Object.keys(UI_ACTION_EVENT_MANIFEST).filter((action) => action !== "filter")

    // Act
    const coverage = boundaryManifestCoverage(registered, incomplete)

    // Assert
    assert.deepEqual(coverage.missing, ["sort"])
    assert.deepEqual(coverage.unexpected, ["filter"])
})

// Boundary kind (R-0003): state-based unit negative probe proving the UI
// source scanner notices newly emitted actions so the manifest check fails.
test("emitted UI actions are discovered from action helpers and wrapper maps", () => {
    // Arrange
    const source = [
        'logRecords(root, [uiActionRecord("new_action")])',
        'logAction(flag ? "resume" : "pause")',
        'withUiActionLogging(actions, { start: "start_work" }, emit)',
    ].join("\n")

    // Act
    const emitted = emittedUiActions(source)

    // Assert
    assert.deepEqual(emitted, ["new_action", "pause", "resume", "start_work"])
})

// Boundary kind (R-0003): contract test that manifest targets are canonical
// events, never deprecated aliases that exist only for legacy records.
test("every manifest target is a canonical non-alias catalog event", () => {
    // Arrange
    const targets = new Set([...Object.values(RPC_EVENT_MANIFEST), ...Object.values(UI_ACTION_EVENT_MANIFEST)])

    // Act
    const aliased = [...targets].filter((code) => LOG_EVENTS[code as keyof typeof LOG_EVENTS]?.aliasOf !== undefined)
    const unknown = [...targets].filter((code) => !Object.hasOwn(LOG_EVENTS, code))

    // Assert
    assert.deepEqual(aliased, [])
    assert.deepEqual(unknown, [])
})
