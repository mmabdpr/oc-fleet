import type { ExchangeRateSource } from "../src/ports/exchange-rate-source.ts"

/**
 * Owned test double: it wraps our narrow port, never a third-party type, so the
 * architecture guard accepts it.
 */
export class FakeExchangeRateSource implements ExchangeRateSource {
    private readonly rates: Readonly<Record<string, number>> | null

    constructor(rates: Readonly<Record<string, number>> | null) {
        this.rates = rates
    }

    rateFor(currency: string): number {
        if (this.rates === null) {
            throw new Error("Rate source has no rate table.")
        }

        const rate = this.rates[currency]
        if (rate === undefined) {
            throw new Error(`Unknown currency: ${currency}`)
        }

        return rate
    }
}

/** Owned recording double used by the collaboration test. */
export class RecordingExchangeRateSource implements ExchangeRateSource {
    readonly requested: string[] = []
    private readonly rates: Readonly<Record<string, number>>

    constructor(rates: Readonly<Record<string, number>>) {
        this.rates = rates
    }

    rateFor(currency: string): number {
        this.requested.push(currency)
        const rate = this.rates[currency]
        if (rate === undefined) {
            throw new Error(`Unknown currency: ${currency}`)
        }
        return rate
    }
}
