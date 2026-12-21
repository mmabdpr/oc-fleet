import assert from "node:assert/strict"
import { existsSync, readdirSync, readFileSync } from "node:fs"
import { join } from "node:path"
import test from "node:test"
import { fileURLToPath } from "node:url"

const pluginRoot = fileURLToPath(new URL("..", import.meta.url))
const coverageDocPath = join(pluginRoot, "..", "docs", "COVERAGE.md")
const HEADING = "### Test-support coverage boundary"

function documentedFamilies(markdown: string): string[] {
    const start = markdown.indexOf(HEADING)
    if (start === -1) return []
    const rest = markdown.slice(start + HEADING.length)
    const nextHeading = rest.search(/\n#{2,3} /)
    const section = nextHeading === -1 ? rest : rest.slice(0, nextHeading)
    return [...section.matchAll(/^- `([^`]+)`$/gm)].map((match) => match[1]).sort()
}

function handWrittenTestSupportSources(): string[] {
    const files = ["test/e2e/fixtures/socket-peer.ts", "test/setup.ts"]
    for (const directory of ["test/contracts", "test/support"]) {
        const entries = readdirSync(join(pluginRoot, directory))
            .filter((name) => name.endsWith(".ts"))
            .map((name) => `${directory}/${name}`)
        assert.ok(entries.length > 0, `${directory} must contain hand-written test-support sources`)
        files.push(...entries)
    }
    return files.map((file) => `plugin/${file}`).sort()
}

// Boundary kind (R-0003): state-based unit test of the documented coverage
// boundary. It reads the public coverage guide and the test-support directory
// listing only; it imports no product or test-support modules.
test("documents every hand-written test-support source family as intentionally excluded", () => {
    // Arrange
    const markdown = readFileSync(coverageDocPath, "utf8")
    const sources = handWrittenTestSupportSources()
    const expected = [
        ...new Set(
            sources.map((source) => {
                if (source.startsWith("plugin/test/contracts/")) return "plugin/test/contracts/*.ts"
                if (source.startsWith("plugin/test/support/")) return "plugin/test/support/*.ts"
                return source
            }),
        ),
    ].sort()
    assert.ok(sources.every((source) => existsSync(join(pluginRoot, "..", source))))

    // Act
    const documented = documentedFamilies(markdown)

    // Assert
    assert.deepEqual(documented, expected)
    assert.ok(markdown.includes(`\n${HEADING}\n`))
})
