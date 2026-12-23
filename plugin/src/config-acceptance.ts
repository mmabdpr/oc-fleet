// Mirror of the engine's acceptance decision for `.fleet/config.json`.
//
// The engine owns config validation (FleetConfig.Parse). The plugin must adopt
// a config revision for model routing only when the engine would also accept
// it, otherwise the two halves of one process run on different configs. The
// RPC contract carries no acceptance verdict, so this module mirrors the
// engine rule and both sides are pinned to the same vectors in
// spec/config/acceptance.v1.json (see config-acceptance.test.ts and
// ConfigAcceptanceParityTests.cs).

type Shape = "int" | "bool" | "string" | "strings" | { [key: string]: Shape }

const EFFORT_ORDER = ["minimal", "low", "medium", "high", "xhigh", "max"]
const EFFORT_PIN_ROLES = ["review_primary", "review_secondary", "review_fallback", "architect"]

const SHAPE: { [key: string]: Shape } = {
    schema: "int",
    base_branch: "string",
    base_ref: "string",
    wip: { doing: "int" },
    lease_minutes: "int",
    max_attempts: "int",
    owner_idle_grace_minutes: "int",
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
    delivery_body: {
        enabled: "bool",
        placeholder_patterns: "strings",
        path_patterns: "strings",
        min_prose_chars: "int",
    },
}

/** Drop comments and trailing commas outside strings, as the engine's reader does. */
export function relaxConfigText(text: string): string {
    let out = ""
    let i = 0
    while (i < text.length) {
        const ch = text[i]
        if (ch === '"') {
            let j = i + 1
            while (j < text.length && text[j] !== '"') {
                j += text[j] === "\\" ? 2 : 1
            }
            out += text.slice(i, j + 1)
            i = j + 1
        } else if (ch === "/" && text[i + 1] === "/") {
            while (i < text.length && text[i] !== "\n") {
                i++
            }
        } else if (ch === "/" && text[i + 1] === "*") {
            const end = text.indexOf("*/", i + 2)
            i = end === -1 ? text.length : end + 2
            out += " "
        } else {
            // A comma directly before a closing bracket is a trailing comma.
            out = ch === "]" || ch === "}" ? out.replace(/,(\s*)$/, "$1") + ch : out + ch
            i++
        }
    }
    return out
}

/** The last property whose name matches ignoring case, as the engine's binder does. */
function pick(object: { [key: string]: unknown }, name: string): { found: boolean; value?: unknown } {
    let result: { found: boolean; value?: unknown } = { found: false }
    for (const key of Object.keys(object)) {
        if (key.toLowerCase() === name) {
            result = { found: true, value: object[key] }
        }
    }
    return result
}

const isObject = (value: unknown): value is { [key: string]: unknown } =>
    typeof value === "object" && value !== null && !Array.isArray(value)

function fits(value: unknown, shape: Shape): boolean {
    if (typeof shape === "object") {
        // A null section is replaced by its defaults.
        return value === null || (isObject(value) && sectionFits(value, shape))
    }
    switch (shape) {
        case "int":
            return Number.isInteger(value) && Math.abs(value as number) <= 2147483647
        case "bool":
            return typeof value === "boolean"
        case "string":
            return value === null || typeof value === "string"
        default:
            return (
                value === null ||
                (Array.isArray(value) && value.every((entry) => entry === null || typeof entry === "string"))
            )
    }
}

function sectionFits(section: { [key: string]: unknown }, shapes: { [key: string]: Shape }): boolean {
    return Object.keys(shapes).every((name) => {
        const entry = pick(section, name)
        return !entry.found || fits(entry.value, shapes[name])
    })
}

function modelReferenceFits(value: unknown): boolean {
    if (typeof value !== "string") {
        return true
    }
    if (value.length === 0 || /\s/.test(value)) {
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

function effortFits(root: { [key: string]: unknown }): boolean {
    const levelsEntry = pick(root, "effort_levels")
    const levels = Array.isArray(levelsEntry.value)
        ? (levelsEntry.value as (string | null)[])
        : ["low", "medium", "high"]
    if (levels.length === 0) {
        return false
    }
    const seen = new Set<string>()
    let lastKnown = -1
    for (const level of levels) {
        if (level === null || level.trim().length === 0 || /\s/.test(level) || level.includes("#") || seen.has(level)) {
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
    const pins = pick(root, "effort_pins").value
    if (!isObject(pins)) {
        return true
    }
    return EFFORT_PIN_ROLES.every((role) => {
        const pin = pick(pins, role).value
        return typeof pin !== "string" || seen.has(pin)
    })
}

/** True when the engine would accept this config text as a new revision. */
export function engineAcceptsConfig(text: string): boolean {
    let parsed: unknown
    try {
        parsed = JSON.parse(relaxConfigText(text))
    } catch {
        return false
    }
    if (parsed === null) {
        return true
    }
    if (!isObject(parsed) || !sectionFits(parsed, SHAPE)) {
        return false
    }
    const models = pick(parsed, "agent_models").value
    if (isObject(models)) {
        const roles = ["fleet", "fleet-loop", "worker", "reviewer", "verifier", "scout"]
        if (!roles.every((role) => modelReferenceFits(pick(models, role).value))) {
            return false
        }
    }
    const grace = pick(parsed, "owner_idle_grace_minutes")
    if (grace.found && (grace.value as number) < 1) {
        return false
    }
    return effortFits(parsed)
}
