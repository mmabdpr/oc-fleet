/* global module */

// Pure read-model and projection helpers for the board GUI. Sorting mirrors
// the shared TUI/GUI sort model in plugin/src/ui-model.ts; a parity contract
// test keeps both surfaces on the same observable semantics. This module has
// no host, storage, or transport side effects.

// Mirrors the display-copy policy in plugin/src/public-copy.ts; logs keep raw
// detail, while these patterns hide internal identifiers from user-facing copy.
const UNSAFE_PUBLIC_TEXT = new RegExp(
    [
        "\\bses_[A-Za-z0-9_-]+",
        "\\bfile:(?://|/)",
        "(^|[\\s(\"'`=:;,\\[{<|])/(?!fleet(?![A-Za-z0-9_/-]|\\.[A-Za-z0-9_]))(?:[^\\s/\\\\(\"'`=:;,\\[\\]]+/)*[^\\s/\\\\(\"'`=:;,\\[\\]]+",
        "(^|[\\s(\"'`=:;,\\[{<|])~/",
        "\\b[A-Za-z]:[\\\\/]",
        "\\\\\\\\[^\\s\\\\/]+\\\\[^\\s\\\\/]+",
        "(^|[\\s(\"'`=:;,/\\\\\\[{<|])\\.fleet(?![A-Za-z0-9_])",
        "(^|\\n)\\s*at\\s+(?:async\\s+)?(?:[^\\s()]+\\s+)?(?:\\([^\\s()]+:\\d+(?::\\d+)?\\)|[^\\s()]*[\\\\/][^\\s()]*:\\d+(?::\\d+)?|[A-Za-z<][\\w<>.-]*:\\d+(?::\\d+)?)",
        "\\b[\\w.-]+\\.(?:[cm]?[jt]sx?|py|cs|json|rs|go):\\d+(?::\\d+)?\\b",
        "\\bfleet_[A-Za-z0-9_]+\\b",
        "\\boc-fleet engine\\b",
        "\\bplugin\\.engine\\b",
        "\\bengine\\s+(?:busy|timeout|timed out|error|failed|failure|unavailable|status|transport)\\b",
        "\\brpc(?:\\b|_)",
        "\\bsqlite\\b",
        "\\bHTTP(?:\\s+\\d{3}|\\s+status)?\\b",
        "\\bUnexpectedStatus(?:\\s*:\\s*\\d{3})?\\b",
        "\\b(?:4\\d{2}|5\\d{2})\\s+(?:bad request|unauthorized|payment required|forbidden|not found|method not allowed|not acceptable|proxy authentication required|request timeout|conflict|gone|length required|precondition failed|payload too large|uri too long|unsupported media type|range not satisfiable|expectation failed|unprocessable entity|too early|too many requests|internal server error|not implemented|bad gateway|service unavailable|gateway time-?out|http version not supported)\\b",
        "\\bloop session\\b",
    ].join("|"),
    "i",
)

// Display-cell width tables mirror plugin/src/tui-format.ts so tag chips
// collapse to one bounded row in the standalone GUI runtime as well.
const WIDE_RANGES = [
    [0x1100, 0x115f],
    [0x231a, 0x231b],
    [0x2329, 0x232a],
    [0x23e9, 0x23ec],
    [0x23f0, 0x23f0],
    [0x23f3, 0x23f3],
    [0x25fd, 0x25fe],
    [0x2614, 0x2615],
    [0x2630, 0x2637],
    [0x2648, 0x2653],
    [0x267f, 0x267f],
    [0x268a, 0x268f],
    [0x2693, 0x2693],
    [0x26a1, 0x26a1],
    [0x26aa, 0x26ab],
    [0x26bd, 0x26be],
    [0x26c4, 0x26c5],
    [0x26ce, 0x26ce],
    [0x26d4, 0x26d4],
    [0x26ea, 0x26ea],
    [0x26f2, 0x26f3],
    [0x26f5, 0x26f5],
    [0x26fa, 0x26fa],
    [0x26fd, 0x26fd],
    [0x2705, 0x2705],
    [0x270a, 0x270b],
    [0x2728, 0x2728],
    [0x274c, 0x274c],
    [0x274e, 0x274e],
    [0x2753, 0x2755],
    [0x2757, 0x2757],
    [0x2795, 0x2797],
    [0x27b0, 0x27b0],
    [0x27bf, 0x27bf],
    [0x2b1b, 0x2b1c],
    [0x2b50, 0x2b50],
    [0x2b55, 0x2b55],
    [0x2e80, 0x2e99],
    [0x2e9b, 0x2ef3],
    [0x2f00, 0x2fd5],
    [0x2ff0, 0x303e],
    [0x3041, 0x3096],
    [0x3099, 0x30ff],
    [0x3105, 0x312f],
    [0x3131, 0x318e],
    [0x3190, 0x31e5],
    [0x31ef, 0x321e],
    [0x3220, 0x3247],
    [0x3250, 0xa48c],
    [0xa490, 0xa4c6],
    [0xa960, 0xa97c],
    [0xac00, 0xd7a3],
    [0xf900, 0xfaff],
    [0xfe10, 0xfe19],
    [0xfe30, 0xfe52],
    [0xfe54, 0xfe66],
    [0xfe68, 0xfe6b],
    [0xff01, 0xff60],
    [0xffe0, 0xffe6],
    [0x16fe0, 0x16fe4],
    [0x16ff0, 0x16ff6],
    [0x17000, 0x18cd5],
    [0x18cff, 0x18d1e],
    [0x18d80, 0x18df2],
    [0x1aff0, 0x1aff3],
    [0x1aff5, 0x1affb],
    [0x1affd, 0x1affe],
    [0x1b000, 0x1b122],
    [0x1b132, 0x1b132],
    [0x1b150, 0x1b152],
    [0x1b155, 0x1b155],
    [0x1b164, 0x1b167],
    [0x1b170, 0x1b2fb],
    [0x1d300, 0x1d356],
    [0x1d360, 0x1d376],
    [0x1f000, 0x1f64f],
    [0x1f680, 0x1f6ff],
    [0x1f7e0, 0x1f7eb],
    [0x1f7f0, 0x1f7f0],
    [0x1f900, 0x1f9ff],
    [0x1fa70, 0x1faff],
    [0x20000, 0x2fffd],
    [0x30000, 0x3fffd],
]

const ZERO_WIDTH = /[\p{M}\p{Cf}]/u

function isWide(codePoint) {
    return WIDE_RANGES.some(([start, end]) => codePoint >= start && codePoint <= end)
}

function charWidth(char) {
    if (ZERO_WIDTH.test(char)) return 0
    return isWide(char.codePointAt(0)) ? 2 : 1
}

function displayWidth(value) {
    let width = 0
    for (const char of value) width += charWidth(char)
    return width
}

function truncate(value, width) {
    const size = Number.isFinite(width) ? Math.max(1, Math.floor(width)) : 1
    if (displayWidth(value) <= size) return value
    if (size <= 1) return "…"
    let result = ""
    let used = 0
    for (const char of value) {
        const next = charWidth(char)
        if (used + next > size - 1) break
        result += char
        used += next
    }
    const kept = Array.from(result)
    while (kept.length > 0 && charWidth(kept[kept.length - 1]) === 0) kept.pop()
    return `${kept.join("")}…`
}

const BOARD_COLUMNS = Object.freeze([
    { id: "backlog", title: "Backlog" },
    { id: "ready", title: "Ready" },
    { id: "doing", title: "In progress" },
    { id: "review", title: "Review" },
    { id: "blocked", title: "Blocked" },
    { id: "done", title: "Done" },
    { id: "cancelled", title: "Cancelled" },
])

const LANE_ORDER = Object.freeze(["doing", "review", "blocked", "ready", "backlog", "done", "cancelled"])

const DETAIL_TABS = Object.freeze([
    { id: "overview", label: "Overview" },
    { id: "reviews", label: "Reviews" },
    { id: "activity", label: "Activity" },
    { id: "files", label: "Files" },
])

const STATUS_GLYPHS = Object.freeze({
    backlog: "◌",
    ready: "○",
    doing: "◐",
    review: "◕",
    blocked: "⊘",
    done: "●",
    cancelled: "✕",
})

const SORT_CHOICES = Object.freeze([
    { id: "default", label: "Default order", short: "Sort" },
    { id: "priority", label: "Priority", short: "P" },
    { id: "created", label: "Created", short: "Created" },
    { id: "updated", label: "Last changed", short: "Changed" },
    { id: "completed", label: "Completed", short: "Done" },
    { id: "started", label: "Started", short: "Started" },
    { id: "title", label: "Title", short: "Title" },
    { id: "size", label: "Size", short: "Size" },
    { id: "topological", label: "Topological sort", short: "Topo" },
])

const SORT_COLUMN_TITLES = Object.freeze({
    backlog: "Backlog",
    ready: "Ready",
    doing: "In progress",
    review: "Review",
    blocked: "Blocked",
    done: "Done",
    cancelled: "Cancelled",
    archived: "Archived",
    all: "All",
})

const COLUMN_SORT_CHOICES = Object.freeze({
    backlog: Object.freeze(["default", "priority", "created", "updated", "title", "size", "topological"]),
    ready: Object.freeze(["default", "priority", "created", "updated", "title", "size", "topological"]),
    doing: Object.freeze(["default", "priority", "created", "updated", "started", "title", "size", "topological"]),
    review: Object.freeze(["default", "priority", "created", "updated", "started", "title", "size", "topological"]),
    blocked: Object.freeze(["default", "priority", "created", "updated", "started", "title", "size", "topological"]),
    done: Object.freeze([
        "default",
        "priority",
        "created",
        "updated",
        "completed",
        "started",
        "title",
        "size",
        "topological",
    ]),
    cancelled: Object.freeze(["default", "priority", "created", "updated", "started", "title", "size", "topological"]),
    archived: Object.freeze([
        "default",
        "priority",
        "created",
        "updated",
        "completed",
        "started",
        "title",
        "size",
        "topological",
    ]),
})

const SIZE_RANK = Object.freeze({ XS: 0, S: 1, M: 2, L: 3 })
const DEFAULT_SORT = Object.freeze({ key: "updated", direction: "desc" })
const EMPTY_DETAIL = Object.freeze({ id: "", task: null, history: Object.freeze([]), loading: false, error: "" })
const EMPTY_RULES = Object.freeze({ open: false, rules: Object.freeze([]), loading: false, error: "" })
const EMPTY_GLOSSARY = Object.freeze({ open: false, terms: Object.freeze([]), loading: false, error: "" })

const COLUMN_GAP = 12
const COLUMN_WIDTH = 272
const COMPACT_MAX_WIDTH = 520
const COMPACT_PANEL_PAD = 12
const PANEL_PAD = 16

// Reviewed mockup design tokens: OKLCH semantic roles, quantized type and
// spacing scales, 4/8/12 radii, target sizes, elevation, and state roles.
const PANEL_DESIGN_TOKENS = Object.freeze({
    palette: Object.freeze({
        dark: Object.freeze({
            bg: "oklch(0.16 0.02 258)",
            panel: "oklch(0.20 0.02 258)",
            raise: "oklch(0.24 0.022 258)",
            pop: "oklch(0.24 0.022 258)",
            line: "oklch(0.36 0.025 258)",
            lineStrong: "oklch(0.60 0.04 255)",
            text: "oklch(0.95 0.01 250)",
            textMuted: "oklch(0.80 0.02 252)",
            textWeak: "oklch(0.70 0.025 252)",
            run: "oklch(0.52 0.20 258)",
            review: "oklch(0.80 0.12 240)",
            danger: "oklch(0.78 0.15 20)",
            success: "oklch(0.82 0.14 150)",
            solid: "oklch(0.52 0.20 258)",
            onSolid: "oklch(0.99 0 0)",
        }),
        light: Object.freeze({
            bg: "oklch(0.97 0.008 250)",
            panel: "oklch(1 0 0)",
            raise: "oklch(1 0 0)",
            pop: "oklch(1 0 0)",
            line: "oklch(0.88 0.015 250)",
            lineStrong: "oklch(0.58 0.03 255)",
            text: "oklch(0.22 0.03 258)",
            textMuted: "oklch(0.42 0.03 255)",
            textWeak: "oklch(0.50 0.03 255)",
            run: "oklch(0.50 0.20 258)",
            review: "oklch(0.48 0.15 250)",
            danger: "oklch(0.47 0.15 25)",
            success: "oklch(0.47 0.12 150)",
            solid: "oklch(0.50 0.20 258)",
            onSolid: "oklch(1 0 0)",
        }),
    }),
    roles: Object.freeze({
        dark: Object.freeze({
            "surface-canvas": "oklch(0.16 0.02 258)",
            "surface-panel": "oklch(0.20 0.02 258)",
            "surface-raised": "oklch(0.24 0.022 258)",
            "surface-hover": "oklch(0.28 0.025 258)",
            "surface-inset": "oklch(0.13 0.018 258)",
            "border-subtle": "oklch(0.36 0.025 258)",
            "border-control": "oklch(0.60 0.04 255)",
            "border-strong": "oklch(0.72 0.04 250)",
            "text-base": "oklch(0.95 0.01 250)",
            "text-weak": "oklch(0.80 0.02 252)",
            "text-muted": "oklch(0.70 0.025 252)",
            "text-inverse": "oklch(0.99 0 0)",
            accent: "oklch(0.52 0.20 258)",
            "accent-hover": "oklch(0.47 0.19 258)",
            "accent-soft": "oklch(0.30 0.06 258)",
            "focus-ring": "oklch(0.78 0.13 245)",
            "status-info": "oklch(0.80 0.12 240)",
            "status-success": "oklch(0.82 0.14 150)",
            "status-danger": "oklch(0.78 0.15 20)",
            "status-warn": "oklch(0.85 0.15 85)",
            "status-neutral": "oklch(0.80 0.02 252)",
            "status-info-bg": "oklch(0.28 0.05 240)",
            "status-success-bg": "oklch(0.28 0.05 150)",
            "status-danger-bg": "oklch(0.28 0.06 20)",
            "status-warn-bg": "oklch(0.28 0.05 85)",
            scrim: "oklch(0.08 0.015 258)",
        }),
        light: Object.freeze({
            "light-surface-canvas": "oklch(0.97 0.008 250)",
            "light-surface-panel": "oklch(1 0 0)",
            "light-surface-raised": "oklch(1 0 0)",
            "light-surface-hover": "oklch(0.95 0.01 250)",
            "light-surface-inset": "oklch(0.95 0.01 250)",
            "light-border-subtle": "oklch(0.88 0.015 250)",
            "light-border-control": "oklch(0.58 0.03 255)",
            "light-border-strong": "oklch(0.45 0.03 255)",
            "light-text-base": "oklch(0.22 0.03 258)",
            "light-text-weak": "oklch(0.42 0.03 255)",
            "light-text-muted": "oklch(0.50 0.03 255)",
            "light-text-inverse": "oklch(1 0 0)",
            "light-accent": "oklch(0.50 0.20 258)",
            "light-accent-soft": "oklch(0.94 0.03 255)",
            "light-focus-ring": "oklch(0.48 0.19 258)",
            "light-status-info": "oklch(0.48 0.15 250)",
            "light-status-success": "oklch(0.47 0.12 150)",
            "light-status-danger": "oklch(0.47 0.15 25)",
            "light-status-warn": "oklch(0.47 0.11 65)",
            "light-status-neutral": "oklch(0.42 0.03 255)",
            "light-status-info-bg": "oklch(0.95 0.025 250)",
            "light-status-success-bg": "oklch(0.95 0.025 150)",
            "light-status-danger-bg": "oklch(0.95 0.02 25)",
            "light-status-warn-bg": "oklch(0.95 0.025 85)",
            "light-scrim": "oklch(0.22 0.03 258)",
        }),
    }),
    typography: Object.freeze({
        body: Object.freeze({
            size: 14,
            lineHeight: 20,
        }),
        header: Object.freeze({
            size: 20,
            lineHeight: 24,
            weight: 600,
        }),
        detailTitle: Object.freeze({
            size: 25,
            lineHeight: 30,
            weight: 600,
        }),
        columnTitle: Object.freeze({
            size: 16,
            lineHeight: 24,
            weight: 600,
        }),
        cardTitle: Object.freeze({
            size: 14,
            lineHeight: 20,
            weight: 600,
        }),
        meta: Object.freeze({
            size: 12,
            lineHeight: 18,
        }),
        sectionTitle: Object.freeze({
            size: 14,
            lineHeight: 20,
            weight: 600,
        }),
    }),
    type: Object.freeze({
        scale: Object.freeze([12, 14, 16, 20, 25, 31]),
        weights: Object.freeze([400, 600, 700]),
        lineHeights: Object.freeze({
            12: 18,
            14: 20,
            16: 24,
            20: 24,
            25: 30,
            31: 36,
        }),
    }),
    spacing: Object.freeze({
        xs: 4,
        sm: 8,
        md: 12,
        lg: 16,
        xl: 24,
        xxl: 32,
        xxxl: 48,
        xxxxl: 64,
    }),
    spacingScale: Object.freeze([4, 8, 12, 16, 24, 32, 48, 64]),
    radius: Object.freeze({
        card: 8,
        control: 8,
        chip: 4,
        overlay: 12,
    }),
    radiusScale: Object.freeze([4, 8, 12]),
    border: Object.freeze({
        hairline: 1,
    }),
    column: Object.freeze({
        minWidth: 272,
        gap: 12,
        pad: 16,
        compactPad: 12,
    }),
    columnsMinHeight: 192,
    targets: Object.freeze({
        desktop: 40,
        touch: 44,
    }),
    elevation: Object.freeze({
        card: 1,
        overlay: 2,
    }),
    interaction: Object.freeze({
        default: Object.freeze({
            surface: "surface-raised",
            border: "border-subtle",
            text: "text-base",
        }),
        hover: Object.freeze({
            surface: "surface-hover",
            border: "border-control",
            text: "text-base",
        }),
        focus: Object.freeze({
            surface: "surface-raised",
            border: "border-control",
            text: "text-base",
            outline: "focus-ring",
            outlineWidth: 2,
        }),
        active: Object.freeze({
            surface: "accent-soft",
            border: "accent",
            text: "text-base",
        }),
        disabled: Object.freeze({
            surface: "surface-inset",
            border: "border-subtle",
            text: "text-muted",
        }),
        loading: Object.freeze({
            surface: "surface-raised",
            border: "border-control",
            text: "text-weak",
        }),
        empty: Object.freeze({
            surface: "surface-panel",
            border: "border-subtle",
            text: "text-weak",
        }),
        error: Object.freeze({
            surface: "status-danger-bg",
            border: "status-danger",
            text: "status-danger",
            recovery: "Retry",
        }),
    }),
})

const TASK_ACTION_LABELS = Object.freeze({
    show: "Show detail",
    claim: "Claim task",
    attach: "Attach session",
    checkpoint: "Checkpoint",
    handoff: "Handoff",
    submit: "Submit for review",
    review: "Record review",
    verify: "Record verification",
    finish: "Finish",
    deliver: "Deliver PR/MR",
    delivery: "Refresh delivery",
    delivery_review: "Review delivery",
    merge: "Merge PR/MR",
    refine: "Refine",
    dep: "Add dependency",
    block: "Block",
    unblock: "Unblock",
    cancel: "Cancel",
    retry: "Retry",
    archive: "Archive",
    restore: "Restore",
    rules: "Rules for task",
})

function sortKeyLabel(choice) {
    const item = SORT_CHOICES.find((entry) => entry.id === choice)
    return item ? item.label : "Default order"
}

function sortKeyShort(choice) {
    const item = SORT_CHOICES.find((entry) => entry.id === choice)
    return item ? item.short : "Sort"
}

function sortDialogTitle(column) {
    const title = SORT_COLUMN_TITLES[column] || `${column.charAt(0).toUpperCase()}${column.slice(1)}`
    return `Sort ${title}`
}

function sortLinkLabel(sync) {
    return sync ? "Link sorts: on" : "Link sorts: off"
}

function defaultDirection(key) {
    switch (key) {
        case "priority":
        case "created":
        case "updated":
        case "completed":
        case "started":
            return "desc"
        default:
            return "asc"
    }
}

function otherDirection(direction) {
    return direction === "asc" ? "desc" : "asc"
}

function directionGlyph(direction) {
    return direction === "asc" ? "↑" : "↓"
}

function directionHint(direction) {
    return direction === "asc" ? "Asc ↑" : "Desc ↓"
}

const TOPOLOGICAL_CYCLE_WARNING = "Dependency cycle detected; order within the cycle uses priority"

function taskPriority(task) {
    return Number.isFinite(task.priority) ? task.priority : Number.NEGATIVE_INFINITY
}

function compareTopologyPriority(left, right) {
    const leftPriority = taskPriority(left)
    const rightPriority = taskPriority(right)
    if (leftPriority !== rightPriority) return leftPriority > rightPriority ? -1 : 1
    return left.id < right.id ? -1 : 1
}

function topologicalOrder(tasks) {
    const count = tasks.length
    if (count === 0) return { ids: [], hasCycle: false }
    const idToIndex = new Map()
    for (let index = 0; index < count; index += 1) {
        const task = tasks[index]
        if (!idToIndex.has(task.id)) idToIndex.set(task.id, index)
    }
    const adjacency = Array.from({ length: count }, () => new Set())
    const reverse = Array.from({ length: count }, () => new Set())
    const selfLoops = new Array(count).fill(false)
    for (let index = 0; index < count; index += 1) {
        const task = tasks[index]
        for (const dep of task.deps || []) {
            if (dep === task.id) selfLoops[index] = true
            const prerequisite = idToIndex.get(dep)
            if (prerequisite === undefined || prerequisite === index) continue
            adjacency[prerequisite].add(index)
            reverse[index].add(prerequisite)
        }
    }

    const visited = new Array(count).fill(false)
    const finishOrder = []
    for (let start = 0; start < count; start += 1) {
        if (visited[start]) continue
        const stack = [{ node: start, neighbors: [...adjacency[start]], next: 0 }]
        visited[start] = true
        while (stack.length > 0) {
            const frame = stack[stack.length - 1]
            if (frame.next < frame.neighbors.length) {
                const neighbor = frame.neighbors[frame.next]
                frame.next += 1
                if (!visited[neighbor]) {
                    visited[neighbor] = true
                    stack.push({ node: neighbor, neighbors: [...adjacency[neighbor]], next: 0 })
                }
            } else {
                finishOrder.push(frame.node)
                stack.pop()
            }
        }
    }

    const component = new Array(count).fill(-1)
    const members = []
    for (let cursor = finishOrder.length - 1; cursor >= 0; cursor -= 1) {
        const start = finishOrder[cursor]
        if (component[start] !== -1) continue
        const componentId = members.length
        const group = []
        const stack = [start]
        component[start] = componentId
        while (stack.length > 0) {
            const node = stack.pop()
            group.push(node)
            for (const neighbor of reverse[node]) {
                if (component[neighbor] === -1) {
                    component[neighbor] = componentId
                    stack.push(neighbor)
                }
            }
        }
        members.push(group)
    }

    const componentPriority = []
    const componentMinId = []
    let hasCycle = false
    for (let componentId = 0; componentId < members.length; componentId += 1) {
        const group = members[componentId]
        let priority = Number.NEGATIVE_INFINITY
        let minId = tasks[group[0]].id
        const cyclic = group.length > 1 || group.some((member) => selfLoops[member])
        if (cyclic) hasCycle = true
        for (const member of group) {
            const task = tasks[member]
            priority = Math.max(priority, taskPriority(task))
            if (task.id < minId) minId = task.id
        }
        componentPriority.push(priority)
        componentMinId.push(minId)
    }

    const componentAdjacency = Array.from({ length: members.length }, () => new Set())
    const indegree = new Array(members.length).fill(0)
    for (let node = 0; node < count; node += 1) {
        const from = component[node]
        for (const neighbor of adjacency[node]) {
            const to = component[neighbor]
            if (from === to || componentAdjacency[from].has(to)) continue
            componentAdjacency[from].add(to)
            indegree[to] += 1
        }
    }

    const before = (left, right) => {
        const leftPriority = componentPriority[left]
        const rightPriority = componentPriority[right]
        if (leftPriority !== rightPriority) return leftPriority > rightPriority
        return componentMinId[left] < componentMinId[right]
    }
    const heap = []
    const push = (value) => {
        heap.push(value)
        let index = heap.length - 1
        while (index > 0) {
            const parent = Math.floor((index - 1) / 2)
            if (!before(heap[index], heap[parent])) break
            ;[heap[index], heap[parent]] = [heap[parent], heap[index]]
            index = parent
        }
    }
    const pop = () => {
        const top = heap[0]
        const last = heap.pop()
        if (heap.length > 0) {
            heap[0] = last
            let index = 0
            while (true) {
                const left = index * 2 + 1
                const right = left + 1
                let smallest = index
                if (left < heap.length && before(heap[left], heap[smallest])) smallest = left
                if (right < heap.length && before(heap[right], heap[smallest])) smallest = right
                if (smallest === index) break
                ;[heap[index], heap[smallest]] = [heap[smallest], heap[index]]
                index = smallest
            }
        }
        return top
    }
    for (let componentId = 0; componentId < members.length; componentId += 1) {
        if (indegree[componentId] === 0) push(componentId)
    }
    const ids = []
    while (heap.length > 0) {
        const componentId = pop()
        const orderedMembers = [...members[componentId]].sort((left, right) =>
            compareTopologyPriority(tasks[left], tasks[right]),
        )
        for (const member of orderedMembers) ids.push(tasks[member].id)
        for (const neighbor of componentAdjacency[componentId]) {
            indegree[neighbor] -= 1
            if (indegree[neighbor] === 0) push(neighbor)
        }
    }
    return { ids, hasCycle }
}

function topologyRank(ids) {
    const rank = new Map()
    ids.forEach((id, index) => {
        if (!rank.has(id)) rank.set(id, index)
    })
    return rank
}

function orderByTopology(tasks, rank) {
    return tasks
        .map((task) => ({ task, rank: rank.get(task.id) }))
        .sort((left, right) => left.rank - right.rank)
        .map((entry) => entry.task)
}

function columnSort(sorts, column) {
    return sorts ? sorts[column] : undefined
}

function sortValue(task, key) {
    switch (key) {
        case "priority":
            return Number.isFinite(task.priority) ? task.priority : undefined
        case "created":
            return task.created_at || undefined
        case "updated":
            return task.updated_at || undefined
        case "completed":
            return task.completed_at || undefined
        case "started":
            return task.started_at || undefined
        case "title":
            return task.title.toLowerCase()
        case "size":
            return SIZE_RANK[task.size]
        default:
            return undefined
    }
}

function compareValues(left, right, direction) {
    if (left === undefined) return right === undefined ? 0 : 1
    if (right === undefined) return -1
    let comparison
    if (typeof left === "number" && typeof right === "number") comparison = left - right
    else if (String(left) < String(right)) comparison = -1
    else if (String(left) > String(right)) comparison = 1
    else comparison = 0
    const normalized = comparison < 0 ? -1 : comparison > 0 ? 1 : 0
    return direction === "asc" ? normalized : -normalized
}

function compareTasks(left, right, sort) {
    const comparison = compareValues(sortValue(left, sort.key), sortValue(right, sort.key), sort.direction)
    if (comparison !== 0) return comparison
    if (left.id < right.id) return -1
    return left.id > right.id ? 1 : 0
}

function sortTasks(tasks, sort) {
    if (!sort) return [...tasks]
    if (sort.key === "topological") {
        const result = topologicalOrder(tasks)
        return orderByTopology(tasks, topologyRank(result.ids))
    }
    return [...tasks].sort((left, right) => compareTasks(left, right, sort))
}

function withColumnSort(sorts, column, sort) {
    if (!sort) {
        const next = { ...sorts }
        delete next[column]
        return next
    }
    return { ...sorts, [column]: sort }
}

function toggledColumnSorts(sorts, column) {
    const sort = sorts[column]
    if (!sort || sort.key === "topological") return sorts
    return { ...sorts, [column]: { ...sort, direction: otherDirection(sort.direction) } }
}

function sortedColumns(sort, existing) {
    const next = {}
    for (const column of [...Object.keys(COLUMN_SORT_CHOICES), ...Object.keys(existing)]) {
        next[column] = { ...sort }
    }
    return next
}

function defaultSortState() {
    return { sync: true, active: { ...DEFAULT_SORT }, columns: sortedColumns(DEFAULT_SORT, {}) }
}

function applyColumnSort(state, column, choice, direction) {
    if (choice === "default") {
        if (state.sync) return { ...state, active: undefined, columns: {} }
        return { ...state, active: undefined, columns: withColumnSort(state.columns, column) }
    }
    const sort = {
        key: choice,
        direction: choice === "topological" ? "asc" : direction || defaultDirection(choice),
    }
    if (state.sync) return { ...state, active: sort, columns: sortedColumns(sort, state.columns) }
    return { ...state, active: sort, columns: withColumnSort(state.columns, column, sort) }
}

function flipColumnSort(state, column) {
    const current = columnSort(state.columns, column)
    if (!current || current.key === "topological") return state
    const sort = { ...current, direction: otherDirection(current.direction) }
    if (state.sync) return { ...state, active: sort, columns: sortedColumns(sort, state.columns) }
    return { ...state, active: sort, columns: withColumnSort(state.columns, column, sort) }
}

function toggleSortSync(state) {
    if (state.sync) return { ...state, sync: false }
    if (!state.active) return { ...state, sync: true, columns: {} }
    return { ...state, sync: true, columns: sortedColumns(state.active, state.columns) }
}

function sortChoiceOptions(column) {
    let allowed
    if (column !== undefined) {
        allowed = COLUMN_SORT_CHOICES[column] || SORT_CHOICES.map((item) => item.id)
    }
    return SORT_CHOICES.filter((item) => !allowed || allowed.includes(item.id)).map(({ id, label }) => ({
        id,
        label,
    }))
}

function sortDirectionOptions() {
    return [
        { id: "asc", label: "Ascending ↑" },
        { id: "desc", label: "Descending ↓" },
    ]
}

function message(error) {
    if (error instanceof Error) return error.message
    if (typeof error === "object" && error !== null && "message" in error) return String(error.message)
    return String(error)
}

function visibleTasks(tasks, status, filter) {
    const query = filter.trim().toLowerCase()
    return tasks.filter((task) => {
        if (task.status !== status) return false
        if (query.length === 0) return true
        const haystack = `${task.id} ${task.title} ${task.owner || ""}`.toLowerCase()
        return haystack.includes(query)
    })
}

function statusTone(status) {
    switch (status) {
        case "doing":
            return "status-info"
        case "done":
            return "status-success"
        case "blocked":
            return "status-danger"
        case "cancelled":
            return "text-weak"
        default:
            return "text-base"
    }
}

function riskRole(risk) {
    if (risk === "risky") return "danger"
    if (risk === "standard") return "info"
    if (risk === "trivial") return "success"
    return "neutral"
}

// The native host only resolves a semantic token or a #RRGGBB color for text,
// so riskTone is the value for host text nodes. riskColor below keeps CSS
// variable strings for the browser-rendered component and is never passed to a
// host text node: an unresolvable color paints the chip text invisibly.
function riskTone(risk) {
    switch (riskRole(risk)) {
        case "danger":
            return "status-danger"
        case "info":
            return "status-info"
        case "success":
            return "status-success"
        default:
            return "text-weak"
    }
}

// Risk colors resolve through reviewed semantic CSS variables with no raw hex
// fallback; host text nodes use riskTone semantic tokens instead.
function riskColor(risk) {
    switch (riskRole(risk)) {
        case "danger":
            return "var(--status-danger)"
        case "info":
            return "var(--status-info)"
        case "success":
            return "var(--status-success)"
        default:
            return "var(--text-weak)"
    }
}

function publicText(raw, fallback) {
    const text = typeof raw === "string" ? raw : ""
    const trimmed = text.trim()
    if (!trimmed) return fallback
    if (UNSAFE_PUBLIC_TEXT.test(trimmed)) return fallback
    return trimmed
}

function countsLine(status) {
    const pausedReason = status.paused ? publicText(status.paused_reason, "") : ""
    const paused = status.paused ? `PAUSED${pausedReason ? ` · ${pausedReason}` : ""} · ` : ""
    const counts = status.counts || {}
    return `${paused}${counts.ready || 0} ready · ${counts.doing || 0} in progress · ${counts.review || 0} review · ${counts.blocked || 0} blocked · ${counts.done || 0} done`
}

function loadLine(status) {
    const wip = status.wip || {}
    const capacity = status.capacity || {}
    return `load ${wip.load || 0}/${wip.max_load || 0} (${wip.mode || "auto"}) · ${publicText(capacity.reason, "")}`
}

function tickLine(status, loop) {
    const safeReasons = (status.reasons || []).map((reason) => publicText(reason, "")).filter(Boolean)
    const reasons = safeReasons.length ? ` · ${safeReasons.join("; ")}` : ""
    const loopText = loop && loop.session ? ` · loop ${loop.running ? "running" : "idle"}` : ""
    if (status.paused) {
        const pausedReasonText = publicText(status.paused_reason, "")
        const pausedReason = pausedReasonText ? `: ${pausedReasonText}` : ""
        const pausedReasons = pausedReasonText ? "" : reasons
        return `needs tick: suppressed (paused${pausedReason})${pausedReasons}${loopText}`
    }
    return `needs tick: ${status.needs_tick ? "yes" : "no"}${reasons}${loopText}`
}

function orchestratorId(loop, sessionId) {
    const parent = loop && loop.parent
    return parent && parent !== sessionId ? parent : ""
}

function orchestratorLabel(loop, sessionId, openLabel, backLabel) {
    return loop && loop.session === sessionId ? backLabel : openLabel
}

function deliveryStack(delivery) {
    if (!delivery || !delivery.stack_parent_id) return ""
    const base = delivery.base_branch ? `base ${delivery.base_branch}` : "base ?"
    const order = delivery.stack_order ? `#${delivery.stack_order}` : "#?"
    return `${base} · stack ${delivery.stack_parent_id} ${order}`
}

function formatWhen(value) {
    return value ? String(value).replace("T", " ").replace("Z", "") : "—"
}

function versionLabel(status) {
    const plugin = status.plugin_version?.trim() || "?"
    const engine = status.engine_version?.trim() || "?"
    const protocol = status.engine_protocol ?? "?"
    return `plugin ${plugin} · engine ${engine} · protocol ${protocol}`
}

function attachmentSize(bytes) {
    if (bytes < 1024) return `${bytes} B`
    if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KiB`
    return `${(bytes / (1024 * 1024)).toFixed(1)} MiB`
}

function attachmentRows(attachments) {
    return attachments.map(
        (attachment) =>
            `${attachment.id} · ${attachment.display_name} · ${attachment.media_type} · ${attachmentSize(attachment.byte_size)}`,
    )
}

function availableTaskActions(task) {
    if (!task) return []
    if (task.archived_at) return ["show", "restore", "rules"]
    const actions = ["show"]
    const terminal = task.status === "done" || task.status === "cancelled"
    if (!terminal) {
        if (task.status === "backlog" || task.status === "ready") actions.push("claim")
        if (task.status === "doing") actions.push("attach", "checkpoint", "handoff", "submit")
        if (task.status === "review") actions.push("review", "verify", "finish", "deliver")
        actions.push("refine", "dep")
        if (task.status !== "blocked") actions.push("block")
        if (task.status === "blocked") actions.push("unblock", "retry")
        actions.push("cancel")
    }
    if (task.delivery) actions.push("delivery", "delivery_review")
    if (task.delivery && !task.delivery.merged) actions.push("merge")
    if (terminal) actions.push("archive")
    actions.push("rules")
    return [...new Set(actions)]
}

function truncateText(value) {
    return value.length <= 16 ? value : `${value.slice(0, 15)}…`
}

function deliverySummary(delivery) {
    if (!delivery) return "no delivery"
    const changeRequest = delivery.pull_request_number ? `#${delivery.pull_request_number}` : "change request"
    const checks = `${delivery.checks_passing || 0}/${delivery.checks_total || 0} ${delivery.checks_state || "?"}`
    const review = delivery.review_state || "?"
    const merge = delivery.merged_at
        ? `merged ${formatWhen(delivery.merged_at)}`
        : delivery.mergeable || delivery.merge_state || "merge ?"
    return `${changeRequest} · CI ${checks} · review ${review} · ${merge}`
}

function deliveryBar(delivery, width = 8) {
    const total = (delivery && delivery.checks_total) || 0
    const size = Math.max(1, Math.floor(width))
    if (!delivery || total === 0) return `CI ${"░".repeat(size)} —`
    const passing = delivery.checks_passing || 0
    const ratio = Math.min(1, Math.max(0, passing / total))
    const filled = Math.round(ratio * size)
    return `CI ${"█".repeat(filled)}${"░".repeat(size - filled)} ${passing}/${total}`
}

function deliveryView(delivery) {
    if (!delivery) return undefined
    return {
        summary: deliverySummary(delivery),
        bar: deliveryBar(delivery, 10),
        url: delivery.url || "",
        checks: `${delivery.checks_passing || 0}/${delivery.checks_total || 0} passing · ${delivery.checks_pending || 0} pending · ${delivery.checks_failing || 0} failing`,
        review: delivery.review_state || "?",
        merge: delivery.merged ? "MERGED" : delivery.mergeable || delivery.merge_state || "?",
        merged: Boolean(delivery.merged),
        baseBranch: delivery.base_branch,
        stackParentId: delivery.stack_parent_id,
        stackOrder: delivery.stack_order,
        stack: deliveryStack(delivery) || undefined,
    }
}

function detailMetaGroups(task, currentId) {
    const row = (id, label, value) => ({
        id,
        label,
        value,
        linkId: id === "parent" && value !== "—" && value !== currentId ? value : "",
    })
    return [
        {
            id: "task",
            title: "Task",
            rows: [
                row("priority", "Priority", `P${task.priority}`),
                row("size", "Size", visibleText(task.size) || "—"),
                row("risk", "Risk", visibleText(task.risk) || "—"),
                row("parent", "Parent", task.parent_id || "—"),
                row("owner", "Owner", task.owner || "—"),
                row("lease", "Lease", task.lease_until ? formatWhen(task.lease_until) : "—"),
            ],
        },
        {
            id: "timeline",
            title: "Timeline",
            rows: [
                row("created", "Created", formatWhen(task.created_at)),
                row("updated", "Updated", formatWhen(task.updated_at)),
                row("completed", "Completed", task.completed_at ? formatWhen(task.completed_at) : "—"),
                row("integrated", "Integrated", task.integrated_at ? formatWhen(task.integrated_at) : "—"),
            ],
        },
        {
            id: "code",
            title: "Code",
            rows: [
                row("head", "Head", truncateText(task.head_sha || "—")),
                row("branch", "Branch", task.branch || "—"),
                {
                    ...row("touches", "Touches", (task.touches || []).join(", ") || "—"),
                    items: [...(task.touches || [])],
                },
            ],
        },
        {
            id: "tracking",
            title: "Tracking",
            rows: [
                row("attempts", "Attempts", String(task.attempts ?? "—")),
                row("remote_reference", "Remote reference", task.sync_reference || "—"),
            ],
        },
    ]
}

function detailMetaRows(task) {
    return detailMetaGroups(task).flatMap((group) => group.rows.map((row) => [row.label, row.value]))
}

function taskLinkOf(tasks, id) {
    const known = tasks.find((item) => item.id === id)
    return { id, title: known ? known.title : id, status: known ? known.status : "unknown" }
}

function detailTrail(history, current, tasks) {
    const ids = current ? [...history, current] : [...history]
    return ids.map((id) => taskLinkOf(tasks, id))
}

const CHECKPOINT_STAMP = /^\[(\d{4}-\d{2}-\d{2}T[\d:.]+Z)\]\s*(.*)$/

function trimBlankLines(lines) {
    const first = lines.findIndex((line) => line.trim() !== "")
    if (first < 0) return []
    const last = lines.findLastIndex((line) => line.trim() !== "")
    return lines.slice(first, last + 1)
}

// A checkpoint is an append-only log: each entry opens with a bracketed
// timestamp and runs until the next one. Text before the first stamp is kept as
// an entry without a time.
function checkpointEntries(checkpoint) {
    const entries = [{ at: "", lines: [] }]
    for (const line of String(checkpoint || "").split(/\r?\n/)) {
        const stamp = CHECKPOINT_STAMP.exec(line)
        if (stamp) entries.push({ at: formatWhen(stamp[1]), lines: [stamp[2]] })
        else entries[entries.length - 1].lines.push(line)
    }
    return entries
        .map((entry) => ({ at: entry.at, lines: trimBlankLines(entry.lines) }))
        .filter((entry) => entry.at !== "" || entry.lines.length > 0)
}

// The headline facts of a task, shown as chips. A blank value has no chip.
function detailChips(task) {
    return [
        { id: "status", value: visibleText(task.status), color: statusTone(task.status) },
        { id: "priority", value: Number.isFinite(task.priority) ? `P${task.priority}` : "", color: "text-base" },
        { id: "size", value: visibleText(task.size), color: "text-base" },
        { id: "risk", value: visibleText(task.risk), color: riskTone(visibleText(task.risk)) },
    ].filter((chip) => chip.value !== "")
}

function detailSections(task, tasks) {
    const sections = []
    if (task.blocked_reason) sections.push({ key: "blocked", title: "Blocked reason", lines: [task.blocked_reason] })
    if (task.body) sections.push({ key: "description", title: "Description", lines: task.body.split("\n") })
    if (task.deps && task.deps.length > 0) {
        sections.push({
            key: "dependencies",
            title: "Dependencies",
            lines: [task.deps.join(", ")],
            links: task.deps.map((id) => taskLinkOf(tasks, id)),
        })
    }
    if (task.children && task.children.length > 0) {
        sections.push({
            key: "children",
            title: "Children",
            lines: task.children.map((child) => `${child.id} · ${child.title} (${child.status})`),
            links: task.children.map((child) => ({ id: child.id, title: child.title, status: child.status })),
        })
    }
    if (task.reviews && task.reviews.length > 0) {
        sections.push({
            key: "reviews",
            title: "Reviews",
            lines: task.reviews.map((review) => `${review.verdict} ${review.model_family} · ${review.summary}`),
        })
    }
    if (task.verifications && task.verifications.length > 0) {
        sections.push({
            key: "verification",
            title: "Verification",
            lines: task.verifications.map((item) => `${item.status} · ${item.evidence}`),
        })
    }
    if (task.delivery) {
        const delivery = deliveryView(task.delivery)
        const review = reviewStateLabel(delivery.review)
        const lines = [
            delivery.summary.replace(`review ${delivery.review}`, `review ${review}`),
            `${delivery.bar}  ${delivery.url}`.trimEnd(),
            `${delivery.checks} · review ${review} · merge ${delivery.merge}`,
        ]
        if (delivery.stack) lines.push(delivery.stack)
        sections.push({ key: "delivery", title: "Delivery", lines })
    }
    if (task.sync_reference) {
        sections.push({ key: "sync", title: "Remote sync", lines: [task.sync_reference] })
    }
    if (task.touches && task.touches.length > 0) {
        sections.push({ key: "files", title: "Files", lines: task.touches.map((touch) => `• ${touch}`) })
    }
    if (task.acceptance)
        sections.push({ key: "acceptance", title: "Acceptance criteria", lines: task.acceptance.split("\n") })
    const entries = checkpointEntries(task.checkpoint)
    if (entries.length > 0) sections.push({ key: "checkpoint", title: "Checkpoint timeline", entries })
    if (task.attachments && task.attachments.length > 0) {
        sections.push({ key: "attachments", title: "Attachments", lines: attachmentRows(task.attachments) })
    }
    if (task.events && task.events.length > 0) {
        sections.push({
            key: "events",
            title: "Activity",
            lines: task.events
                .slice(-10)
                .map((event) => `${event.at || ""} ${event.kind}${event.actor ? ` · ${event.actor}` : ""}`.trim()),
        })
    }
    return sections
}

// Zero-width, format, and control characters (for example U+200B, U+FEFF, and
// U+2060) have no glyph, so a chip holding only them is an empty rectangle.
// This mirrors visibleText in src/tui-format.ts; the standalone bundle cannot
// import TypeScript, and a unit test keeps the two in step.
const INVISIBLE_CHARACTERS = /[\p{Cf}\p{Cc}]/gu

function visibleText(value) {
    return typeof value === "string" ? value.replace(INVISIBLE_CHARACTERS, "").trim() : ""
}

const NO_TAG_FILTERS = Object.freeze({ board: Object.freeze([]), lanes: Object.freeze({}) })
const CARD_TAG_WIDTH = 32

function taskTags(task) {
    return task.tags ?? []
}

function parseTagInput(value) {
    const tags = value
        .split(/[\s,]+/)
        .map((part) => part.replace(/^#+/, "").toLowerCase())
        .filter((part) => part.length > 0)
    return [...new Set(tags)]
}

function tagsMatch(task, wanted) {
    if (wanted.length === 0) return true
    const have = new Set(taskTags(task).map((tag) => tag.toLowerCase()))
    return wanted.every((tag) => have.has(tag.toLowerCase()))
}

function effectiveTags(filters, lane) {
    if (!filters) return []
    return [...filters.board, ...(filters.lanes[lane] ?? [])]
}

function withLaneTags(filters, lane, tags) {
    const lanes = { ...filters.lanes }
    if (tags.length > 0) lanes[lane] = tags
    else delete lanes[lane]
    return { board: filters.board, lanes }
}

function tagChipLine(tags, width) {
    const chips = tags.map((tag) => `#${tag}`)
    let line = ""
    for (const [index, chip] of chips.entries()) {
        const rest = chips.length - index - 1
        const suffix = rest > 0 ? ` +${rest}` : ""
        const next = line ? `${line} ${chip}` : chip
        if (displayWidth(next + suffix) <= width) {
            line = next
            continue
        }
        if (line) return `${line} +${chips.length - index}`
        return truncate(chip, Math.max(1, width - displayWidth(suffix))) + suffix
    }
    return line
}

function tagFilterLabel(filters) {
    return filters.board.length > 0 ? `: ${truncate(filters.board.map((tag) => `#${tag}`).join(" "), 24)}` : ""
}

function boardTagButtonLabel(filters) {
    return `Tags${tagFilterLabel(filters)}`
}

function columnTagButtonLabel(filters, column) {
    const tags = filters.lanes[column] ?? []
    return tags.length > 0 ? `#${tags.length}` : "#"
}

function withBoardTagInput(filters, value) {
    return { board: parseTagInput(value), lanes: filters.lanes }
}

function withColumnTagInput(filters, column, value) {
    return withLaneTags(filters, column, parseTagInput(value))
}

function cardTagLine(task) {
    return tagChipLine(taskTags(task), CARD_TAG_WIDTH)
}

function columnTasksFor(tasks, column, query, filters) {
    return visibleTasks(tasks, column, query).filter((task) => tagsMatch(task, effectiveTags(filters, column)))
}

function cardModel(task) {
    const flags = []
    if (task.owner) flags.push(task.owner)
    if (task.review_count > 0) flags.push(`review ${task.approvals || 0}/${task.review_count}`)
    if (task.lease_expired) flags.push("lease expired")
    if (task.quota_wait) flags.push("waiting for quota")
    if (task.integrated_at) flags.push("integrated")
    if (task.delivery) {
        flags.push(
            `CI ${task.delivery.checks_state || "?"} · review ${reviewStateLabel(task.delivery.review_state || "?")}`,
        )
    }
    const stack = deliveryStack(task.delivery)
    if (stack) flags.push(stack)
    const delivery = task.delivery
    const tags = taskTags(task)
    const stages = taskStages(task)
    const status = task.status || ""
    return {
        id: task.id,
        title: task.title,
        status,
        statusLabel: statusLabel(status),
        statusColor: statusTone(status),
        statusText: statusLabel(status),
        glyph: statusGlyph(status),
        changeRequest: delivery && delivery.pull_request_number ? `#${delivery.pull_request_number}` : "",
        deps: task.deps && task.deps.length > 0 ? `${task.deps.length} dep${task.deps.length === 1 ? "" : "s"}` : "",
        tagsLine: tags.length > 0 ? tags.map((tag) => `#${tag}`).join(" ") : "",
        stages,
        rail: stages.map((stage) => ({ id: stage.id, glyph: "▬", color: stage.color })),
        size: visibleText(task.size),
        risk: visibleText(task.risk),
        riskColor: riskColor(visibleText(task.risk)),
        riskTone: riskTone(visibleText(task.risk)),
        priority: Number.isFinite(task.priority) ? `P${task.priority}` : "",
        tagLine: cardTagLine(task),
        flags: flags.join(" · "),
        blocked: task.blocked_reason
            ? `${task.status === "cancelled" ? "Cancelled" : "Blocked"}: ${task.blocked_reason}`
            : "",
    }
}

function rulesModel(rules) {
    return {
        loading: rules.loading,
        error: rules.error,
        empty: !rules.loading && rules.error === "" && rules.rules.length === 0,
        rules: rules.rules.map((rule) => {
            const severity = rule.severity || "should"
            const kind = rule.kind || "requirement"
            const scope = Array.isArray(rule.scope) ? [...rule.scope] : []
            const active = rule.active !== false
            return {
                id: rule.id,
                title: rule.title,
                meta: `${severity} · ${kind}`,
                severity,
                kind,
                enforcement: rule.enforcement || "",
                check: rule.check || "",
                scope,
                scopeLabel: scope.length > 0 ? scope.join(", ") : "repo-wide",
                source: rule.source || "",
                sourceTask: rule.source_task || "",
                preventionTask: rule.prevention_task || "",
                active,
                archived: !active,
                text: rule.text || "",
            }
        }),
    }
}

function glossaryModel(glossary) {
    const error = glossary.error
    const terms = error
        ? []
        : glossary.terms
              .filter((row) => row.status !== "archived")
              .map((row) => {
                  const aliases = [...(row.aliases ?? [])]
                  return {
                      term: row.term,
                      definition: row.definition,
                      aliases,
                      avoid: aliases.length > 0 ? `avoid: ${aliases.join(", ")}` : "",
                  }
              })
              .sort((a, b) => a.term.localeCompare(b.term, "en", { sensitivity: "base" }))
    return {
        loading: glossary.loading,
        error,
        empty: !glossary.loading && error === "" && terms.length === 0,
        terms,
    }
}

function detailMetaModel(task, currentId) {
    let index = -1
    return detailMetaGroups(task, currentId).map((group) => ({
        id: group.id,
        title: group.title,
        rows: group.rows.map((row) => ({ ...row, index: ++index })),
    }))
}

function statusLabel(status) {
    const match = BOARD_COLUMNS.find((column) => column.id === status)
    return match ? match.title : visibleText(status) || "—"
}

function statusGlyph(status) {
    return STATUS_GLYPHS[status] || "○"
}

function stageTone(tone) {
    switch (tone) {
        case "ok":
            return "status-success"
        case "bad":
            return "status-danger"
        case "run":
            return "status-warn"
        case "rev":
            return "status-info"
        default:
            return "text-muted"
    }
}

function reviewStateLabel(value) {
    const labels = { fleet_approved: "approved", fleet_blocked: "blocked" }
    return labels[value] || visibleText(value)
}

function detailReviewSummary(task) {
    if (task.review_count > 0) {
        const approvals = `${task.approvals || 0}/${task.review_count} approvals`
        if (!task.verify_required) return approvals
        return `${approvals} · ${task.verified ? "verified" : "verification required"}`
    }
    if (task.delivery && task.delivery.review_state) return reviewStateLabel(task.delivery.review_state)
    if (task.verify_required) return task.verified ? "verified" : "verification required"
    return "—"
}

function taskStages(task) {
    const delivery = task && task.delivery
    const status = task ? task.status : ""
    const checks = delivery ? delivery.checks_state : ""
    const reviewState = delivery ? delivery.review_state : ""
    const workTone =
        status === "done" || Boolean(task && task.integrated_at) || (delivery && delivery.pull_request_number)
            ? "ok"
            : status === "doing"
              ? "run"
              : ""
    const ciTone = !delivery
        ? ""
        : checks === "success"
          ? "ok"
          : checks === "failure"
            ? "bad"
            : checks === "pending"
              ? "run"
              : ""
    const reviewTone =
        reviewState === "fleet_approved"
            ? "ok"
            : reviewState === "fleet_blocked"
              ? "bad"
              : reviewState || status === "review"
                ? "rev"
                : ""
    const mergeable = String(delivery ? delivery.mergeable || "" : "").toUpperCase()
    const mergeState = String(delivery ? delivery.merge_state || "" : "").toUpperCase()
    const mergeBlocked =
        mergeState === "DIRTY" || mergeState === "BLOCKED" || mergeState === "UNSTABLE" || mergeable === "CONFLICTING"
    const mergeTone = !delivery
        ? ""
        : delivery.merged
          ? "ok"
          : mergeBlocked
            ? "bad"
            : mergeable === "MERGEABLE"
              ? "ok"
              : "rev"
    const review = task ? detailReviewSummary(task) : "—"
    return [
        { id: "work", label: "Work", value: statusLabel(status), tone: workTone, color: stageTone(workTone) },
        {
            id: "ci",
            label: "CI",
            value: task ? detailCiSummary(task) : "—",
            tone: ciTone,
            color: stageTone(ciTone),
        },
        { id: "review", label: "Review", value: review, tone: reviewTone, color: stageTone(reviewTone) },
        {
            id: "merge",
            label: "Merge",
            value: task ? detailMergeSummary(task) : "—",
            tone: mergeTone,
            color: stageTone(mergeTone),
        },
    ]
}

function detailNextAction(task) {
    if (!task) return null
    switch (task.status) {
        case "backlog":
            return {
                title: "Backlog",
                detail: "Move this task to ready when work can begin.",
                actionLabel: "Task actions",
            }
        case "ready":
            return { title: "Ready to start", detail: "Claim this task to begin work.", actionLabel: "Task actions" }
        case "doing":
            return {
                title: "Work in progress",
                detail: task.owner ? `Owned by ${task.owner}.` : "No owner assigned.",
                actionLabel: "Task actions",
            }
        case "review":
            return {
                title: "Awaiting review",
                detail:
                    task.verify_required && !task.verified
                        ? "Complete verification, then record a review or finish."
                        : "Record a review or finish when approved.",
                actionLabel: "Task actions",
            }
        case "blocked":
            return {
                title: "Blocked",
                detail: task.blocked_reason || "Resolve the blocker to continue.",
                actionLabel: "Task actions",
            }
        case "done":
            return { title: "Done", detail: "No further action needed.", actionLabel: "Task actions" }
        case "cancelled":
            return {
                title: "Cancelled",
                detail: task.blocked_reason || "This task is cancelled.",
                actionLabel: "Task actions",
            }
        default:
            return { title: "Next step", detail: "Open Task actions to continue.", actionLabel: "Task actions" }
    }
}

function detailCiSummary(task) {
    const delivery = task && task.delivery
    if (!delivery) return "—"
    return `${delivery.checks_passing || 0}/${delivery.checks_total || 0} ${delivery.checks_state || "?"}`
}

function detailMergeSummary(task) {
    const delivery = task && task.delivery
    if (!delivery) return "—"
    return delivery.merged ? "Merged" : delivery.mergeable || delivery.merge_state || "—"
}

function detailModel(detail, tasks, order, activeTab) {
    const task = detail.task
    const sections = task ? detailSections(task, tasks) : []
    const metaGroups = task ? detailMetaModel(task, detail.id) : []
    const ids = Array.isArray(order) ? order : tasks.map((item) => item.id)
    const index = detail.id ? ids.indexOf(detail.id) : -1
    const tab = DETAIL_TABS.some((item) => item.id === activeTab) ? activeTab : "overview"
    return {
        id: detail.id,
        loading: detail.loading,
        error: detail.error,
        title: task ? task.title : detail.id,
        statusLine: task
            ? `${task.status} · P${task.priority} · ${visibleText(task.size) || "?"}/${visibleText(task.risk) || "?"}`
            : "",
        statusLabel: task ? statusLabel(task.status) : "",
        glyph: task ? statusGlyph(task.status) : "",
        chips: task ? detailChips(task) : [],
        stages: task ? taskStages(task) : [],
        nextAction: task ? detailNextAction(task) : null,
        reviewSummary: task ? detailReviewSummary(task) : "—",
        ciSummary: task ? detailCiSummary(task) : "—",
        mergeSummary: task ? detailMergeSummary(task) : "—",
        riskColor: task ? riskColor(visibleText(task.risk)) : "text-base",
        riskTone: task ? riskTone(visibleText(task.risk)) : "text-base",
        statusColor: task ? statusTone(task.status) : "text-base",
        metaGroups,
        meta: metaGroups.flatMap((group) => group.rows),
        sections,
        attachments:
            task && task.attachments
                ? task.attachments.map((item) => ({
                      id: item.id,
                      displayName: item.display_name,
                      mediaType: item.media_type,
                      sizeLabel: attachmentSize(item.byte_size),
                      storagePath: item.storage_path,
                      sha256: item.sha256,
                      byteSize: item.byte_size,
                  }))
                : [],
        trail: detailTrail(detail.history, detail.id, tasks),
        canBack: detail.history.length > 0,
        prevId: index > 0 ? ids[index - 1] : "",
        nextId: index >= 0 && index < ids.length - 1 ? ids[index + 1] : "",
        canPrev: index > 0,
        canNext: index >= 0 && index < ids.length - 1,
        tabs: DETAIL_TABS.map((item) => ({ id: item.id, label: item.label, active: item.id === tab })),
        activeTab: tab,
        changeRequest:
            task && task.delivery && task.delivery.pull_request_number ? `#${task.delivery.pull_request_number}` : "",
    }
}

function preferredView(mode, surface) {
    if (surface.narrow || !surface.hasShellTab) return { mode: "popup", forced: true }
    return { mode: mode === "popup" ? "popup" : "side", forced: false }
}

function toggledView(mode, surface) {
    if (surface.narrow || !surface.hasShellTab) return { mode: "popup", forced: true }
    return { mode: mode === "popup" ? "side" : "popup", forced: false }
}

function loopRestartToast(reply) {
    const source = reply || {}
    switch (source.action) {
        case "restarted":
            return source.retirement_failed
                ? {
                      text: "Fleet loop restarted. The previous Fleet loop could not be retired.",
                      variant: "default",
                  }
                : { text: "Fleet loop restarted.", variant: "success" }
        case "already_replaced":
            return { text: "Fleet loop already replaced. Nothing was changed.", variant: "default" }
        case "busy":
            return { text: "Another Fleet loop operation is running. Try again.", variant: "default" }
        case "no_session":
            return { text: "No Fleet loop is running. Run a tick first.", variant: "default" }
        case "config-error":
            return {
                text: "Fleet loop restart failed. Check the Fleet loop model configuration.",
                variant: "error",
            }
        default:
            return {
                text: "Fleet loop restart failed. Check Fleet loop status, then try again.",
                variant: "error",
            }
    }
}

function initialBoardState() {
    return {
        tasks: [],
        status: null,
        loop: null,
        loaded: false,
        refreshing: false,
        restarting: false,
        fleetMissing: false,
        filter: "",
        tagFilters: { board: [], lanes: {} },
        sort: defaultSortState(),
        detail: { ...EMPTY_DETAIL, history: [] },
        rules: { ...EMPTY_RULES, rules: [] },
        glossary: { ...EMPTY_GLOSSARY, terms: [] },
        viewMode: "side",
        sessionId: "",
        placement: "side",
        error: "",
        notice: "",
        displayView: "list",
        lane: "",
        collapsed: ["done", "cancelled"],
        riskFilter: false,
        detailTab: "overview",
    }
}

function isCompactLayout(placement, width) {
    return placement === "mobile" || (width > 0 && width <= COMPACT_MAX_WIDTH) || (placement === "popup" && width === 0)
}

function boardLayout(state, placement) {
    const width = Number.isFinite(state.width) && state.width > 0 ? state.width : 0
    if (width === 0) return { columnWidth: "full", gap: COLUMN_GAP, width, visibleColumns: 1 }
    const compact = isCompactLayout(placement, width)
    const pad = compact ? COMPACT_PANEL_PAD : PANEL_PAD
    const available = Math.max(1, width - 2 * pad)
    const visibleColumns = Math.max(1, Math.floor((available + COLUMN_GAP) / (COLUMN_WIDTH + COLUMN_GAP)))
    const columnWidth = Math.max(1, Math.floor((available - (visibleColumns - 1) * COLUMN_GAP) / visibleColumns))
    return { columnWidth, gap: COLUMN_GAP, width, visibleColumns }
}

function riskMatches(task, riskFilter) {
    return !riskFilter || visibleText(task.risk) === "risky"
}

function orderedColumnTasks(tasks, column, filter, tagFilters, riskFilter, sort, rank) {
    const activeSort = columnSort(sort.columns, column)
    const matched = columnTasksFor(tasks, column, filter, tagFilters).filter((task) => riskMatches(task, riskFilter))
    if (activeSort && activeSort.key === "topological") {
        return orderByTopology(matched, rank)
    }
    return sortTasks(matched, activeSort)
}

function taskOrder(state) {
    const filter = state.filter || ""
    const tagFilters = state.tagFilters || NO_TAG_FILTERS
    const riskFilter = Boolean(state.riskFilter)
    const sort = state.sort || defaultSortState()
    const tasks = state.tasks || []
    const validLane = BOARD_COLUMNS.some((column) => column.id === state.lane) ? state.lane : ""
    const columns = validLane ? BOARD_COLUMNS.filter((column) => column.id === validLane) : BOARD_COLUMNS
    const needsTopological = columns.some((column) => columnSort(sort.columns, column.id)?.key === "topological")
    const rank = needsTopological ? topologyRank(topologicalOrder(tasks).ids) : null
    return columns.flatMap((column) =>
        orderedColumnTasks(tasks, column.id, filter, tagFilters, riskFilter, sort, rank).map((task) => task.id),
    )
}

function applyBoardSort(state, choice, direction) {
    if (choice === "default") return { ...state, active: undefined, columns: {} }
    const sort = {
        key: choice,
        direction: choice === "topological" ? "asc" : direction || defaultDirection(choice),
    }
    return { ...state, active: sort, columns: sortedColumns(sort, state.columns) }
}

function flipBoardSort(state) {
    const current = state.active || DEFAULT_SORT
    if (current.key === "topological") return state
    const sort = { ...current, direction: otherDirection(current.direction) }
    return { ...state, active: sort, columns: sortedColumns(sort, state.columns) }
}

function boardModel(state, signalVersion) {
    const status = state.status
    const loop = state.loop
    const filter = state.filter || ""
    const filterQuery = filter.trim()
    const tasks = state.tasks || []
    const tagFilters = state.tagFilters || NO_TAG_FILTERS
    const tagFilterActive =
        tagFilters.board.length > 0 || Object.values(tagFilters.lanes).some((tags) => (tags ?? []).length > 0)
    const riskFilter = Boolean(state.riskFilter)
    const filterActive = filterQuery.length > 0 || tagFilterActive || riskFilter
    const showTagControls = tasks.some((task) => taskTags(task).length > 0) || tagFilterActive
    const boardTagLabel = boardTagButtonLabel(tagFilters)
    const sort = state.sort || defaultSortState()
    const error = state.error || ""
    const missing = Boolean(state.fleetMissing) && state.phase !== "loading"
    const loading = !state.loaded && !error && !missing
    const columnError = !state.loaded && Boolean(error)
    const displayView = state.displayView === "board" ? "board" : "list"
    const validLane = BOARD_COLUMNS.some((column) => column.id === state.lane) ? state.lane : ""
    const collapsedList = Array.isArray(state.collapsed) ? state.collapsed : ["done", "cancelled"]
    const detailTab = DETAIL_TABS.some((item) => item.id === state.detailTab) ? state.detailTab : "overview"
    const taskCounts = {}
    for (const task of tasks) taskCounts[task.status] = (taskCounts[task.status] || 0) + 1
    let matchCount = 0
    // The GUI receives only the active board tasks, so archived tasks and
    // their dependency edges cannot participate in this ranking. The terminal
    // and standalone views keep archived lanes in their full snapshots.
    const effectiveTopological = BOARD_COLUMNS.some(
        (column) => columnSort(sort.columns, column.id)?.key === "topological",
    )
    const anyTopological = effectiveTopological || (sort.active && sort.active.key === "topological")
    const topological = anyTopological ? topologicalOrder(tasks) : null
    const rank = topological ? topologyRank(topological.ids) : null
    const columns = BOARD_COLUMNS.map((column) => {
        const activeSort = columnSort(sort.columns, column.id)
        const items = state.loaded
            ? orderedColumnTasks(tasks, column.id, filter, tagFilters, riskFilter, sort, rank).map(cardModel)
            : []
        matchCount += items.length
        const totalCount = state.loaded ? taskCounts[column.id] || 0 : 0
        const collapsed = collapsedList.includes(column.id) && !filterActive && validLane !== column.id
        return {
            id: column.id,
            title: column.title,
            tagLabel: columnTagButtonLabel(tagFilters, column.id),
            sortLabel: activeSort ? sortKeyLabel(activeSort.key) : "Sort",
            direction: activeSort && activeSort.key !== "topological" ? directionHint(activeSort.direction) : "",
            hasSort: Boolean(activeSort),
            items,
            totalCount,
            countText: loading ? "…" : columnError ? "—" : String(items.length),
            laneCountText: loading ? "…" : columnError ? "—" : String(totalCount),
            collapsed,
            empty: !loading && items.length === 0,
            emptyText: columnError ? "Unavailable" : filterActive ? "No matches" : "No tasks",
            error: columnError,
            loading,
        }
    })
    const listColumns = columns.filter((column) =>
        validLane ? column.id === validLane : column.items.length > 0 || (filterActive && column.totalCount > 0),
    )
    const boardColumns = validLane ? columns.filter((column) => column.id === validLane) : columns
    const placement = state.placement || "side"
    const touchTargets = Boolean(state.touchTargets) || placement === "mobile"
    const width = Number.isFinite(state.width) && state.width > 0 ? state.width : 0
    const compact = isCompactLayout(placement, width)
    const layout = boardLayout(state, placement)
    const layoutSuffix = layout.width > 0 ? `:${layout.width}` : ""
    const orderColumns = validLane ? columns.filter((column) => column.id === validLane) : columns
    const order = orderColumns.flatMap((column) => column.items.map((item) => item.id))
    const detail = state.detail && state.detail.id ? detailModel(state.detail, tasks, order, detailTab) : null
    const rules = state.rules && state.rules.open ? rulesModel(state.rules) : null
    const glossary = state.glossary && state.glossary.open ? glossaryModel(state.glossary) : null
    const viewMode = state.viewMode || "side"
    const viewForced = Boolean(state.viewForced)
    const paused = Boolean(status && status.paused)
    const loopStatus = paused
        ? "Fleet loop paused"
        : loop && loop.session
          ? loop.running
              ? "Fleet loop running"
              : "Fleet loop idle"
          : "No Fleet loop"
    const loopGlyph = loop && loop.session && loop.running && !paused ? "●" : "○"
    const loopChipLabel = `${loopGlyph} ${loopStatus}`
    const readyCount =
        status && status.counts && Number.isFinite(status.counts.ready)
            ? status.counts.ready
            : state.loaded
              ? tasks.filter((task) => task.status === "ready").length
              : 0
    const laneTagsActive = Object.values(tagFilters.lanes).some((tags) => (tags ?? []).length > 0)
    const activeFilterCount = (tagFilters.board.length > 0 ? 1 : 0) + (riskFilter ? 1 : 0) + (laneTagsActive ? 1 : 0)
    const filterButtonLabel = activeFilterCount > 0 ? `Filter ${activeFilterCount}` : "Filter"
    const laneTagDetail = BOARD_COLUMNS.map((column) => {
        const tags = tagFilters.lanes[column.id] ?? []
        return tags.length > 0 ? `${column.title}: ${tags.map((tag) => `#${tag}`).join(" ")}` : ""
    })
        .filter(Boolean)
        .join(" · ")
    const filterDetail = [
        filterQuery ? `Search: ${filterQuery}` : "",
        tagFilters.board.length > 0 ? `Tags: ${tagFilters.board.map((tag) => `#${tag}`).join(" ")}` : "",
        laneTagDetail,
        riskFilter ? "Risky only" : "",
    ]
        .filter(Boolean)
        .join(" · ")
    const filterCountText = state.loaded ? `${matchCount} ${matchCount === 1 ? "match" : "matches"}` : error ? "—" : "…"
    const canAct =
        Boolean(state.loaded) &&
        !state.busy &&
        state.phase === "ready" &&
        Boolean(state.directory) &&
        Boolean(state.initialized) &&
        !state.fleetMissing
    const lanes = [
        { id: "", key: "fleet-lane-all", title: "All", label: "All", pressed: validLane === "" },
        ...LANE_ORDER.map((id) => {
            const column = columns.find((item) => item.id === id)
            return {
                id,
                key: `fleet-lane-${id}`,
                title: column.title,
                label: `${column.title} ${column.laneCountText}`,
                pressed: validLane === id,
            }
        }),
    ]
    const wip = status && status.wip ? status.wip : {}
    const loadValue = Number(wip.load) || 0
    const maxLoad = Number(wip.max_load) || 0
    const barCount = Math.max(0, Math.min(maxLoad, 12))
    const filled = Math.max(0, Math.min(loadValue, barCount))
    const bars = `${"▮".repeat(filled)}${"▯".repeat(barCount - filled)}`
    const loadBars = maxLoad > 0 ? `${bars} ${loadValue}/${maxLoad}` : `${loadValue}/${maxLoad}`
    const loadCompact = `${loadValue}/${maxLoad}`
    const pausedReason = status && status.paused_reason ? publicText(status.paused_reason, "") : ""
    const noticeBar = paused
        ? {
              paused: true,
              title: "Fleet loop paused.",
              text: pausedReason || "Ready tasks won't start on their own.",
              actionLabel: "Resume",
              actionKey: "fleet-pause",
              disabled: !canAct,
          }
        : state.loaded && readyCount > 0
          ? {
                paused: false,
                title: `${readyCount} ready ${readyCount === 1 ? "task" : "tasks"}`,
                text: "can start now",
                actionLabel: "Run tick",
                actionKey: "fleet-run",
                disabled: !canAct || Boolean(state.busy),
            }
          : null
    const pluginVersion = status && status.plugin_version ? status.plugin_version.trim() || "?" : "?"
    const footerVersion = status ? (compact ? `plugin ${pluginVersion}` : versionLabel(status)) : ""
    const sortActive = sort.active
    const sortLabel = sortActive ? sortKeyLabel(sortActive.key) : "Default order"
    return {
        version: `${state.version}:${signalVersion}${layoutSuffix}${touchTargets ? ":touch" : ""}`,
        placement,
        touchTargets,
        compact,
        layout,
        scrollCue: layout.visibleColumns < boardColumns.length,
        directory: state.directory || "",
        sessionId: state.sessionId || "",
        phase: state.phase || "idle",
        missing,
        loaded: Boolean(state.loaded),
        loading,
        refreshing: Boolean(state.refreshing),
        restarting: Boolean(state.restarting),
        busy: Boolean(state.busy),
        canAct,
        paused,
        loopStatus,
        loopChipLabel,
        filter,
        filterQuery,
        filterActive,
        tagFilters,
        tagFilterActive,
        riskFilter,
        showTagControls,
        boardTagLabel,
        filterButtonLabel,
        filterDetail,
        filterCountText,
        filterSummary: filterActive ? `${filterDetail} · ${filterCountText}` : "",
        matchCount: state.loaded ? matchCount : null,
        noMatch: state.loaded && filterActive && matchCount === 0,
        empty: state.loaded && !filterActive && tasks.length === 0,
        displayView,
        lane: validLane,
        lanes,
        archivedLane: { key: "fleet-lane-archived", label: "Archived" },
        collapsed: collapsedList,
        sortLabel,
        sync: Boolean(sort.sync),
        syncLabel: sortLinkLabel(sort.sync),
        viewMode,
        viewForced,
        viewLabel: viewForced ? "Popup only" : viewMode === "popup" ? "Side panel" : "Popup",
        viewButtonLabel: viewForced ? "Popup only" : compact ? "⤢" : viewMode === "popup" ? "Side panel" : "Popup",
        refreshLabel: compact ? "↻" : "Refresh",
        actionsLabel: compact ? "⋯" : "Fleet actions",
        addLabel: compact ? "+" : "Add task",
        counts: status ? countsLine(status) : "",
        versionLabel: status ? versionLabel(status) : "",
        footerVersion,
        load: status ? loadLine(status) : "",
        loadLabel: status ? (compact ? loadCompact : loadBars) : "",
        tick: status ? tickLine(status, loop) : "",
        loadingText: state.loadingStage || "Loading board…",
        error,
        sortWarning: anyTopological && topological && topological.hasCycle ? TOPOLOGICAL_CYCLE_WARNING : "",
        notice: state.notice || "",
        noticeBar,
        hasLoop: Boolean(loop && loop.session),
        orchestrator: orchestratorId(loop, state.sessionId || ""),
        orchestratorLabel: orchestratorLabel(
            loop,
            state.sessionId || "",
            "Open orchestrator",
            "Return to orchestrator",
        ),
        columns,
        listColumns,
        boardColumns,
        detail,
        detailTab,
        rules,
        glossary,
        region: glossary ? "glossary" : rules ? "rules" : "board",
    }
}

module.exports = {
    BOARD_COLUMNS,
    CARD_TAG_WIDTH,
    COLUMN_SORT_CHOICES,
    DETAIL_TABS,
    DEFAULT_SORT,
    EMPTY_DETAIL,
    EMPTY_GLOSSARY,
    EMPTY_RULES,
    NO_TAG_FILTERS,
    SORT_CHOICES,
    TASK_ACTION_LABELS,
    TOPOLOGICAL_CYCLE_WARNING,
    applyBoardSort,
    applyColumnSort,
    attachmentRows,
    attachmentSize,
    availableTaskActions,
    boardModel,
    boardTagButtonLabel,
    cardModel,
    cardTagLine,
    visibleText,
    publicText,
    columnSort,
    columnTagButtonLabel,
    columnTasksFor,
    compareTasks,
    orchestratorId,
    orchestratorLabel,
    countsLine,
    defaultDirection,
    defaultSortState,
    displayWidth,
    effectiveTags,
    parseTagInput,
    tagChipLine,
    tagFilterLabel,
    tagsMatch,
    taskTags,
    truncate,
    withBoardTagInput,
    withColumnTagInput,
    withLaneTags,
    deliveryBar,
    deliveryStack,
    deliverySummary,
    deliveryView,
    detailMetaGroups,
    detailMetaModel,
    detailMetaRows,
    detailModel,
    detailNextAction,
    detailSections,
    detailTrail,
    directionGlyph,
    directionHint,
    flipBoardSort,
    flipColumnSort,
    formatWhen,
    glossaryModel,
    initialBoardState,
    LANE_ORDER,
    loadLine,
    loopRestartToast,
    message,
    otherDirection,
    PANEL_DESIGN_TOKENS,
    preferredView,
    riskColor,
    riskTone,
    riskRole,
    rulesModel,
    sortChoiceOptions,
    sortDialogTitle,
    sortDirectionOptions,
    sortKeyLabel,
    sortKeyShort,
    sortLinkLabel,
    sortTasks,
    taskOrder,
    taskStages,
    statusGlyph,
    statusLabel,
    statusTone,
    taskLinkOf,
    tickLine,
    toggleSortSync,
    toggledColumnSorts,
    topologicalOrder,
    toggledView,
    versionLabel,
    visibleTasks,
    withColumnSort,
}
