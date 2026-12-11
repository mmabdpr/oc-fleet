import { existsSync, mkdirSync, readFileSync, readdirSync } from "node:fs"
import path from "node:path"
import { fileURLToPath } from "node:url"
import libCoverage from "istanbul-lib-coverage"
import libReport from "istanbul-lib-report"
import reports from "istanbul-reports"

const pluginRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..")
const vitestReport = path.join(pluginRoot, "coverage/vitest/coverage-final.json")
const nodeReport = path.join(pluginRoot, "coverage/node/coverage-final.json")
const outputDir = path.join(pluginRoot, "coverage")
const sourceRoot = path.join(pluginRoot, "src")

function fail(message) {
    console.error(`coverage-merge: ${message}`)
    process.exit(1)
}

function readCoverageMap(file) {
    if (!existsSync(file)) fail(`missing coverage report: ${path.relative(pluginRoot, file)}`)
    let json
    try {
        json = JSON.parse(readFileSync(file, "utf8"))
    } catch (error) {
        fail(`cannot parse ${path.relative(pluginRoot, file)}: ${error.message}`)
    }
    return libCoverage.createCoverageMap(json)
}

function coveredLines(fileCoverage) {
    return Object.values(fileCoverage.getLineCoverage()).filter((hits) => hits > 0).length
}

function totalLines(fileCoverage) {
    return Object.keys(fileCoverage.getLineCoverage()).length
}

function sourceFiles(dir) {
    const found = []
    for (const entry of readdirSync(dir, { withFileTypes: true })) {
        const full = path.join(dir, entry.name)
        if (entry.isDirectory()) {
            found.push(...sourceFiles(full))
        } else if (entry.isFile() && (entry.name.endsWith(".ts") || entry.name.endsWith(".tsx"))) {
            found.push(full)
        }
    }
    return found
}

const vitest = readCoverageMap(vitestReport)
const node = readCoverageMap(nodeReport)

// Vitest remaps V8 data through the Vite transform and reports AST-level
// statements, functions and branches. c8 remaps raw V8 data from node:test and
// reports line-level statements. Merging those two maps by id mixes unrelated
// positions and corrupts the counts, so each file is taken from the runner that
// actually exercised it. Ties (including fully uncovered files) use c8 because
// `c8 --all --src src` carries the complete all-source denominator.
const merged = libCoverage.createCoverageMap({})
const vitestFiles = new Set(vitest.files())
const nodeFiles = new Set(node.files())
const files = new Set([...vitestFiles, ...nodeFiles])
for (const file of files) {
    const vitestFile = vitestFiles.has(file) ? vitest.fileCoverageFor(file) : undefined
    const nodeFile = nodeFiles.has(file) ? node.fileCoverageFor(file) : undefined
    if (vitestFile && nodeFile) {
        const vitestCovered = coveredLines(vitestFile)
        const nodeCovered = coveredLines(nodeFile)
        const chosen =
            vitestCovered > nodeCovered ||
            (vitestCovered === nodeCovered && totalLines(vitestFile) > totalLines(nodeFile))
                ? vitestFile
                : nodeFile
        merged.addFileCoverage(chosen)
    } else {
        merged.addFileCoverage(vitestFile ?? nodeFile)
    }
}

const missing = sourceFiles(sourceRoot)
    .map((file) => path.resolve(file))
    .filter((file) => !merged.files().includes(file))
if (missing.length > 0) {
    fail(
        `all-source report is missing ${missing.length} file(s):\n${missing
            .map((file) => `  ${path.relative(pluginRoot, file)}`)
            .join("\n")}`,
    )
}

mkdirSync(outputDir, { recursive: true })
const context = libReport.createContext({ dir: outputDir, coverageMap: merged })
for (const reporter of ["text", "text-summary", "lcov", "json-summary", "json"]) {
    reports.create(reporter, {}).execute(context)
}

const expectedReports = ["lcov.info", "coverage-summary.json", "coverage-final.json"]
for (const report of expectedReports) {
    if (!existsSync(path.join(outputDir, report))) fail(`reporter did not write ${report}`)
}
