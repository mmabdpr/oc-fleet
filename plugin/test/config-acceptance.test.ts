// Contract test: the plugin mirror of the engine acceptance decision must agree
// with the shared vectors that the engine is also tested against.
import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import test from "node:test"
import { fileURLToPath } from "node:url"
import { engineAcceptsConfig, relaxConfigText } from "../src/config-acceptance.ts"

type Vector = { name: string; text: string; accepted: boolean }
const vectors = (
    JSON.parse(
        readFileSync(fileURLToPath(new URL("../../spec/config/acceptance.v1.json", import.meta.url)), "utf8"),
    ) as { cases: Vector[] }
).cases

for (const vector of vectors) {
    test(`plugin decision matches the engine for ${vector.name}`, () => {
        // Arrange
        const text = vector.text

        // Act
        const accepted = engineAcceptsConfig(text)

        // Assert
        assert.equal(accepted, vector.accepted)
    })
}

test("relaxing keeps comment markers and commas inside strings", () => {
    // Arrange
    const text = '{"a": "x // y, ]", "b": "q\\"/* z */", /* c */ "d": [1,],}'

    // Act
    const parsed = JSON.parse(relaxConfigText(text))

    // Assert
    assert.deepEqual(parsed, { a: "x // y, ]", b: 'q"/* z */', d: [1] })
})

test("an unterminated block comment is dropped to the end of the text", () => {
    // Arrange
    const text = '{"a": 1} /* open'

    // Act
    const parsed = JSON.parse(relaxConfigText(text))

    // Assert
    assert.deepEqual(parsed, { a: 1 })
})
