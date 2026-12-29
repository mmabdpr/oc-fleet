// Mirror of the engine's acceptance decision for the fleet config file.
//
// The engine owns config validation. The plugin must adopt a config revision
// for model routing only when the engine would also accept it, otherwise the
// two halves of one process run on different configs. The RPC contract carries
// no acceptance verdict, so this module mirrors the engine rule: a strict JSON
// reader that allows comments and trailing commas (the engine reader options),
// typed binding that validates every occurrence of a repeated or
// case-different member and lets the last occurrence win, and the engine's
// semantic checks. Both sides are pinned to the same shared config acceptance
// vectors (see the plugin and engine parity tests).

type Shape = "int" | "bool" | "string" | "strings" | { [key: string]: Shape }

type JsonNode =
    | { type: "null" }
    | { type: "bool" }
    | { type: "number"; raw: string }
    | { type: "string"; value: string }
    | { type: "array"; items: JsonNode[] }
    | { type: "object"; members: { name: string; value: JsonNode }[] }

/** Roles of the agent model section, in engine order. */
export const AGENT_ROLE_KEYS = ["fleet", "fleet-loop", "worker", "reviewer", "verifier", "scout"] as const

/** Effective agent model strings after binding; null when the role is unset. */
export type AgentModelBinding = Record<(typeof AGENT_ROLE_KEYS)[number], string | null>

export type ConfigDecision = { accepted: false } | { accepted: true; agentModels: AgentModelBinding | undefined }

const EFFORT_ORDER = ["minimal", "low", "medium", "high", "xhigh", "max"]
const EFFORT_PIN_ROLES = ["review_primary", "review_secondary", "review_fallback", "architect"]
const MAX_DEPTH = 64
const INT_MIN = -2147483648n
const INT_MAX = 2147483647n
const INTEGER_TOKEN = /^-?(0|[1-9][0-9]*)$/
const NUMBER_TOKEN = /-?(0|[1-9][0-9]*)(\.[0-9]+)?([eE][+-]?[0-9]+)?/y
/** A UTF-16 high surrogate without a following low one, or a low surrogate without a preceding high one. */
const UNPAIRED_SURROGATE = /[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]/
/** Characters .NET `char.IsWhiteSpace` accepts (differs from JavaScript: U+0085 yes, U+FEFF no). */
export const NET_WHITESPACE = /[\t-\r \u0085\u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000]/

const SHAPE: Record<string, Shape> = {
    schema: "int",
    base_branch: "string",
    base_ref: "string",
    wip: { doing: "int" },
    lease_minutes: "int",
    max_attempts: "int",
    owner_idle_grace_minutes: "int",
    loop_stall_minutes: "int",
    loop_refresh_age_minutes: "int",
    loop_refresh_max_tokens: "int",
    loop_refresh_max_deferral_minutes: "int",
    poll_seconds: "int",
    tick_minutes: "int",
    max_tick_minutes: "int",
    max_session_ticks: "int",
    auto_promote_local: "bool",
    integration_test: "string",
    verify_risky: "bool",
    max_output_chars: "int",
    worktree_dir: "string",
    integration_dir: "string",
    quota_cache_seconds: "int",
    quota_probe: "strings",
    quota_status_keys: { primary: "string", secondary: "string" },
    review_models: { primary: "string", secondary: "string", fallback: "string" },
    agent_models: {
        fleet: "string",
        "fleet-loop": "string",
        worker: "string",
        reviewer: "string",
        verifier: "string",
        scout: "string",
    },
    effort_levels: "strings",
    effort_pins: {
        review_primary: "string",
        review_secondary: "string",
        review_fallback: "string",
        architect: "string",
    },
    opencode_bin: "string",
    agent_name: "string",
    mutation_gate: "string",
    delivery_body: {
        enabled: "bool",
        placeholder_patterns: "strings",
        path_patterns: "strings",
        min_prose_chars: "int",
    },
}

class SyntaxFailure extends Error {}

/**
 * Strict JSON reader with the engine's reader options: JSON whitespace only,
 * `//` comments that end at a line feed or carriage return and may not contain U+2028/U+2029, comments only where a value or separator may follow (never between a member name and its colon), block comments that must terminate,
 * and a trailing comma only after at least one element.
 */
class Reader {
    private index = 0
    private readonly text: string

    constructor(text: string) {
        this.text = text
    }

    document(): JsonNode {
        this.skip()
        const node = this.value(0)
        this.skip()
        if (this.index < this.text.length) {
            throw new SyntaxFailure("trailing content")
        }
        return node
    }

    /** Skip whitespace and comments; with `plain` only JSON whitespace (no comment is allowed there). */
    private skip(plain = false): void {
        for (;;) {
            const ch = this.text[this.index]
            if (ch === " " || ch === "\t" || ch === "\r" || ch === "\n") {
                this.index++
            } else if (plain || !this.skipComment(ch)) {
                return
            }
        }
    }

    private skipComment(ch: string | undefined): boolean {
        if (ch === "/" && this.text[this.index + 1] === "/") {
            let end = this.index + 2
            while (end < this.text.length && this.text[end] !== "\n" && this.text[end] !== "\r") {
                if (this.text[end] === "\u2028" || this.text[end] === "\u2029") {
                    throw new SyntaxFailure("line separator in comment")
                }
                end++
            }
            this.index = end
            return true
        }
        if (ch === "/" && this.text[this.index + 1] === "*") {
            const end = this.text.indexOf("*/", this.index + 2)
            if (end < 0) {
                throw new SyntaxFailure("unterminated comment")
            }
            this.index = end + 2
            return true
        }
        if (ch === "/") {
            throw new SyntaxFailure("stray slash")
        }
        return false
    }

    private value(depth: number): JsonNode {
        const ch = this.text[this.index]
        if (ch === "{") {
            return this.object(depth + 1)
        }
        if (ch === "[") {
            return this.array(depth + 1)
        }
        if (ch === '"') {
            return { type: "string", value: this.string() }
        }
        for (const [literal, node] of [
            ["null", { type: "null" }],
            ["true", { type: "bool" }],
            ["false", { type: "bool" }],
        ] as const) {
            if (this.text.startsWith(literal, this.index)) {
                this.index += literal.length
                return node
            }
        }
        NUMBER_TOKEN.lastIndex = this.index
        const match = NUMBER_TOKEN.exec(this.text)
        if (match === null) {
            throw new SyntaxFailure("unexpected token")
        }
        this.index += match[0].length
        return { type: "number", raw: match[0] }
    }

    private object(depth: number): JsonNode {
        this.enter(depth)
        const members: { name: string; value: JsonNode }[] = []
        this.index++
        this.skip()
        while (this.text[this.index] !== "}") {
            if (this.text[this.index] !== '"') {
                throw new SyntaxFailure("expected a member name")
            }
            const name = this.string()
            this.skip(true)
            this.expect(":")
            this.skip()
            members.push({ name, value: this.value(depth) })
            this.skip()
            if (this.text[this.index] === ",") {
                this.index++
                this.skip()
            } else if (this.text[this.index] !== "}") {
                throw new SyntaxFailure("expected , or }")
            }
        }
        this.index++
        return { type: "object", members }
    }

    private array(depth: number): JsonNode {
        this.enter(depth)
        const items: JsonNode[] = []
        this.index++
        this.skip()
        while (this.text[this.index] !== "]") {
            items.push(this.value(depth))
            this.skip()
            if (this.text[this.index] === ",") {
                this.index++
                this.skip()
            } else if (this.text[this.index] !== "]") {
                throw new SyntaxFailure("expected , or ]")
            }
        }
        this.index++
        return { type: "array", items }
    }

    private enter(depth: number): void {
        if (depth > MAX_DEPTH) {
            throw new SyntaxFailure("too deep")
        }
    }

    private expect(ch: string): void {
        if (this.text[this.index] !== ch) {
            throw new SyntaxFailure(`expected ${ch}`)
        }
        this.index++
    }

    private string(): string {
        let out = ""
        this.index++
        for (;;) {
            const ch = this.text.charAt(this.index)
            if (ch < " ") {
                throw new SyntaxFailure("bad string")
            }
            this.index++
            if (ch === '"') {
                return out
            }
            if (ch !== "\\") {
                out += ch
                continue
            }
            const escape = this.text[this.index++]
            const simple = { '"': '"', "\\": "\\", "/": "/", b: "\b", f: "\f", n: "\n", r: "\r", t: "\t" }[escape]
            if (simple !== undefined) {
                out += simple
            } else if (escape === "u" && /^[0-9a-fA-F]{4}$/.test(this.text.slice(this.index, this.index + 4))) {
                out += String.fromCharCode(Number.parseInt(this.text.slice(this.index, this.index + 4), 16))
                this.index += 4
            } else {
                throw new SyntaxFailure("bad escape")
            }
        }
    }
}

/** Ordinal case folding per UTF-16 unit, as the engine's property matching does. */
function fold(name: string): string {
    return name
        .split("")
        .map((unit) => {
            const upper = unit.toUpperCase()
            return upper.length === 1 ? upper : unit
        })
        .join("")
}

interface Member {
    name: string
    value: JsonNode
}

function occurrences(members: Member[], name: string): JsonNode[] {
    const key = fold(name)
    return members.filter((member) => fold(member.name) === key).map((member) => member.value)
}

/** The occurrence the engine's binder keeps: the last one. */
function effective(members: Member[], name: string): JsonNode | undefined {
    return occurrences(members, name).at(-1)
}

function fits(node: JsonNode, shape: Shape): boolean {
    if (typeof shape === "object") {
        return node.type === "null" || (node.type === "object" && sectionFits(node.members, shape))
    }
    switch (shape) {
        case "int":
            return (
                node.type === "number" &&
                INTEGER_TOKEN.test(node.raw) &&
                BigInt(node.raw) >= INT_MIN &&
                BigInt(node.raw) <= INT_MAX
            )
        case "bool":
            return node.type === "bool"
        case "string":
            return node.type === "null" || (node.type === "string" && !UNPAIRED_SURROGATE.test(node.value))
        default:
            return (
                node.type === "null" ||
                (node.type === "array" &&
                    node.items.every(
                        (item) =>
                            item.type === "null" || (item.type === "string" && !UNPAIRED_SURROGATE.test(item.value)),
                    ))
            )
    }
}

/**
 * Member names and bound strings are transcoded by the engine, which rejects an
 * unpaired surrogate; values the binder skips are never transcoded and stay accepted.
 */
function sectionFits(members: Member[], shapes: Record<string, Shape>): boolean {
    return (
        members.every((member) => !UNPAIRED_SURROGATE.test(member.name)) &&
        Object.keys(shapes).every((name) => occurrences(members, name).every((node) => fits(node, shapes[name])))
    )
}

const text = (node: JsonNode | undefined): string | null => (node?.type === "string" ? node.value : null)

function modelReferenceFits(value: string | null): boolean {
    if (value === null) {
        return true
    }
    if (value.length === 0 || NET_WHITESPACE.test(value)) {
        return false
    }
    const hash = value.indexOf("#")
    const spec = hash < 0 ? value : value.slice(0, hash)
    if (hash >= 0 && hash === value.length - 1) {
        return false
    }
    const slash = spec.indexOf("/")
    return slash > 0 && slash !== spec.length - 1
}

function effortFits(root: Member[]): boolean {
    const levelsNode = effective(root, "effort_levels")
    const levels = levelsNode?.type === "array" ? levelsNode.items.map(text) : ["low", "medium", "high"]
    if (levels.length === 0) {
        return false
    }
    const seen = new Set<string>()
    let lastKnown = -1
    for (const level of levels) {
        if (
            level === null ||
            level.length === 0 ||
            NET_WHITESPACE.test(level) ||
            level.includes("#") ||
            seen.has(level)
        ) {
            return false
        }
        seen.add(level)
        const known = EFFORT_ORDER.indexOf(level)
        if (known >= 0) {
            if (known < lastKnown) {
                return false
            }
            lastKnown = known
        }
    }
    const pins = effective(root, "effort_pins")
    if (pins?.type !== "object") {
        return true
    }
    return EFFORT_PIN_ROLES.every((role) => {
        const pin = text(effective(pins.members, role))
        return pin === null || seen.has(pin)
    })
}

/** Decide whether the engine would accept this config text and bind its routing section. */
export function evaluateConfig(configText: string): ConfigDecision {
    let root: JsonNode
    try {
        root = new Reader(configText).document()
    } catch {
        return { accepted: false }
    }
    if (root.type === "null") {
        return { accepted: true, agentModels: undefined }
    }
    if (root.type !== "object" || !sectionFits(root.members, SHAPE)) {
        return { accepted: false }
    }
    const grace = effective(root.members, "owner_idle_grace_minutes")
    if (grace?.type === "number" && Number(grace.raw) < 1) {
        return { accepted: false }
    }
    const section = effective(root.members, "agent_models")
    let agentModels: AgentModelBinding | undefined
    if (section?.type === "object") {
        const binding = Object.fromEntries(
            AGENT_ROLE_KEYS.map((role) => [role, text(effective(section.members, role))]),
        ) as AgentModelBinding
        if (!AGENT_ROLE_KEYS.every((role) => modelReferenceFits(binding[role]))) {
            return { accepted: false }
        }
        agentModels = binding
    }
    return effortFits(root.members) ? { accepted: true, agentModels } : { accepted: false }
}

/** Decode config bytes like the engine's file read: strip a BOM and honor UTF-16/UTF-32 marks. */
export function decodeConfigBytes(bytes: Uint8Array): string {
    const at = (index: number): number => bytes[index] ?? -1
    const utf32 = decodeUtf32Bom(bytes, at)
    if (utf32 !== undefined) return utf32
    const utf16 = decodeUtf16Bom(bytes, at)
    if (utf16 !== undefined) return utf16
    const start = at(0) === 0xef && at(1) === 0xbb && at(2) === 0xbf ? 3 : 0
    return new TextDecoder("utf-8", { ignoreBOM: true }).decode(bytes.subarray(start))
}

function decodeUtf32Bom(bytes: Uint8Array, at: (index: number) => number): string | undefined {
    if (at(0) === 0xff && at(1) === 0xfe && at(2) === 0 && at(3) === 0) {
        return decodeUtf32(bytes, 4, true)
    }
    if (at(0) === 0 && at(1) === 0 && at(2) === 0xfe && at(3) === 0xff) {
        return decodeUtf32(bytes, 4, false)
    }
    return undefined
}

function decodeUtf16Bom(bytes: Uint8Array, at: (index: number) => number): string | undefined {
    if (at(0) === 0xff && at(1) === 0xfe) {
        return new TextDecoder("utf-16le", { ignoreBOM: true }).decode(bytes.subarray(2))
    }
    if (at(0) === 0xfe && at(1) === 0xff) {
        const body = Uint8Array.from(bytes.subarray(2))
        for (let i = 0; i + 1 < body.length; i += 2) {
            const first = body[i]
            body[i] = body[i + 1]
            body[i + 1] = first
        }
        return new TextDecoder("utf-16le", { ignoreBOM: true }).decode(body)
    }
    return undefined
}

function decodeUtf32(bytes: Uint8Array, start: number, littleEndian: boolean): string {
    const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength)
    let out = ""
    let i = start
    for (; i + 4 <= bytes.length; i += 4) {
        const point = view.getUint32(i, littleEndian)
        out += point > 0x10ffff || (point >= 0xd800 && point <= 0xdfff) ? "\ufffd" : String.fromCodePoint(point)
    }
    return i < bytes.length ? out + "\ufffd" : out
}
