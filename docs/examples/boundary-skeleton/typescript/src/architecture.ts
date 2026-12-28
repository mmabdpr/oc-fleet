const OWNED_PORTS: ReadonlySet<string> = new Set(["ExchangeRateSource"])

const COMMENT_OR_STRING = /\/\/[^\n]*|\/\*[\s\S]*?\*\/|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|`(?:\\.|[^`\\])*`/g
const IMPLEMENTS_PATTERN = /\bimplements\s+[^{]+/g
const FIELD_PATTERN = /\b(?:(?:readonly)\s+)?static\s+(?:(?:readonly)\s+)?#?[A-Za-z_$][\w$]*\s*[:=]/g
const ACCESSOR_PATTERN = /\bstatic\s+(?:get|set)\s+[A-Za-z_$][\w$]*\s*\(/g

/**
 * Removes comments and string literals before the text scan. A class body that
 * only mentions `implements` in a comment or a string is not a declaration.
 */
const stripCommentsAndStrings = (source: string): string => source.replace(COMMENT_OR_STRING, " ")

/**
 * Returns a violation for every interface a double declares outside the owned
 * ports. The whole `implements` clause is read, so an unowned interface is
 * rejected in any position, not only when it comes first.
 */
export function unownedMockViolations(source: string): readonly string[] {
    return [...stripCommentsAndStrings(source).matchAll(IMPLEMENTS_PATTERN)]
        .map((match) => match[0])
        .flatMap((declaration) => declaration.replace(/^implements\s+/, "").split(","))
        .map((name) => name.trim().replace(/<[\s\S]*$/, ""))
        .filter((name) => !OWNED_PORTS.has(name))
        .map((name) => `test double implements ${name}, which is not an owned port`)
}

/**
 * Returns a violation for every non-readonly static field or static accessor.
 * Both `static readonly` and `readonly static` are accepted; `static #field`
 * is a field like any other.
 */
export function staticMutableViolations(source: string): readonly string[] {
    const stripped = stripCommentsAndStrings(source)
    const fields = [...stripped.matchAll(FIELD_PATTERN)]
        .map((match) => match[0])
        .filter((declaration) => !/\breadonly\s/.test(declaration))
        .map((declaration) => declaration.replace(/^(?:readonly\s+)?static\s+/, "").replace(/\s*[:=]$/, ""))
    const accessors = [...stripped.matchAll(ACCESSOR_PATTERN)]
        .map((match) => match[0])
        .map((declaration) => declaration.replace(/^static\s+(?:get|set)\s+/, "").replace(/\s*\($/, ""))
    return [...fields, ...accessors].map((name) => `static mutable member ${name} is not allowed`)
}
