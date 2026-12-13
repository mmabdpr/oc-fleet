const OWNED_PORTS: readonly string[] = ["ExchangeRateSource"]

const FIELD_PATTERN = /\bstatic\s+(?!readonly\b)([A-Za-z_$][\w$]*)\s*[:=]/g
const ACCESSOR_PATTERN = /\bstatic\s+(?:get|set)\s+([A-Za-z_$][\w$]*)\s*\(/g

/** Returns a violation for every interface a double declares outside the owned ports. */
export function unownedMockViolations(source: string): readonly string[] {
    return [...source.matchAll(/\bimplements\s+([A-Za-z_$][\w$]*)/g)]
        .map((match) => match[1]!)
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
