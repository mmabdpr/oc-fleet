import assert from "node:assert/strict"
import test from "node:test"
import { ENGINE_PROTOCOL, ENGINE_VERSION, EngineClient, type EnginePing } from "../src/engine.ts"

const expected = (overrides: Partial<EnginePing> = {}): EnginePing => ({
    ok: true,
    root: "/tmp/project",
    initialized: true,
    version: ENGINE_VERSION,
    protocol: ENGINE_PROTOCOL,
    ...overrides,
})

function fakeClient(responses: Array<EnginePing | Error>) {
    const client = new EngineClient("/tmp/project", { logging: false })
    let stops = 0
    let pings = 0

    client.stop = () => {
        stops += 1
    }
    client.ping = async () => {
        const response = responses[Math.min(pings, responses.length - 1)]
        pings += 1
        if (response instanceof Error) {
            throw response
        }
        return response
    }

    return { client, stops: () => stops, pings: () => pings }
}

test("does not restart an engine that already matches protocol and version", async () => {
    const fake = fakeClient([expected()])

    const result = await fake.client.ensure("/tmp/project")

    assert.equal(result.restarted, false)
    assert.equal(result.version, ENGINE_VERSION)
    assert.equal(result.protocol, ENGINE_PROTOCOL)
    assert.equal(fake.stops(), 0)
    assert.equal(fake.pings(), 1)
})

test("restarts once when the engine product version is stale", async () => {
    const fake = fakeClient([expected({ version: "0.7.0" }), expected()])

    const result = await fake.client.ensure("/tmp/project")

    assert.equal(result.restarted, true)
    assert.equal(result.version, ENGINE_VERSION)
    assert.equal(fake.stops(), 1)
    assert.equal(fake.pings(), 2)
})

test("restarts once when the engine protocol is stale", async () => {
    const fake = fakeClient([expected({ protocol: ENGINE_PROTOCOL - 1 }), expected()])

    const result = await fake.client.ensure("/tmp/project")

    assert.equal(result.restarted, true)
    assert.equal(result.protocol, ENGINE_PROTOCOL)
    assert.equal(fake.stops(), 1)
})

test("starts a missing engine and reports it as restarted", async () => {
    const fake = fakeClient([new Error("engine is not running"), expected()])

    const result = await fake.client.ensure("/tmp/project")

    assert.equal(result.restarted, true)
    assert.equal(fake.stops(), 1)
    assert.equal(fake.pings(), 2)
})

test("fails clearly when a restarted engine is still incompatible", async () => {
    const fake = fakeClient([expected({ version: "0.7.0" }), expected({ version: "0.7.0" })])

    await assert.rejects(
        () => fake.client.ensure("/tmp/project"),
        /oc-fleet engine version mismatch \(expected 0\.8\.1, got 0\.7\.0\)/,
    )
    assert.equal(fake.stops(), 1)
    assert.equal(fake.pings(), 2)
})
