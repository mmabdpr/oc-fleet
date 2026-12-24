// Contract test: the plugin mirror of the engine acceptance decision must agree
// with the shared config acceptance vectors that the engine is also tested against.
import assert from "node:assert/strict"
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs"
import { readFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import test from "node:test"
import { fileURLToPath } from "node:url"
import { AGENT_ROLE_KEYS, decodeConfigBytes, evaluateConfig } from "../src/config-acceptance.ts"
import { nodeFilesystem } from "../src/ports.ts"
import { readProjectConfig } from "../src/server.ts"

type Vector = { name: string; text: string; accepted: boolean; routing?: string }
type FileVector = { name: string; hex: string; accepted: boolean }
const spec = JSON.parse(
    readFileSync(fileURLToPath(new URL("../../spec/config/acceptance.v1.json", import.meta.url)), "utf8"),
) as { cases: Vector[]; fileCases: FileVector[] }
const vectors = spec.cases

for (const vector of spec.fileCases) {
    test(`a real config file decides like the engine for ${vector.name}`, () => {
        // Arrange
        const root = mkdtempSync(join(tmpdir(), "oc-fleet-config-"))
        mkdirSync(join(root, ".fleet"))
        writeFileSync(join(root, ".fleet", "config.json"), Buffer.from(vector.hex, "hex"))

        // Act
        const text = readProjectConfig(nodeFilesystem, root)
        const decision = evaluateConfig(text as string)
        rmSync(root, { recursive: true, force: true })

        // Assert
        assert.equal(decision.accepted, vector.accepted)
    })
}

for (const vector of vectors) {
    test(`plugin decision matches the engine for ${vector.name}`, () => {
        // Arrange
        const text = vector.text

        // Act
        const decision = evaluateConfig(text)

        // Assert
        assert.equal(decision.accepted, vector.accepted)
    })
}

for (const vector of vectors.filter((entry) => entry.routing !== undefined)) {
    test(`plugin routing binding matches the engine for ${vector.name}`, () => {
        // Arrange
        const text = vector.text

        // Act
        const decision = evaluateConfig(text)

        // Assert
        const binding = decision.accepted ? decision.agentModels : undefined
        const described = binding === undefined ? "none" : AGENT_ROLE_KEYS.map((role) => binding[role] ?? "~").join("|")
        assert.equal(described, vector.routing)
    })
}

const REFRESH_KEYS = ["loop_refresh_age_minutes", "loop_refresh_max_tokens", "loop_refresh_max_deferral_minutes"]

for (const key of REFRESH_KEYS) {
    test(`an integer ${key} is accepted`, () => {
        // Arrange
        const text = JSON.stringify({ [key]: 5 })

        // Act
        const decision = evaluateConfig(text)

        // Assert
        assert.equal(decision.accepted, true)
    })

    test(`a non-integer ${key} is rejected`, () => {
        // Arrange
        const text = JSON.stringify({ [key]: "5" })

        // Act
        const decision = evaluateConfig(text)

        // Assert
        assert.equal(decision.accepted, false)
    })
}

test("the example config documents the refresh keys with the engine defaults", () => {
    // Arrange
    const text = readFileSync(fileURLToPath(new URL("../../config/fleet.example.json", import.meta.url)), "utf8")

    // Act
    const example = JSON.parse(text) as Record<string, unknown>

    // Assert
    assert.deepEqual(
        REFRESH_KEYS.map((key) => example[key]),
        [240, 150000, 60],
    )
})

test("a lone unpaired surrogate escape does not break the reader", () => {
    // Arrange
    const text = '{"extra": "\\ud800"}'

    // Act
    const decision = evaluateConfig(text)

    // Assert
    assert.equal(decision.accepted, true)
})

test("a bare minus is not a number", () => {
    // Arrange
    const text = '{"extra": -}'

    // Act
    const decision = evaluateConfig(text)

    // Assert
    assert.equal(decision.accepted, false)
})

test("a member separator is required between members", () => {
    // Arrange
    const text = '{"a": 1 "b": 2}'

    // Act
    const decision = evaluateConfig(text)

    // Assert
    assert.equal(decision.accepted, false)
})

test("an element separator is required between array items", () => {
    // Arrange
    const text = '{"quota_probe": ["a" "b"]}'

    // Act
    const decision = evaluateConfig(text)

    // Assert
    assert.equal(decision.accepted, false)
})

test("a member name must be a string and be followed by a colon", () => {
    // Arrange
    const texts = ["{1: 2}", '{"a" 1}']

    // Act
    const decisions = texts.map((text) => evaluateConfig(text).accepted)

    // Assert
    assert.deepEqual(decisions, [false, false])
})

test("an unterminated string and a truncated unicode escape are rejected", () => {
    // Arrange
    const texts = ['{"a": "open', '{"a": "\\u12"}']

    // Act
    const decisions = texts.map((text) => evaluateConfig(text).accepted)

    // Assert
    assert.deepEqual(decisions, [false, false])
})

test("a missing closing bracket is rejected", () => {
    // Arrange
    const texts = ['{"quota_probe": ["a"', '{"a": 1']

    // Act
    const decisions = texts.map((text) => evaluateConfig(text).accepted)

    // Assert
    assert.deepEqual(decisions, [false, false])
})

const BODY = '{"lease_minutes": 7}'
const utf16 = (littleEndian: boolean): Buffer => {
    const le = Buffer.from(BODY, "utf16le")
    return littleEndian ? le : Buffer.from(le).swap16()
}
const utf32 = (littleEndian: boolean): Buffer => {
    const out = Buffer.alloc(BODY.length * 4)
    ;[...BODY].forEach((ch, i) => {
        if (littleEndian) {
            out.writeUInt32LE(ch.codePointAt(0)!, i * 4)
        } else {
            out.writeUInt32BE(ch.codePointAt(0)!, i * 4)
        }
    })
    return out
}

const encodings: { name: string; bytes: Buffer }[] = [
    { name: "plain UTF-8", bytes: Buffer.from(BODY) },
    {
        name: "UTF-8 with a byte order mark",
        bytes: Buffer.concat([Buffer.from([0xef, 0xbb, 0xbf]), Buffer.from(BODY)]),
    },
    { name: "UTF-16 little endian", bytes: Buffer.concat([Buffer.from([0xff, 0xfe]), utf16(true)]) },
    { name: "UTF-16 big endian", bytes: Buffer.concat([Buffer.from([0xfe, 0xff]), utf16(false)]) },
    { name: "UTF-32 little endian", bytes: Buffer.concat([Buffer.from([0xff, 0xfe, 0, 0]), utf32(true)]) },
    { name: "UTF-32 big endian", bytes: Buffer.concat([Buffer.from([0, 0, 0xfe, 0xff]), utf32(false)]) },
]

for (const encoding of encodings) {
    test(`a real config file encoded as ${encoding.name} is read like the engine reads it`, () => {
        // Arrange
        const root = mkdtempSync(join(tmpdir(), "oc-fleet-config-"))
        try {
            const directory = join(root, ".fleet")
            nodeFilesystem.mkdir(directory)
            writeFileSync(join(directory, "config.json"), encoding.bytes)

            // Act
            const text = readProjectConfig(nodeFilesystem, root)

            // Assert
            assert.equal(text, BODY)
        } finally {
            rmSync(root, { recursive: true, force: true })
        }
    })
}

test("UTF-32 text with an invalid code point or a dangling byte decodes to replacement characters", () => {
    // Arrange
    const bytes = Buffer.from([0xff, 0xfe, 0, 0, 0, 0, 0x11, 0, 0x41, 0, 0, 0, 0x42])

    // Act
    const text = decodeConfigBytes(bytes)

    // Assert
    assert.equal(text, "\ufffdA\ufffd")
})

test("a lone surrogate code point in UTF-32 decodes to a replacement character", () => {
    // Arrange
    const bytes = Buffer.from([0xff, 0xfe, 0, 0, 0, 0xd8, 0, 0])

    // Act
    const text = decodeConfigBytes(bytes)

    // Assert
    assert.equal(text, "\ufffd")
})

test("a missing config file reads as absent", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-config-"))

    // Act
    const text = readProjectConfig(nodeFilesystem, root)
    rmSync(root, { recursive: true, force: true })

    // Assert
    assert.equal(text, undefined)
})

test("a config path below a regular file reads as absent", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-config-"))
    writeFileSync(join(root, ".fleet"), "not a directory")

    // Act
    const text = readProjectConfig(nodeFilesystem, root)
    rmSync(root, { recursive: true, force: true })

    // Assert
    assert.equal(text, undefined)
})

test("an empty or one-byte file decodes without a byte-order mark", () => {
    // Arrange
    const bytes = [new Uint8Array([]), new Uint8Array([0xff])]

    // Act
    const texts = bytes.map((value) => decodeConfigBytes(value))

    // Assert
    assert.deepEqual(texts, ["", "\ufffd"])
})

test("a valid unicode escape in a member name still matches case-insensitively", () => {
    // Arrange
    const text = '{"\\u006Cease_minutes":5}'

    // Act
    const decision = evaluateConfig(text)

    // Assert
    assert.equal(decision.accepted, true)
})

test("a member name whose upper case expands is kept unfolded", () => {
    // Arrange
    const text = '{"\u00df":1,"SS":"x"}'

    // Act
    const decision = evaluateConfig(text)

    // Assert
    assert.equal(decision.accepted, true)
})

test("an unreadable config path other than a missing one is reported to the caller", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-config-"))
    mkdirSync(join(root, ".fleet", "config.json"), { recursive: true })

    // Act
    let thrown: unknown
    try {
        readProjectConfig(nodeFilesystem, root)
    } catch (error) {
        thrown = error
    }
    rmSync(root, { recursive: true, force: true })

    // Assert
    assert.equal((thrown as NodeJS.ErrnoException).code, "EISDIR")
})

test("an unknown escape in a member name is rejected", () => {
    // Arrange
    const text = '{"a\\q":1}'

    // Act
    const decision = evaluateConfig(text)

    // Assert
    assert.equal(decision.accepted, false)
})

test("a simple escape in a member name is accepted", () => {
    // Arrange
    const text = '{"a\\n\\"b":1}'

    // Act
    const decision = evaluateConfig(text)

    // Assert
    assert.equal(decision.accepted, true)
})
