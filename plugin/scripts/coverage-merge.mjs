import { existsSync, mkdirSync, readFileSync, readdirSync } from "node:fs"
import path from "node:path"
import { fileURLToPath } from "node:url"
import libCoverage from "istanbul-lib-coverage"
import libReport from "istanbul-lib-report"
import reports from "istanbul-reports"
import ts from "typescript"

/** @typedef {import("istanbul-lib-coverage").CoverageMap} CoverageMap */
/** @typedef {import("istanbul-lib-coverage").CoverageMapData} CoverageMapData */
/** @typedef {import("istanbul-lib-coverage").CoverageSummary} CoverageSummary */
/** @typedef {import("istanbul-lib-coverage").CoverageSummaryData} CoverageSummaryData */
/** @typedef {import("istanbul-lib-coverage").FileCoverage} FileCoverage */
/** @typedef {import("istanbul-reports").ReportType} ReportType */

const modulePath = fileURLToPath(import.meta.url)
const pluginRoot = path.resolve(path.dirname(modulePath), "..")
const vitestReport = path.join(pluginRoot, "coverage/vitest/coverage-final.json")
const nodeReport = path.join(pluginRoot, "coverage/node/coverage-final.json")
const outputDir = path.join(pluginRoot, "coverage")
// The checked-in CommonJS Settings module is emitted byte-for-byte from
// src/psychoscript-settings.ts by scripts/generate-psychoscript-settings.ts.
// Its source is enforced at 100%; the deterministic emitted copy is excluded
// only from the denominator so it is not double-counted as hand-written code.
const generatedSettingsCopy = path.join(pluginRoot, "gui", "settings.generated.js")
function isGeneratedSettingsCopy(file) {
    return path.resolve(file) === generatedSettingsCopy
}
// Hand-written test-harness tooling (the UI execution guard and its runtime
// attestation module) and the isolation channel modules live under test/ and
// are enforced by `npm run test:guard:coverage`, which applies the same 100%
// statement, branch, function, and line floor. Other hand-written test-support
// sources under test/ (contracts, support helpers, setup.ts, and
// e2e/fixtures/socket-peer.ts) are intentionally outside the merged product
// denominator and are documented in docs/COVERAGE.md. The merged production
// report below covers only these two product roots.
const sourceRoots = [path.join(pluginRoot, "src"), path.join(pluginRoot, "gui")]
const REQUIRED_COVERAGE = 100
/** @type {readonly (keyof CoverageSummaryData)[]} */
const COVERAGE_METRICS = ["statements", "branches", "functions", "lines"]
/** @type {readonly ReportType[]} */
const REPORTERS = ["text", "text-summary", "lcov", "json-summary", "json"]
const EXPECTED_REPORTS = ["lcov.info", "coverage-summary.json", "coverage-final.json"]

/**
 * @param {string} message
 * @returns {never}
 */
function fail(message) {
    console.error(`coverage-merge: ${message}`)
    process.exit(1)
}

/**
 * @param {string} text
 * @returns {CoverageMapData}
 */
function parseCoverageReport(text) {
    /** @type {unknown} */
    const parsed = JSON.parse(text)
    if (typeof parsed !== "object" || parsed === null || Array.isArray(parsed)) {
        throw new Error("coverage report must be a JSON object")
    }
    return /** @type {CoverageMapData} */ (parsed)
}

/**
 * @param {string} file
 * @returns {CoverageMapData}
 */
function readCoverageReport(file) {
    if (!existsSync(file)) fail(`missing coverage report: ${path.relative(pluginRoot, file)}`)
    try {
        return parseCoverageReport(readFileSync(file, "utf8"))
    } catch (error) {
        const reason = error instanceof Error ? error.message : String(error)
        fail(`cannot parse ${path.relative(pluginRoot, file)}: ${reason}`)
    }
}

/**
 * @param {FileCoverage} fileCoverage
 * @returns {number}
 */
function coveredLines(fileCoverage) {
    return Object.values(fileCoverage.getLineCoverage()).filter((hits) => hits > 0).length
}

/**
 * @param {FileCoverage} fileCoverage
 * @returns {number}
 */
function totalLines(fileCoverage) {
    return Object.keys(fileCoverage.getLineCoverage()).length
}

/**
 * @param {string} dir
 * @returns {string[]}
 */
function sourceFiles(dir) {
    /** @type {string[]} */
    const found = []
    for (const entry of readdirSync(dir, { withFileTypes: true })) {
        const full = path.join(dir, entry.name)
        if (entry.isDirectory()) {
            found.push(...sourceFiles(full))
        } else if (
            entry.isFile() &&
            (entry.name.endsWith(".ts") || entry.name.endsWith(".tsx") || entry.name.endsWith(".js"))
        ) {
            found.push(full)
        }
    }
    return found
}

/**
 * Collects the hand-written source files from one directory or a list of
 * directories. The plugin's TypeScript modules live under src and its
 * zero-build Psychoscript GUI modules live under gui, so both roots feed the
 * missing-file and expected-file checks.
 *
 * @param {string | readonly string[]} sourceDirs
 * @returns {string[]}
 */
function collectSourceFiles(sourceDirs) {
    const dirs = typeof sourceDirs === "string" ? [sourceDirs] : [...sourceDirs]
    /** @type {string[]} */
    const found = []
    for (const dir of dirs) {
        found.push(...sourceFiles(dir))
    }
    return found
        .map((file) => path.resolve(file))
        .filter((file) => !isGeneratedSettingsCopy(file))
        .sort()
}

/**
 * @param {import("typescript").Statement} statement
 * @returns {boolean}
 */
function isNoRuntimeEffect(statement) {
    if (ts.isEmptyStatement(statement)) return true
    if (
        ts.isExpressionStatement(statement) &&
        ts.isStringLiteral(statement.expression) &&
        statement.expression.text === "use strict"
    ) {
        return true
    }
    if (
        ts.isExportDeclaration(statement) &&
        !statement.moduleSpecifier &&
        (!statement.exportClause ||
            (ts.isNamedExports(statement.exportClause) && statement.exportClause.elements.length === 0))
    ) {
        return true
    }
    return false
}

/**
 * A declaration-only module is a file whose TypeScript emit contains no
 * runtime statements: interfaces, type aliases, `declare` declarations and
 * type-only imports/exports only. The emitter is the authority here; a file
 * that emits even one runtime statement is never considered declaration-only.
 * A module with syntax errors is kept so the failure stays visible.
 *
 * @param {string} sourceText
 * @param {string} [fileName]
 * @returns {boolean}
 */
export function isDeclarationOnlyModule(sourceText, fileName = "module.ts") {
    const transpiled = ts.transpileModule(sourceText, {
        fileName,
        reportDiagnostics: true,
        compilerOptions: {
            target: ts.ScriptTarget.ES2022,
            module: ts.ModuleKind.ESNext,
            jsx: ts.JsxEmit.Preserve,
            isolatedModules: true,
        },
    })
    if (transpiled.diagnostics && transpiled.diagnostics.length > 0) return false
    const emitted = ts.createSourceFile(
        "emitted.js",
        transpiled.outputText,
        ts.ScriptTarget.ES2022,
        false,
        ts.ScriptKind.JS,
    )
    return emitted.statements.every(isNoRuntimeEffect)
}

/**
 * @param {FileCoverage} fileCoverage
 * @returns {boolean}
 */
function isAllSourcePlaceholder(fileCoverage) {
    if (!("all" in fileCoverage)) return false
    return fileCoverage.all === true
}

/**
 * @param {FileCoverage} vitestFile
 * @param {FileCoverage} nodeFile
 * @returns {FileCoverage}
 */
function preferCoverageFile(vitestFile, nodeFile) {
    const vitestCovered = coveredLines(vitestFile)
    const nodeCovered = coveredLines(nodeFile)
    if (vitestCovered > nodeCovered) return vitestFile
    if (vitestCovered === nodeCovered && totalLines(vitestFile) > totalLines(nodeFile)) return vitestFile
    return nodeFile
}

/**
 * Merges the Vitest V8 map and the c8 all-source map into one authoritative
 * map. Vitest remaps V8 data through the Vite transform and reports AST-level
 * statements, functions and branches. c8 remaps raw V8 data from node:test and
 * reports line-level statements. Merging those two maps by id mixes unrelated
 * positions and corrupts the counts, so each file is taken from the runner that
 * actually exercised it. Ties (including fully uncovered files) use c8 because
 * `c8 --all --src src --src gui` carries the complete all-source denominator.
 *
 * Files that c8 only knows through its synthetic all-source placeholder and
 * that emit no runtime statements are declaration-only modules. They are
 * removed from the denominator and returned separately so the caller can list
 * them explicitly. The missing-file list is computed before that removal so a
 * source file absent from both authoritative reports still fails the gate.
 *
 * @param {CoverageMapData} vitestReportData
 * @param {CoverageMapData} nodeReportData
 * @param {string | readonly string[]} sourceDirs
 * @returns {{ merged: CoverageMap; omitted: string[]; missing: string[] }}
 */
export function mergeCoverageReports(vitestReportData, nodeReportData, sourceDirs) {
    const vitest = libCoverage.createCoverageMap(vitestReportData)
    const node = libCoverage.createCoverageMap(nodeReportData)
    const merged = libCoverage.createCoverageMap({})
    const vitestFiles = new Set(vitest.files())
    const nodeFiles = new Set(node.files())
    const files = new Set([...vitestFiles, ...nodeFiles])
    for (const file of files) {
        if (isGeneratedSettingsCopy(file)) continue
        const vitestFile = vitestFiles.has(file) ? vitest.fileCoverageFor(file) : undefined
        const nodeFile = nodeFiles.has(file) ? node.fileCoverageFor(file) : undefined
        if (vitestFile && nodeFile) {
            merged.addFileCoverage(preferCoverageFile(vitestFile, nodeFile))
        } else if (vitestFile) {
            merged.addFileCoverage(vitestFile)
        } else if (nodeFile) {
            merged.addFileCoverage(nodeFile)
        }
    }

    const allSourceFiles = collectSourceFiles(sourceDirs)
    const missing = allSourceFiles.filter((file) => !merged.files().includes(file))

    /** @type {string[]} */
    const omitted = []
    for (const file of allSourceFiles) {
        if (!merged.files().includes(file)) continue
        const fileCoverage = merged.fileCoverageFor(file)
        // A module that actually executed always has real V8 coverage. Only
        // c8's all-source placeholder can describe a module with no runtime
        // execution, and only the emitter can prove it is declaration-only.
        if (!isAllSourcePlaceholder(fileCoverage)) continue
        let sourceText
        try {
            sourceText = readFileSync(file, "utf8")
        } catch {
            continue
        }
        if (!isDeclarationOnlyModule(sourceText, file)) continue
        omitted.push(file)
    }

    const omittedFiles = new Set(omitted)
    merged.filter((file) => !omittedFiles.has(file))
    return { merged, omitted, missing }
}

/**
 * Returns files in a merged report that are outside the declared product
 * source roots. A tooling file that leaks into either runner's report would
 * otherwise be enforced as product code (or hide behind an unrelated gate), so
 * the merge rejects it instead of silently widening its boundary.
 *
 * @param {CoverageMap} coverageMap
 * @param {string | readonly string[]} sourceDirs
 * @returns {string[]}
 */
export function unexpectedMergedFiles(coverageMap, sourceDirs) {
    const allowed = new Set(collectSourceFiles(sourceDirs))
    return coverageMap
        .files()
        .filter((file) => !allowed.has(path.resolve(file)) && !isGeneratedSettingsCopy(file))
        .sort()
}

/**
 * @param {string[]} failures
 * @param {string} scope
 * @param {CoverageSummaryData} summary
 * @returns {void}
 */
function appendMetricFailures(failures, scope, summary) {
    for (const metric of COVERAGE_METRICS) {
        const totals = summary[metric]
        if (totals.covered === totals.total) continue
        failures.push(
            `${scope} ${metric}: ${totals.covered}/${totals.total} (${totals.pct}%), required ${REQUIRED_COVERAGE}%`,
        )
    }
}

/**
 * Enforces the all-source floor on the merged report. The check is
 * count-based, not percentage-based, so a value that rounds to 100% still
 * fails when even one statement, branch, function, or line is uncovered. It
 * also fails closed when an expected source file is absent from the merged
 * report. Each failure names the scope (total or file) and the metric.
 *
 * @param {CoverageMap} coverageMap
 * @param {Iterable<string>} expectedFiles
 * @returns {string[]}
 */
export function verifyCoverage(coverageMap, expectedFiles) {
    /** @type {string[]} */
    const failures = []
    const coveredFiles = new Set(coverageMap.files())
    const expected = [...expectedFiles].map((file) => path.resolve(file)).sort()
    for (const file of expected) {
        if (!coveredFiles.has(file)) failures.push(`missing from the all-source report: ${file}`)
    }
    appendMetricFailures(failures, "total", coverageMap.getCoverageSummary())
    for (const file of coverageMap.files().sort()) {
        appendMetricFailures(failures, file, coverageMap.fileCoverageFor(file).toSummary())
    }
    return failures
}

function run() {
    const { merged, omitted, missing } = mergeCoverageReports(
        readCoverageReport(vitestReport),
        readCoverageReport(nodeReport),
        sourceRoots,
    )

    const unexpected = unexpectedMergedFiles(merged, sourceRoots)
    if (unexpected.length > 0) {
        fail(
            `merged report contains ${unexpected.length} file(s) outside the product source roots ` +
                `(${sourceRoots.map((root) => path.relative(pluginRoot, root)).join(", ")}):\n${unexpected
                    .map((file) => `  ${path.relative(pluginRoot, file)}`)
                    .join("\n")}\n` +
                "Tooling and harness coverage is enforced by the dedicated guard and harness gates.",
        )
    }

    if (missing.length > 0) {
        fail(
            `all-source report is missing ${missing.length} file(s):\n${missing
                .map((file) => `  ${path.relative(pluginRoot, file)}`)
                .join("\n")}`,
        )
    }

    // mergeCoverageReports already failed above when a source file is absent
    // from both authoritative reports, before declaration-only omission. The
    // threshold gate therefore checks the remaining (non-omitted) files.
    const expectedFiles = collectSourceFiles(sourceRoots).filter((file) => !omitted.includes(file))
    const failures = verifyCoverage(merged, expectedFiles)
    if (failures.length > 0) {
        fail(
            `coverage gate failed: every included file and the total must reach ${REQUIRED_COVERAGE}% on ${COVERAGE_METRICS.join(", ")}:\n${failures
                .map((failure) => `  ${failure}`)
                .join("\n")}`,
        )
    }

    if (omitted.length > 0) {
        console.log(
            `coverage-merge: omitted ${omitted.length} declaration-only module(s) from the merged denominator (no executable statements emitted):`,
        )
        for (const file of omitted) {
            console.log(`  ${path.relative(pluginRoot, file)}`)
        }
    }

    mkdirSync(outputDir, { recursive: true })
    const context = libReport.createContext({ dir: outputDir, coverageMap: merged })
    for (const reporter of REPORTERS) {
        reports.create(reporter, {}).execute(context)
    }

    for (const report of EXPECTED_REPORTS) {
        if (!existsSync(path.join(outputDir, report))) fail(`reporter did not write ${report}`)
    }
}

if (process.argv[1] && path.resolve(process.argv[1]) === modulePath) {
    run()
}
