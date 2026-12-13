import { FileExchangeRateSource } from "./file-exchange-rate-source.ts"
import { PriceConverter } from "./price-converter.ts"

/**
 * The composition root for this slice: the only place that chooses the file
 * adapter and constructs the use case. Entry points receive the converter,
 * never the adapter, and keep no business logic of their own.
 */
export function compose(rateFilePath: string): PriceConverter {
    return new PriceConverter(new FileExchangeRateSource(rateFilePath))
}
