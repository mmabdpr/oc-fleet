import { readFileSync } from "node:fs"
import type { ExchangeRateSource } from "./ports/exchange-rate-source.ts"

/**
 * Adapter over the real filesystem boundary. File access, JSON parsing, and
 * error translation live here so the application only sees the port.
 */
export class FileExchangeRateSource implements ExchangeRateSource {
    private readonly path: string

    constructor(path: string) {
        this.path = path
    }

    rateFor(currency: string): number {
        const parsed: unknown = JSON.parse(readFileSync(this.path, "utf8"))

        if (parsed === null) {
            throw new Error("Rate file has no rate table.")
        }

        const rate = (parsed as Record<string, number>)[currency]
        if (rate === undefined) {
            throw new Error(`Unknown currency: ${currency}`)
        }

        return rate
    }
}
