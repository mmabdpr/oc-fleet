import assert from "node:assert/strict"
import { readdirSync, readFileSync } from "node:fs"
import { join, relative, sep } from "node:path"
import test, { type TestContext } from "node:test"
import { fileURLToPath } from "node:url"
import { createVitest } from "vitest/node"

// Test kind: contract. It asks Vitest's public Node API how the shipped
// vitest.config.ts resolves and which files it discovers; no test file runs.
//
// The live-UI suites each start a real browser or terminal host. Running them
// one at a time, after the other suites, keeps one gate run from starting
// several cold hosts at once while unit suites are also competing for the CPU.

const pluginRoot = fileURLToPath(new URL("../", import.meta.url))

const liveUiFiles = [
    "test/e2e/desktop-interaction.test.tsx",
    "test/e2e/desktop-workflow.test.tsx",
    "test/e2e/gui-dialog-scroll.test.tsx",
    "test/e2e/gui-presentation-regression.test.tsx",
    "test/e2e/tui-interaction.test.tsx",
    "test/e2e/tui-workflow.test.tsx",
    "test/e2e/visual-regression.test.tsx",
]

function portablePath(path: string): string {
    return relative(pluginRoot, path).split(sep).join("/")
}

function testFilesOnDisk(): string[] {
    return readdirSync(join(pluginRoot, "test"), { recursive: true, encoding: "utf8" })
        .filter((name) => name.endsWith(".test.tsx"))
        .map((name) => portablePath(join(pluginRoot, "test", name)))
        .toSorted()
}

function headlessFilters(): string[] {
    const manifest = JSON.parse(readFileSync(join(pluginRoot, "package.json"), "utf8")) as {
        scripts: Record<string, string>
    }
    return manifest.scripts["test:jsx:headless"]
        .split(" ")
        .filter((argument) => argument.startsWith("test/"))
        .flatMap((argument) =>
            argument === "test/*.test.tsx"
                ? testFilesOnDisk().filter((file) => file.split("/").length === 2)
                : [argument],
        )
        .toSorted()
}

async function startVitest(t: TestContext) {
    const vitest = await createVitest("test", { root: pluginRoot, watch: false })
    t.after(() => vitest.close())
    return vitest
}

async function discover(t: TestContext, filters: string[] = []) {
    const vitest = await startVitest(t)
    const specifications = await vitest.globTestSpecifications(filters)
    return specifications.map((specification) => {
        const config = specification.project.config
        const { maxWorkers, sequence, environment, setupFiles } = config
        // Set on the resolved config at run time but left out of its public type.
        const { fileParallelism } = config as { fileParallelism?: boolean }
        return {
            file: portablePath(specification.moduleId),
            fileParallelism,
            maxWorkers,
            groupOrder: sequence.groupOrder,
            environment,
            setupFiles: setupFiles.map(portablePath),
        }
    })
}

test("the live-UI suites resolve once each into a later single-worker group", async (t) => {
    // Arrange
    const expected = liveUiFiles.map((file) => ({ file, fileParallelism: false, maxWorkers: 1, groupOrder: 1 }))

    // Act
    const discovered = await discover(t)

    // Assert
    assert.deepEqual(
        discovered
            .filter((spec) => liveUiFiles.includes(spec.file))
            .map(({ file, fileParallelism, maxWorkers, groupOrder }) => ({
                file,
                fileParallelism,
                maxWorkers,
                groupOrder,
            }))
            .toSorted((a, b) => a.file.localeCompare(b.file)),
        expected,
    )
})

test("every other suite keeps default parallelism in the first group", async (t) => {
    // Arrange
    const others = testFilesOnDisk().filter((file) => !liveUiFiles.includes(file))

    // Act
    const discovered = await discover(t)

    // Assert
    const parallel = discovered.filter((spec) => !liveUiFiles.includes(spec.file))
    assert.deepEqual(parallel.map((spec) => spec.file).toSorted(), others)
    for (const spec of parallel) {
        assert.notEqual(spec.fileParallelism, false, spec.file)
        assert.equal(spec.maxWorkers, undefined, spec.file)
        assert.equal(spec.groupOrder, 0, spec.file)
    }
})

test("the full run discovers each test file exactly once with the shared environment", async (t) => {
    // Arrange
    const files = testFilesOnDisk()

    // Act
    const discovered = await discover(t)

    // Assert
    assert.deepEqual(discovered.map((spec) => spec.file).toSorted(), files)
    for (const spec of discovered) {
        assert.equal(spec.environment, "jsdom", spec.file)
        assert.deepEqual(spec.setupFiles, ["test/setup.ts"], spec.file)
    }
})

test("the headless filters discover the same suites and no live-UI suite", async (t) => {
    // Arrange
    const filters = headlessFilters()

    // Act
    const discovered = await discover(t, filters)

    // Assert
    assert.deepEqual(discovered.map((spec) => spec.file).toSorted(), filters)
    assert.deepEqual(
        filters.filter((file) => liveUiFiles.includes(file)),
        [],
    )
})
