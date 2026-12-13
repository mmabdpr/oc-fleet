export interface ExchangeRateSource {
    /** Returns the base-currency rate for a currency code. */
    rateFor(currency: string): number
}
