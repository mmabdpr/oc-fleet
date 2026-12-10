import assert from "node:assert/strict"
import test from "node:test"
import { isFleetMissingError, isFleetUninitialized, shouldRefreshFleet } from "../src/fleet-state.ts"

test("treats initialized=false as a missing Fleet board", () => {
    assert.equal(isFleetUninitialized({ initialized: false }), true)
    assert.equal(isFleetUninitialized({ initialized: true }), false)
    assert.equal(isFleetUninitialized(undefined), false)
})

test("maps not_initialized and no-board errors to the empty state", () => {
    for (const error of [
        "fleet_not_initialized",
        "Fleet is not initialized",
        "fleet board is not initialized",
        "no fleet board in this workspace",
        "board not found",
        { code: "not_initialized" },
        new Error("no board exists for this root"),
    ]) {
        assert.equal(isFleetMissingError(error), true, describeError(error))
    }
})

test("does not hide real engine or transport failures", () => {
    for (const error of [
        "RPC call failed",
        "oc-fleet engine is not running",
        "connection refused",
        "permission denied",
        new Error("engine timed out"),
    ]) {
        assert.equal(isFleetMissingError(error), false, describeError(error))
    }
})

function describeError(error: unknown): string {
    return error instanceof Error ? error.message : JSON.stringify(error)
}

test("stops the timer after a missing board but allows manual rechecks", () => {
    assert.equal(shouldRefreshFleet("timer", true), false)
    assert.equal(shouldRefreshFleet("manual", true), true)
    assert.equal(shouldRefreshFleet("initial", true), true)
    assert.equal(shouldRefreshFleet("session", true), true)
    assert.equal(shouldRefreshFleet("timer", false), true)
})

test("extracts messages from nested, circular, and primitive error payloads", () => {
    assert.equal(isFleetMissingError({}), false)
    assert.equal(isFleetMissingError({ message: "   ", code: "board_not_found" }), true)
    assert.equal(isFleetMissingError({ message: "board is missing", reason: "ignored" }), true)

    const circular: Record<string, unknown> = {}
    circular.self = circular
    assert.equal(isFleetMissingError(circular), false)

    assert.equal(isFleetMissingError(10n), false)
    assert.equal(isFleetMissingError(Symbol("no board found")), true)
    assert.equal(isFleetMissingError(Symbol()), false)
    assert.equal(isFleetMissingError(true), false)
    assert.equal(isFleetMissingError(undefined), false)
    assert.equal(isFleetMissingError(null), false)
})
