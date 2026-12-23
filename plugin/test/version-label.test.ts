import assert from "node:assert/strict"
import test from "node:test"
import { versionLabel } from "../src/version-label.ts"

test("versionLabel renders placeholders when status is absent", () => {
    assert.equal(versionLabel(), "plugin ? · engine ? · protocol ?")
    assert.equal(versionLabel(undefined), "plugin ? · engine ? · protocol ?")
    assert.equal(versionLabel(null), "plugin ? · engine ? · protocol ?")
})

test("versionLabel renders placeholders for blank version fields", () => {
    assert.equal(versionLabel({ plugin_version: "", engine_version: "   " }), "plugin ? · engine ? · protocol ?")
})

test("versionLabel keeps a zero protocol value", () => {
    assert.equal(versionLabel({ engine_protocol: 0 }), "plugin ? · engine ? · protocol 0")
})

test("versionLabel trims present version fields", () => {
    assert.equal(
        versionLabel({
            plugin_version: " 0.8.22 ",
            engine_version: "  0.8.0",
            engine_protocol: 12,
        }),
        "plugin 0.8.22 · engine 0.8.0 · protocol 12",
    )
})

test("versionLabel shows the stamped build metadata verbatim", () => {
    // Arrange
    const status = { plugin_version: "0.8.23+abc1234-dirty", engine_version: "0.8.1", engine_protocol: 12 }

    // Act
    const label = versionLabel(status)

    // Assert
    assert.equal(label, "plugin 0.8.23+abc1234-dirty · engine 0.8.1 · protocol 12")
})
