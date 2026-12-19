import assert from "node:assert/strict"
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join, resolve } from "node:path"
import test from "node:test"
import libCoverage from "istanbul-lib-coverage"
import type { CoverageMap } from "istanbul-lib-coverage"
// @ts-expect-error -- the coverage harness is plain JavaScript without type declarations
import { mergeCoverageReports, unexpectedMergedFiles, verifyCoverage } from "../scripts/coverage-merge.mjs"

type Position = { line: number; column: number }
type Location = { start: Position; end: Position }
type MetricHits = {
    statements?: [number, number]
    functions?: [number, number]
    branches?: [number, number]
}

function fixturePath(name: string): string {
    return resolve("/fixture", name)
}

function sourceRange(line: number): Location {
    return { start: { line, column: 0 }, end: { line, column: 8 } }
}

function fileCoverage(file: string, hits: MetricHits = {}) {
    const statements = hits.statements ?? [1, 1]
    const functions = hits.functions ?? [1, 1]
    const branches = hits.branches ?? [1, 1]
    return {
        path: file,
        statementMap: { "0": sourceRange(1), "1": sourceRange(2) },
        fnMap: {
            "0": { name: "first", decl: sourceRange(1), loc: sourceRange(1), line: 1 },
            "1": { name: "second", decl: sourceRange(2), loc: sourceRange(2), line: 2 },
        },
        branchMap: {
            "0": { type: "if", line: 1, loc: sourceRange(1), locations: [sourceRange(1), sourceRange(2)] },
        },
        s: { "0": statements[0], "1": statements[1] },
        f: { "0": functions[0], "1": functions[1] },
        b: { "0": [branches[0], branches[1]] },
    }
}

function coverageMapFixture(files: Record<string, MetricHits>): CoverageMap {
    const data: Record<string, ReturnType<typeof fileCoverage>> = {}
    for (const [file, hits] of Object.entries(files)) {
        data[file] = fileCoverage(file, hits)
    }
    return libCoverage.createCoverageMap(data)
}

function allSourcePlaceholder(file: string, lineCount: number) {
    const location: Location = {
        start: { line: 1, column: 0 },
        end: { line: lineCount, column: 1 },
    }
    const statementMap: Record<string, Location> = {}
    const statements: Record<string, number> = {}
    for (let index = 0; index < lineCount; index += 1) {
        statementMap[String(index)] = {
            start: { line: index + 1, column: 0 },
            end: { line: index + 1, column: 1 },
        }
        statements[String(index)] = 0
    }
    return {
        path: file,
        all: true,
        statementMap,
        fnMap: { "0": { name: "(empty-report)", decl: location, loc: location, line: 1 } },
        branchMap: { "0": { type: "branch", line: 1, loc: location, locations: [location] } },
        s: statements,
        f: { "0": 0 },
        b: { "0": [0] },
    }
}

test("omits a declaration-only module but keeps a module with a runtime statement", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-coverage-merge-"))
    try {
        const declarationOnly = join(root, "types.ts")
        const runtime = join(root, "runtime.ts")
        writeFileSync(declarationOnly, "export interface Row { id: string }\nexport type Rows = Row[]\n")
        writeFileSync(runtime, "export const answer: number = 42\n")
        const nodeReport = {
            [declarationOnly]: allSourcePlaceholder(declarationOnly, 2),
            [runtime]: allSourcePlaceholder(runtime, 1),
        }

        // Act
        const result = mergeCoverageReports({}, nodeReport, root)

        // Assert
        assert.deepEqual(result.omitted, [declarationOnly])
        assert.deepEqual(result.missing, [])
        assert.deepEqual(result.merged.files(), [runtime])
        const runtimeSummary = result.merged.fileCoverageFor(runtime).toSummary()
        assert.equal(runtimeSummary.statements.total, 1)
        assert.equal(runtimeSummary.statements.covered, 0)
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("passes the coverage gate when every file and the total are at 100%", () => {
    // Arrange
    const first = fixturePath("first.ts")
    const second = fixturePath("second.ts")
    const merged = coverageMapFixture({ [first]: {}, [second]: {} })

    // Act
    const failures = verifyCoverage(merged, [first, second])

    // Assert
    assert.deepEqual(failures, [])
})

test("fails the coverage gate when a statement is uncovered", () => {
    // Arrange
    const file = fixturePath("statements.ts")
    const merged = coverageMapFixture({ [file]: { statements: [1, 0] } })

    // Act
    const failures = verifyCoverage(merged, [file])

    // Assert
    assert.ok(failures.includes(`${file} statements: 1/2 (50%), required 100%`))
    assert.ok(failures.includes("total statements: 1/2 (50%), required 100%"))
})

test("fails the coverage gate when a branch is uncovered", () => {
    // Arrange
    const file = fixturePath("branches.ts")
    const merged = coverageMapFixture({ [file]: { branches: [1, 0] } })

    // Act
    const failures = verifyCoverage(merged, [file])

    // Assert
    assert.ok(failures.includes(`${file} branches: 1/2 (50%), required 100%`))
    assert.ok(failures.includes("total branches: 1/2 (50%), required 100%"))
})

test("fails the coverage gate when a function is uncovered", () => {
    // Arrange
    const file = fixturePath("functions.ts")
    const merged = coverageMapFixture({ [file]: { functions: [1, 0] } })

    // Act
    const failures = verifyCoverage(merged, [file])

    // Assert
    assert.ok(failures.includes(`${file} functions: 1/2 (50%), required 100%`))
    assert.ok(failures.includes("total functions: 1/2 (50%), required 100%"))
})

test("fails the coverage gate when a line is uncovered", () => {
    // Arrange
    const file = fixturePath("lines.ts")
    const merged = coverageMapFixture({ [file]: { statements: [0, 1] } })

    // Act
    const failures = verifyCoverage(merged, [file])

    // Assert
    assert.ok(failures.includes(`${file} lines: 1/2 (50%), required 100%`))
    assert.ok(failures.includes("total lines: 1/2 (50%), required 100%"))
})

test("fails the coverage gate when an expected source file is missing from the report", () => {
    // Arrange
    const present = fixturePath("present.ts")
    const missing = fixturePath("missing.ts")
    const merged = coverageMapFixture({ [present]: {} })

    // Act
    const failures = verifyCoverage(merged, [present, missing])

    // Assert
    assert.deepEqual(failures, [`missing from the all-source report: ${missing}`])
})

test("reports a dropped gui module as missing from the merged report", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-coverage-merge-"))
    try {
        const srcDir = join(root, "src")
        const guiDir = join(root, "gui")
        mkdirSync(srcDir)
        mkdirSync(guiDir)
        const runtime = join(srcDir, "runtime.ts")
        const shell = join(guiDir, "shell.js")
        writeFileSync(runtime, "export const answer: number = 42\n")
        writeFileSync(shell, "module.exports = { answer: 42 }\n")
        const nodeReport = {
            [runtime]: allSourcePlaceholder(runtime, 1),
        }

        // Act
        const result = mergeCoverageReports({}, nodeReport, [srcDir, guiDir])

        // Assert
        assert.deepEqual(result.missing, [shell])
        assert.deepEqual(result.omitted, [])
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("rejects a tooling file that leaks into the merged product report", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-coverage-merge-"))
    try {
        const srcDir = join(root, "src")
        mkdirSync(srcDir)
        const runtime = join(srcDir, "runtime.ts")
        const tooling = join(root, "test", "e2e", "harness", "guard.ts")
        writeFileSync(runtime, "export const answer: number = 42\n")
        const merged = coverageMapFixture({ [runtime]: {}, [tooling]: {} })

        // Act
        const unexpected = unexpectedMergedFiles(merged, [srcDir])

        // Assert
        assert.deepEqual(unexpected, [tooling])
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("still reports a declaration-only module missing from both reports", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-coverage-merge-"))
    try {
        const missingDeclarationOnly = join(root, "missing-types.ts")
        const runtime = join(root, "runtime.ts")
        writeFileSync(missingDeclarationOnly, "export type Row = { id: string }\n")
        writeFileSync(runtime, "export const answer: number = 42\n")
        const nodeReport = {
            [runtime]: allSourcePlaceholder(runtime, 1),
        }

        // Act
        const result = mergeCoverageReports({}, nodeReport, root)

        // Assert
        assert.deepEqual(result.missing, [missingDeclarationOnly])
        assert.deepEqual(result.omitted, [])
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})
