const OWNED_PORTS: readonly string[] = ["ExchangeRateSource"]

const IMPLEMENTS_PATTERN = /\bimplements\s+([^{]+)/g
const FIELD_PATTERN = /\bstatic\s+(?!readonly\b)([A-Za-z_$][\w$]*)\s*[:=]/g
const ACCESSOR_PATTERN = /\bstatic\s+(?:get|set)\s+([A-Za-z_$][\w$]*)\s*\(/g

/**
 * Returns a violation for every interface a double declares outside the owned
 * ports. The whole `implements` clause is read, so an unowned interface is
 * rejected in any position, not only when it comes first.
 */
export function unownedMockViolations(source: string): readonly string[] {
    return [...source.matchAll(IMPLEMENTS_PATTERN)]
        .flatMap((match) => match[1]!.split(","))
        .map((name) => name.trim().split("<")[0]!)
        .filter((name) => !OWNED_PORTS.includes(name))
        .map((name) => `test double implements ${name}, which is not an owned port`)
}

/** Returns a violation for every non-readonly static field or static accessor. */
export function staticMutableViolations(source: string): readonly string[] {
    const fields = [...source.matchAll(FIELD_PATTERN)].map((match) => match[1]!)
    const accessors = [...source.matchAll(ACCESSOR_PATTERN)].map((match) => match[1]!)
    return [...fields, ...accessors].map(
        (name) => `static mutable member ${name} is not allowed`,
    )
}
