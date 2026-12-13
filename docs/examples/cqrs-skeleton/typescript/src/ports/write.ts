import type { Order } from "../write-model.ts"

/**
 * The narrow write port a command handler depends on. It has no read method, so
 * a command cannot grow a read side by receiving this interface.
 */
export interface OrderWriteStore {
    save(order: Order): void
}
