const WRITE_MODULES = new Set(["./ports/write.ts", "./write-model.ts"])
const READ_MODULES = new Set(["./ports/read.ts", "./read-model.ts"])

const isWriteModule = (specifier: string): boolean => WRITE_MODULES.has(specifier)
const isReadModule = (specifier: string): boolean => READ_MODULES.has(specifier)

/** Extracts module specifiers from static `from "..."` imports. */
export function extractImports(source: string): readonly string[] {
    return [...source.matchAll(/from\s+["']([^"']+)["']/g)]
        .map((match) => match[1])
        .filter((specifier): specifier is string => typeof specifier === "string")
}

/** Returns a violation for every write-side module a query handler imports. */
export function queryHandlerViolations(imports: readonly string[]): readonly string[] {
    return imports
        .filter(isWriteModule)
        .map((specifier) => `query handler imports ${specifier}, which is on the write side`)
}

/**
 * Returns a violation for every read-side module a command handler imports, and
 * one more when it has no write-side import at all.
 */
export function commandHandlerViolations(imports: readonly string[]): readonly string[] {
    const violations = imports
        .filter(isReadModule)
        .map((specifier) => `command handler imports ${specifier}, which is on the read side`)

    if (!imports.some(isWriteModule)) {
        violations.unshift("command handler imports no write-side module")
    }

    return violations
}
