import assert from "node:assert/strict"
import { mkdtempSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import test from "node:test"
// @ts-expect-error -- the coverage harness is plain JavaScript without type declarations
import { mergeCoverageReports } from "../scripts/coverage-merge.mjs"

type Position = { line: number; column: number }
type Location = { start: Position; end: Position }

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
