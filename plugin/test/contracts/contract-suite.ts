import test, { type TestContext } from "node:test"

// Boundary kind (R-0003): contract suite infrastructure. A contract suite runs
// the same semantic cases against every implementation clients can receive, so
// a fake cannot drift away from the production adapter it replaces.

/** One implementation of a port plus the fixture it needs. */
export type ContractImplementation<T> = {
    readonly name: string
    create(t: TestContext): T
}

/** One semantic behavior clients rely on from a port. */
export type ContractCase<T> = {
    readonly name: string
    run(t: TestContext, subject: T): void | Promise<void>
}

/**
 * Register one test per implementation and case. Each case is a complete
 * Arrange-Act-Assert body; the factory only builds the subject, so every
 * implementation runs the exact same assertions.
 */
export function defineContractSuite<T>(
    port: string,
    implementations: readonly ContractImplementation<T>[],
    cases: readonly ContractCase<T>[],
): void {
    for (const implementation of implementations) {
        for (const contractCase of cases) {
            test(`${port} contract [${implementation.name}]: ${contractCase.name}`, async (t) => {
                const subject = implementation.create(t)
                await contractCase.run(t, subject)
            })
        }
    }
}

/** Read the Node error code a failed filesystem or process operation raised. */
export function errorCode(error: unknown): string | undefined {
    if (typeof error !== "object" || error === null || !("code" in error)) {
        return undefined
    }
    return String((error as { code?: unknown }).code)
}

/** Reject a contract fixture that hangs instead of failing the runner. */
export async function withTimeout<T>(promise: Promise<T>, label: string, ms = 5_000): Promise<T> {
    let timer: NodeJS.Timeout | undefined
    try {
        return await Promise.race([
            promise,
            new Promise<never>((_, reject) => {
                timer = setTimeout(() => reject(new Error(`timed out waiting for ${label}`)), ms)
            }),
        ])
    } finally {
        clearTimeout(timer)
    }
}
