import { convertToBase } from "./money.ts"
import type { ExchangeRateSource } from "./ports/exchange-rate-source.ts"

/**
 * Application behavior. It depends on the narrow port and receives the
 * collaborator from the composition root; it never constructs an adapter.
 */
export class PriceConverter {
    private readonly rates: ExchangeRateSource

    constructor(rates: ExchangeRateSource) {
        this.rates = rates
    }

    convertToBase(amount: number, currency: string): number {
        const rate = this.rates.rateFor(currency)
        return convertToBase(amount, rate)
    }
}
