import type { OrderSummary } from "../read-model.ts"

/**
 * The narrow read port a query handler depends on. It has no mutation method,
 * so a query cannot grow a write side by receiving this interface.
 */
export interface OrderReadStore {
    list(): readonly OrderSummary[]
}
