import assert from "node:assert/strict"
import { readdirSync, readFileSync } from "node:fs"
import { join } from "node:path"
import test from "node:test"
import { fileURLToPath } from "node:url"

const pluginRoot = fileURLToPath(new URL("..", import.meta.url))
const harnessDirectory = join(pluginRoot, "test/e2e/harness")
const packageJson = JSON.parse(readFileSync(join(pluginRoot, "package.json"), "utf8")) as {
    scripts: Record<string, string>
}

const INCLUDE_PATTERN = /--(?:coverage\.)?include(?:=|\s+)"?(test\/e2e\/harness\/[^"\s]+\.ts)"?/g

function measuredFiles(script: string): string[] {
    return [...script.matchAll(INCLUDE_PATTERN)].map((match) => match[1])
}

// Boundary kind (R-0003): state-based unit test of the coverage boundary
// configuration. Every hand-written harness module must be assigned to exactly
// one enforced coverage gate, so adding a module or narrowing a gate cannot
// silently reduce the denominator.
test("every hand-written harness module belongs to exactly one coverage gate", () => {
    // Arrange
    const harnessGate = measuredFiles(packageJson.scripts["test:harness:coverage"])
    const guardGate = measuredFiles(packageJson.scripts["test:guard:coverage"])
    const actual = readdirSync(harnessDirectory)
        .filter((name) => name.endsWith(".ts"))
        .map((name) => `test/e2e/harness/${name}`)
        .sort()

    // Act
    const measured = [...harnessGate, ...guardGate].sort()

    // Assert
    assert.deepEqual(measured, actual)
})
