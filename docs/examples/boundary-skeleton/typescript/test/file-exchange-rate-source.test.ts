import { describe, it } from "node:test"
import assert from "node:assert/strict"
import { mkdtempSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { dirname, join } from "node:path"
import { FileExchangeRateSource } from "../src/file-exchange-rate-source.ts"
import type { ExchangeRateSource } from "../src/ports/exchange-rate-source.ts"
import { FakeExchangeRateSource } from "./fakes.ts"

type Arrangement = {
    readonly name: string
    readonly createWithTable: (path: string) => ExchangeRateSource
    readonly createWithoutTable: (path: string) => ExchangeRateSource
}

const arrangements: readonly Arrangement[] = [
    {
        name: "fake",
        createWithTable: () => new FakeExchangeRateSource({ USD: 1.25 }),
        createWithoutTable: () => new FakeExchangeRateSource(null),
    },
    {
        name: "file",
        createWithTable: (path) => {
            writeFileSync(path, '{"USD":1.25}')
            return new FileExchangeRateSource(path)
        },
        createWithoutTable: (path) => {
            writeFileSync(path, "null")
            return new FileExchangeRateSource(path)
        },
    },
]

const createTemporaryPath = (): string =>
    join(mkdtempSync(join(tmpdir(), "boundary-skeleton-")), "rates.json")

/** Records the failure the acted-on call raised, so the assertion only inspects. */
const captureError = (act: () => number): unknown => {
    try {
        act()
        return null
    } catch (error) {
        return error
    }
}

for (const arrangement of arrangements) {
    /**
     * Contract suite: the semantic behavior every {@link ExchangeRateSource}
     * implementation must honor. The fake and the real file adapter both run it.
     */
    describe(`exchange rate source contract [${arrangement.name}]`, () => {
        it("returns the rate for a known currency", () => {
            // Arrange
            const path = createTemporaryPath()
            const source = arrangement.createWithTable(path)

            try {
                // Act
                const rate = source.rateFor("USD")

                // Assert
                assert.equal(rate, 1.25)
            } finally {
                rmSync(dirname(path), { recursive: true, force: true })
            }
        })

        it("rejects a currency with no rate", () => {
            // Arrange
            const path = createTemporaryPath()
            const source = arrangement.createWithTable(path)

            try {
                // Act
                const error = captureError(() => source.rateFor("EUR"))

                // Assert
                assert.match(String(error), /EUR/)
            } finally {
                rmSync(dirname(path), { recursive: true, force: true })
            }
        })

        it("rejects a missing rate table", () => {
            // Arrange
            const path = createTemporaryPath()
            const source = arrangement.createWithoutTable(path)

            try {
                // Act
                const error = captureError(() => source.rateFor("USD"))

                // Assert
                assert.match(String(error), /no rate table/)
            } finally {
                rmSync(dirname(path), { recursive: true, force: true })
            }
        })
    })
}
