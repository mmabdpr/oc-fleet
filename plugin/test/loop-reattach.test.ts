import assert from "node:assert/strict"
import test from "node:test"
import { LOOP_AGENT, LOOP_TITLE, type LoopCandidateSnapshot, type LoopSessionInfo } from "../src/loop-session.ts"
import {
    createLoopDiscovery,
    createLoopReattach,
    discoverLoopSession,
    isLoopCreateRefusal,
    resolveCreatedLoopSession,
    type LoopDiscoveryPorts,
    type LoopReattachDeps,
} from "../src/loop-reattach.ts"

const ROOT = "/repo"
const PARENT = "ses_parent"

function info(id: string, overrides: Partial<LoopSessionInfo & { archived?: number }> = {}): LoopSessionInfo {
    const { archived, ...rest } = overrides
    return {
        id,
        parentID: PARENT,
        agent: LOOP_AGENT,
        title: LOOP_TITLE,
        location: { directory: ROOT },
        time: archived === undefined ? {} : { archived },
        ...rest,
    }
}

function snap(overrides: Partial<LoopCandidateSnapshot> = {}): LoopCandidateSnapshot {
    return {
        candidate: null,
        placement: null,
        generation: 3,
        pending_create: null,
        fenced: [],
        diagnostic: null,
        ...overrides,
    }
}

type DiscoveryOptions = {
    live?: string
    stored?: string
    snapshot?: LoopCandidateSnapshot
    readSessionKey?: () => Promise<string | undefined>
    target?: (id: string) => Promise<LoopSessionInfo | undefined>
    pages?: Record<string, { records: LoopSessionInfo[]; continuation?: string }>
    list?: LoopDiscoveryPorts["listPage"]
    readCandidate?: (root: string) => Promise<LoopCandidateSnapshot>
    targetCalls?: string[]
    listInputs?: Array<{ directory: string; archived?: boolean; cursor?: string }>
}

function discoveryDeps(options: DiscoveryOptions = {}): LoopDiscoveryPorts {
    const pages = options.pages ?? { "": { records: [] } }
    return {
        liveSession: () => options.live,
        readSessionKey: options.readSessionKey ?? (async () => options.stored),
        targetSession: async (id) => {
            options.targetCalls?.push(id)
            return options.target ? await options.target(id) : undefined
        },
        listPage:
            options.list ??
            (async (input) => {
                options.listInputs?.push(input)
                const page = pages[input.cursor ?? ""]
                if (!page) throw new Error(`missing page ${input.cursor ?? "root"}`)
                return page
            }),
        candidates: {
            readCandidate: options.readCandidate ?? (async () => options.snapshot ?? snap()),
        },
    }
}

type ReattachCalls = {
    place: string[]
    remember: string[]
    retire: string[]
    archive: string[]
    resolveParent: Array<string | undefined>
    resolveCreate: Array<{ id: string; generation: number; session: string }>
    releaseCreate: Array<{ id: string; generation: number }>
    logError: string[]
    sequence: string[]
}

function reattachFixture(options: DiscoveryOptions = {}, overrides: Partial<LoopReattachDeps> = {}) {
    const calls: ReattachCalls = {
        place: [],
        remember: [],
        retire: [],
        archive: [],
        resolveParent: [],
        resolveCreate: [],
        releaseCreate: [],
        logError: [],
        sequence: [],
    }
    const discovery = discoveryDeps(options)
    const deps: LoopReattachDeps = {
        ...discovery,
        candidates: {
            readCandidate: discovery.candidates.readCandidate,
            clearCandidate: async (_root, generation) => {
                calls.sequence.push(`clear:${String(generation)}`)
                return { action: "cleared", generation: generation + 1 }
            },
        },
        place: async (_root, id) => {
            calls.place.push(id)
            calls.sequence.push(`place:${id}`)
            return { action: "placed" }
        },
        remember: async (_root, id) => {
            calls.remember.push(id)
            calls.sequence.push(`remember:${id}`)
        },
        retireSession: async (_root, id) => {
            calls.retire.push(id)
            calls.sequence.push(`retire:${id}`)
        },
        archiveSession: async (id) => {
            calls.archive.push(id)
            calls.sequence.push(`archive:${id}`)
        },
        resolveParent: async (_root, parent) => {
            calls.resolveParent.push(parent)
            return PARENT
        },
        resolveCreate: async (_root, input) => {
            calls.resolveCreate.push(input)
            calls.sequence.push(`resolve:${input.id}:${String(input.generation)}:${input.session}`)
            return { action: "resolved", generation: input.generation + 1 }
        },
        releaseCreate: async (_root, input) => {
            calls.releaseCreate.push(input)
            calls.sequence.push(`release:${input.id}:${String(input.generation)}`)
            return { action: "released", generation: input.generation + 1 }
        },
        logError: (message) => {
            calls.logError.push(message)
        },
        ...overrides,
    }
    return { deps, calls }
}

// Contract: host lookup and listing doubles match "session lookup contract" and
// "session pagination contract" cases in loop-session.test.ts.
// Test kind: collaboration (port-driven).
test("discovery prefers a tracked parented loop over placement and orphan sessions", async () => {
    // Arrange
    const tracked = info("ses_tracked")
    const placed = info("ses_placed")
    const orphan = info("ses_orphan")
    const deps = discoveryDeps({
        live: "ses_tracked",
        stored: "ses_tracked",
        snapshot: snap({ placement: "ses_placed" }),
        target: async (id) => (id === "ses_tracked" ? tracked : id === "ses_placed" ? placed : orphan),
        pages: { "": { records: [orphan, placed] } },
    })

    // Act
    const result = await discoverLoopSession(ROOT, deps)

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.session, "ses_tracked")
    assert.equal(result.source, "tracked")
    assert.equal(result.info, tracked)
    assert.deepEqual(result.sessions, ["ses_orphan", "ses_placed", "ses_tracked"])
    assert.deepEqual(result.loopSessions, result.sessions)
    assert.equal(result.placement, "ses_placed")
})

// Test kind: collaboration (port-driven).
test("discovery uses placement when tracking is absent", async () => {
    // Arrange
    const placed = info("ses_placed")
    const orphan = info("ses_orphan")
    const deps = discoveryDeps({
        snapshot: snap({ placement: "ses_placed" }),
        target: async (id) => (id === "ses_placed" ? placed : orphan),
        pages: { "": { records: [orphan] } },
    })

    // Act
    const result = await discoverLoopSession(ROOT, deps)

    // Assert
    assert.deepEqual([result.state, result.session, result.source], ["found", "ses_placed", "placement"])
})

// Test kind: collaboration (port-driven).
test("discovery uses a sole parented orphan when tracking and placement are absent", async () => {
    // Arrange
    const orphan = info("ses_orphan")
    const deps = discoveryDeps({
        target: async (id) => (id === "ses_orphan" ? orphan : undefined),
        pages: { "": { records: [orphan] } },
    })

    // Act
    const result = await discoverLoopSession(ROOT, deps)

    // Assert
    assert.deepEqual([result.state, result.session, result.source], ["found", "ses_orphan", "orphan"])
})

// Test kind: collaboration (port-driven).
const discoveryClassificationCases: Array<{
    name: string
    options: DiscoveryOptions
    expected: { state: string; sessions: string[]; unparented?: string[]; pendingCreate?: string; fenced?: string[] }
}> = [
    {
        name: "parentless sole orphan",
        options: {
            target: async (id: string) =>
                id === "ses_parentless" ? info("ses_parentless", { parentID: null }) : undefined,
            pages: { "": { records: [info("ses_parentless", { parentID: null })] } },
        },
        expected: { state: "parentless", sessions: ["ses_parentless"] },
    },
    {
        name: "tracked parentless wins over orphan",
        options: {
            live: "ses_parentless",
            target: async (id: string) =>
                id === "ses_parentless" ? info("ses_parentless", { parentID: null }) : info("ses_orphan"),
            pages: { "": { records: [info("ses_orphan")] } },
        },
        expected: {
            state: "parentless",
            sessions: ["ses_orphan", "ses_parentless"],
            unparented: ["ses_parentless"],
        },
    },
    {
        name: "ambiguous unplaced",
        options: {
            target: async (id: string) => (id === "ses_orphan" ? info("ses_orphan") : info("ses_other")),
            pages: { "": { records: [info("ses_orphan"), info("ses_other")] } },
        },
        expected: { state: "ambiguous", sessions: ["ses_orphan", "ses_other"] },
    },
    {
        name: "pending with empty listing",
        options: { snapshot: snap({ pending_create: "pending-1", generation: 7 }) },
        expected: { state: "pending", pendingCreate: "pending-1", sessions: [] },
    },
    {
        name: "none",
        options: {},
        expected: { state: "none", sessions: [] },
    },
    {
        name: "fenced session is never selected",
        options: {
            snapshot: snap({ placement: "ses_orphan", fenced: ["ses_orphan"] }),
            target: async () => info("ses_orphan"),
            pages: { "": { records: [info("ses_orphan")] } },
        },
        expected: { state: "none", sessions: [], fenced: ["ses_orphan"] },
    },
]

for (const entry of discoveryClassificationCases) {
    test(`discovery classifies ${entry.name}`, async () => {
        // Arrange
        const deps = discoveryDeps(entry.options)

        // Act
        const result = await discoverLoopSession(ROOT, deps)

        // Assert
        assert.equal(result.state, entry.expected.state)
        assert.deepEqual(result.sessions, entry.expected.sessions)
        if (entry.expected.unparented) assert.deepEqual(result.unparented, entry.expected.unparented)
        if (entry.expected.pendingCreate) assert.equal(result.pendingCreate, entry.expected.pendingCreate)
        if (entry.expected.fenced) assert.deepEqual(result.fenced, entry.expected.fenced)
    })
}

// Test kind: collaboration (port-driven).
test("discovery skips archived, foreign, and non-loop records and paginates with an opaque cursor", async () => {
    // Arrange
    const archived = info("ses_archived", { archived: 10 })
    const foreign = info("ses_foreign", { location: { directory: "/other" } })
    const plain = info("ses_plain", { agent: "fleet", title: "Main fleet agent" })
    const orphan = info("ses_orphan")
    const listInputs: Array<{ directory: string; archived?: boolean; cursor?: string }> = []
    const deps = discoveryDeps({
        pages: {
            "": { records: [archived, foreign, plain], continuation: "cursor-2" },
            "cursor-2": { records: [orphan] },
        },
        listInputs,
    })

    // Act
    const result = await discoverLoopSession(ROOT, deps)

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.session, "ses_orphan")
    assert.deepEqual(listInputs, [
        { directory: ROOT, archived: false },
        { directory: ROOT, archived: false, cursor: "cursor-2" },
    ])
})

// Test kind: collaboration (port-driven).
const discoveryFailureCases: Array<{
    name: string
    options: DiscoveryOptions
    kind: string
    pattern: RegExp
}> = [
    {
        name: "snapshot failure",
        options: {
            readCandidate: async () => {
                throw new Error("engine probe offline")
            },
        },
        kind: "snapshot",
        pattern: /cannot verify that no other Fleet loop is live.*engine probe offline/,
    },
    {
        name: "corrupt diagnostic",
        options: { snapshot: snap({ diagnostic: "loop/lifecycle.json is corrupt" }) },
        kind: "diagnostic",
        pattern: /cannot verify its lifecycle state.*loop\/lifecycle\.json is corrupt/,
    },
    {
        name: "tracking failure",
        options: {
            readSessionKey: async () => {
                throw new Error("storage offline")
            },
        },
        kind: "tracking",
        pattern: /cannot read its session tracking.*storage offline/,
    },
    {
        name: "tracked lookup failure",
        options: {
            live: "ses_tracked",
            target: async () => {
                throw new Error("host lookup offline")
            },
        },
        kind: "lookup",
        pattern: /cannot verify an existing Fleet loop.*host lookup offline/,
    },
    {
        name: "placement lookup failure",
        options: {
            snapshot: snap({ placement: "ses_placed" }),
            target: async () => {
                throw new Error("host lookup offline")
            },
        },
        kind: "placement-lookup",
        pattern: /cannot verify the existing loop placement.*host lookup offline/,
    },
    {
        name: "list failure",
        options: {
            list: async () => {
                throw new Error("session list offline")
            },
        },
        kind: "list",
        pattern: /cannot list sessions for this project.*session list offline/,
    },
    {
        name: "repeated cursor",
        options: {
            pages: { "": { records: [], continuation: "same" }, same: { records: [], continuation: "same" } },
        },
        kind: "cursor",
        pattern: /repeated a continuation cursor/,
    },
]

for (const entry of discoveryFailureCases) {
    test(`discovery reports unknown on ${entry.name}`, async () => {
        // Arrange
        const deps = discoveryDeps(entry.options)

        // Act
        const result = await discoverLoopSession(ROOT, deps)

        // Assert
        assert.equal(result.state, "unknown")
        assert.equal(result.failure?.kind, entry.kind)
        assert.match(result.error ?? "", entry.pattern)
    })
}

// Test kind: collaboration (port-driven).
test("discovery keeps known ids in an unknown result after a later lookup or list failure", async () => {
    // Arrange
    const tracked = info("ses_tracked")
    const deps = discoveryDeps({
        live: "ses_tracked",
        target: async (id) => (id === "ses_tracked" ? tracked : undefined),
        list: async () => {
            throw new Error("list offline")
        },
    })

    // Act
    const result = await discoverLoopSession(ROOT, deps)

    // Assert
    assert.equal(result.state, "unknown")
    assert.deepEqual(result.sessions, ["ses_tracked"])
    assert.equal(result.failure?.kind, "list")
})

// Test kind: collaboration (port-driven).
test("discovery ignores tracked foreign sessions and a placement already checked as tracked", async () => {
    // Arrange
    const trackedCalls: string[] = []
    const deps = discoveryDeps({
        live: "ses_foreign",
        stored: "ses_foreign",
        snapshot: snap({ placement: "ses_foreign" }),
        targetCalls: trackedCalls,
        target: async (id) => info(id, { location: { directory: "/other" } }),
    })

    // Act
    const result = await discoverLoopSession(ROOT, deps)

    // Assert
    assert.equal(result.state, "none")
    assert.deepEqual(trackedCalls, ["ses_foreign"])
})

// Test kind: collaboration (port-driven).
test("discovery keeps the tracked record when the host list also returns it", async () => {
    // Arrange
    const tracked = info("ses_tracked", { title: "custom" })
    const listed = info("ses_tracked")
    const deps = discoveryDeps({
        live: "ses_tracked",
        target: async () => tracked,
        pages: { "": { records: [listed] } },
    })

    // Act
    const result = await discoverLoopSession(ROOT, deps)

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.info, tracked)
    assert.equal(result.source, "tracked")
})

// Test kind: collaboration (port-driven).
test("discovery accepts a listed loop whose agent is the loop agent without the title", async () => {
    // Arrange
    const listed = info("ses_agent", { title: "Other title" })
    const deps = discoveryDeps({
        target: async (id) => (id === "ses_agent" ? listed : undefined),
        pages: { "": { records: [listed] } },
    })

    // Act
    const result = await discoverLoopSession(ROOT, deps)

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.session, "ses_agent")
})

// Test kind: collaboration (port-driven).
test("discovery ignores a tracked session that a strict lookup reports absent", async () => {
    // Arrange
    const deps = discoveryDeps({ live: "ses_gone", target: async () => undefined })

    // Act
    const result = await discoverLoopSession(ROOT, deps)

    // Assert
    assert.equal(result.state, "none")
})

// Test kind: collaboration (port-driven).
test("reconcile adopts an orphan in place, remember, reread, resolve, settle order", async () => {
    // Arrange
    const orphan = info("ses_orphan")
    const snapshots: LoopCandidateSnapshot[] = [
        snap({ candidate: "ses_old", pending_create: "pending-1", generation: 4 }),
        snap({ candidate: "ses_old", pending_create: "pending-1", generation: 5 }),
    ]
    let readIndex = 0
    const options: DiscoveryOptions = {
        snapshot: snap({ candidate: "ses_old", pending_create: "pending-1", generation: 4 }),
        target: async (id) => (id === "ses_orphan" ? orphan : id === "ses_old" ? info("ses_old") : undefined),
        pages: { "": { records: [orphan] } },
    }
    const { deps, calls } = reattachFixture(options, {
        candidates: {
            readCandidate: async () => snapshots[Math.min(readIndex++, snapshots.length - 1)],
            clearCandidate: async (_root, generation) => {
                calls.sequence.push(`clear:${String(generation)}`)
                return { action: "cleared", generation: generation + 1 }
            },
        },
    })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT, { parentSessionID: "ses_parent" })

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.session, "ses_orphan")
    assert.equal(result.adopted, true)
    assert.deepEqual(calls.sequence, [
        "place:ses_orphan",
        "remember:ses_orphan",
        "resolve:pending-1:5:ses_orphan",
        "archive:ses_old",
        "clear:5",
    ])
    assert.equal(readIndex, 4)
})

// Test kind: collaboration (port-driven).
test("reconcile leaves an already tracked, placed loop untouched", async () => {
    // Arrange
    const tracked = info("ses_tracked")
    const { deps, calls } = reattachFixture({
        live: "ses_tracked",
        snapshot: snap({ placement: "ses_tracked" }),
        target: async (id) => (id === "ses_tracked" ? tracked : undefined),
        pages: { "": { records: [tracked] } },
    })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.adopted, undefined)
    assert.deepEqual([...calls.place, ...calls.remember, ...calls.resolveCreate], [])
})

// Test kind: collaboration (port-driven).
test("reconcile retries a stale resolve once when the pending id is unchanged", async () => {
    // Arrange
    const orphan = info("ses_orphan")
    const snapshots = [
        snap({ pending_create: "pending-1", generation: 4 }),
        snap({ pending_create: "pending-1", generation: 5 }),
    ]
    let readIndex = 0
    const resolveInputs: Array<{ id: string; generation: number; session: string }> = []
    const { deps } = reattachFixture(
        {
            snapshot: snap({ pending_create: "pending-1", generation: 4 }),
            target: async (id) => (id === "ses_orphan" ? orphan : undefined),
            pages: { "": { records: [orphan] } },
        },
        {
            candidates: {
                readCandidate: async () => snapshots[Math.min(readIndex++, snapshots.length - 1)],
                clearCandidate: async (_root, generation) => ({ action: "none", generation }),
            },
            resolveCreate: async (_root, input) => {
                resolveInputs.push(input)
                return resolveInputs.length === 1
                    ? { action: "stale", generation: input.generation }
                    : { action: "resolved", generation: input.generation + 1 }
            },
        },
    )

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "found")
    assert.deepEqual(resolveInputs, [
        { id: "pending-1", generation: 5, session: "ses_orphan" },
        { id: "pending-1", generation: 5, session: "ses_orphan" },
    ])
})

// Test kind: collaboration (port-driven).
const pendingResolutionFailureCases: Array<{
    name: string
    snapshots: LoopCandidateSnapshot[]
    resolve: (
        input: { id: string; generation: number; session: string },
        count: number,
    ) => Promise<{ action: string; generation: number }>
    pattern: RegExp
}> = [
    {
        name: "stale twice",
        snapshots: [
            snap({ pending_create: "pending-1", generation: 4 }),
            snap({ pending_create: "pending-1", generation: 5 }),
        ],
        resolve: async (input) => ({ action: "stale", generation: input.generation }),
        pattern: /remained stale after a retry/,
    },
    {
        name: "changed after stale",
        snapshots: [
            snap({ pending_create: "pending-1", generation: 4 }),
            snap({ pending_create: "pending-2", generation: 5 }),
        ],
        resolve: async (input) => ({ action: "stale", generation: input.generation }),
        pattern: /changed to pending-2 after a stale resolve/,
    },
    {
        name: "cleared after stale",
        snapshots: [
            snap({ pending_create: "pending-1", generation: 4 }),
            snap({ pending_create: null, generation: 5 }),
        ],
        resolve: async (input) => ({ action: "stale", generation: input.generation }),
        pattern: /changed to none after a stale resolve/,
    },
    {
        name: "resolve refused",
        snapshots: [snap({ pending_create: "pending-1", generation: 4 })],
        resolve: async (input) => ({ action: "refused", generation: input.generation }),
        pattern: /could not be resolved.*\(refused\)/,
    },
    {
        name: "resolve error",
        snapshots: [snap({ pending_create: "pending-1", generation: 4 })],
        resolve: async () => {
            throw new Error("resolve offline")
        },
        pattern: /could not be resolved.*resolve offline/,
    },
    {
        name: "reread error",
        snapshots: [snap({ pending_create: "pending-1", generation: 4 })],
        resolve: async (input) => ({ action: "stale", generation: input.generation }),
        pattern: /could not be re-read.*resolve offline/,
    },
]

for (const entry of pendingResolutionFailureCases) {
    test(`reconcile fails when pending resolution encounters ${entry.name}`, async () => {
        // Arrange
        const orphan = info("ses_orphan")
        let reads = 0
        let resolves = 0
        const readCandidate = async () => {
            if (entry.name === "reread error" && reads > 0) throw new Error("resolve offline")
            return entry.snapshots[Math.min(reads++, entry.snapshots.length - 1)]
        }
        const { deps } = reattachFixture(
            {
                snapshot: entry.snapshots[0],
                target: async (id) => (id === "ses_orphan" ? orphan : undefined),
                pages: { "": { records: [orphan] } },
            },
            {
                candidates: {
                    readCandidate,
                    clearCandidate: async (_root, generation) => ({ action: "none", generation }),
                },
                resolveCreate: async (_root, input) => entry.resolve(input, ++resolves),
            },
        )
        // The fixture's discovery snapshot reader is replaced; align the first discovery read.
        let first = true
        deps.candidates.readCandidate = async (_root) => {
            if (first) {
                first = false
                return entry.snapshots[0]
            }
            return await readCandidate()
        }

        // Act
        const result = await createLoopReattach(deps).reconcile(ROOT)

        // Assert
        assert.equal(result.state, "failed")
        assert.match(result.error ?? "", entry.pattern)
    })
}

// Test kind: collaboration (port-driven).
test("reconcile retires fenced-unarchived sessions, then adopts the remaining loop", async () => {
    // Arrange
    const fenced = info("ses_fenced")
    const orphan = info("ses_orphan")
    const retired: string[] = []
    const { deps, calls } = reattachFixture(
        {
            snapshot: snap({ fenced: ["ses_fenced"] }),
            target: async (id) => (id === "ses_fenced" ? fenced : id === "ses_orphan" ? orphan : undefined),
            pages: { "": { records: [fenced, orphan] } },
        },
        {
            retireSession: async (_root, id) => {
                retired.push(id)
                calls.retire.push(id)
            },
        },
    )
    let fencedVisible = true
    const originalList = deps.listPage
    deps.listPage = async (input) => {
        const page = await originalList(input)
        return { records: fencedVisible ? page.records : page.records.filter((record) => record.id !== "ses_fenced") }
    }
    const originalRead = deps.candidates.readCandidate
    deps.candidates.readCandidate = async (root) => {
        const snapshot = await originalRead(root)
        return fencedVisible ? snapshot : { ...snapshot, fenced: [] }
    }
    deps.retireSession = async (_root, id) => {
        retired.push(id)
        calls.retire.push(id)
        fencedVisible = false
    }

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.session, "ses_orphan")
    assert.deepEqual(retired, ["ses_fenced"])
    assert.deepEqual(calls.remember, ["ses_orphan"])
})

// Test kind: collaboration (port-driven).
const fencedRetireCases: Array<{
    name: string
    fenced: string[]
    target: (orphan: LoopSessionInfo) => (id: string) => Promise<LoopSessionInfo | undefined>
    retire?: (id: string) => Promise<void>
    expected: string
    pattern?: RegExp
}> = [
    {
        name: "absent fenced",
        fenced: ["ses_missing"],
        target: (orphan) => async (id) => (id === "ses_orphan" ? orphan : undefined),
        expected: "found",
    },
    {
        name: "archived fenced",
        fenced: ["ses_archived"],
        target: (orphan) => async (id) =>
            id === "ses_archived" ? info("ses_archived", { archived: 2 }) : id === "ses_orphan" ? orphan : undefined,
        expected: "found",
    },
    {
        name: "foreign fenced",
        fenced: ["ses_foreign"],
        target: (orphan) => async (id) =>
            id === "ses_foreign"
                ? info("ses_foreign", { location: { directory: "/other" } })
                : id === "ses_orphan"
                  ? orphan
                  : undefined,
        expected: "found",
    },
    {
        name: "fenced lookup fails",
        fenced: ["ses_fenced"],
        target: () => async () => {
            throw new Error("fenced lookup offline")
        },
        expected: "failed",
        pattern: /cannot verify fenced session.*fenced lookup offline/,
    },
    {
        name: "fenced retire fails",
        fenced: ["ses_fenced"],
        target: (orphan) => async (id) =>
            id === "ses_fenced" ? info("ses_fenced") : id === "ses_orphan" ? orphan : undefined,
        retire: async () => {
            throw new Error("fence archive offline")
        },
        expected: "failed",
        pattern: /could not be retired.*fence archive offline/,
    },
]

for (const entry of fencedRetireCases) {
    test(`reconcile handles ${entry.name} while cleaning fenced sessions`, async () => {
        // Arrange
        const orphan = info("ses_orphan")
        const { deps } = reattachFixture(
            {
                snapshot: snap({ fenced: entry.fenced }),
                target: entry.target(orphan),
                pages: { "": { records: [orphan] } },
            },
            {
                ...(entry.retire
                    ? {
                          retireSession: async (_root: string, id: string) => {
                              await entry.retire?.(id)
                          },
                      }
                    : {}),
            },
        )

        // Act
        const result = await createLoopReattach(deps).reconcile(ROOT)

        // Assert
        assert.equal(result.state, entry.expected)
        if (entry.pattern) assert.match(result.error ?? "", entry.pattern)
    })
}

// Test kind: collaboration (port-driven).
test("reconcile retires a sole parentless Fleet loop only when a parent resolves", async () => {
    // Arrange
    const parentless = info("ses_parentless", { parentID: null })
    const retired: string[] = []
    let parentlessVisible = true
    const { deps, calls } = reattachFixture(
        {
            live: "ses_parentless",
            target: async (id) => (id === "ses_parentless" && parentlessVisible ? parentless : undefined),
            pages: { "": { records: [parentless] } },
        },
        {
            retireSession: async (_root, id) => {
                retired.push(id)
                parentlessVisible = false
            },
        },
    )
    deps.liveSession = () => (parentlessVisible ? "ses_parentless" : undefined)
    const originalReadKey = deps.readSessionKey
    deps.readSessionKey = async (root) => (parentlessVisible ? await originalReadKey(root) : undefined)
    const originalList = deps.listPage
    deps.listPage = async (input) => {
        const page = await originalList(input)
        return { records: parentlessVisible ? page.records : page.records.filter((r) => r.id !== "ses_parentless") }
    }

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "none")
    assert.deepEqual(retired, ["ses_parentless"])
    assert.deepEqual(calls.resolveParent, [undefined])
    assert.deepEqual(
        result.retired?.map((entry) => ({ id: entry.id, current: entry.current })),
        [{ id: "ses_parentless", current: true }],
    )
})

// Test kind: collaboration (port-driven).
test("reconcile refuses a sole parentless Fleet loop when no parent resolves", async () => {
    // Arrange
    const parentless = info("ses_parentless", { parentID: null })
    const { deps, calls } = reattachFixture(
        {
            live: "ses_parentless",
            target: async (id) => (id === "ses_parentless" ? parentless : undefined),
            pages: { "": { records: [parentless] } },
        },
        { resolveParent: async () => undefined },
    )

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "parentless")
    assert.match(result.error ?? "", /must be a subagent.*ses_parentless/)
    assert.equal(calls.retire.length, 0)
})

// Test kind: collaboration (port-driven).
test("reconcile fails when parent lookup throws during parentless retirement", async () => {
    // Arrange
    const parentless = info("ses_parentless", { parentID: null })
    const { deps } = reattachFixture(
        {
            live: "ses_parentless",
            target: async (id) => (id === "ses_parentless" ? parentless : undefined),
            pages: { "": { records: [parentless] } },
        },
        {
            resolveParent: async () => {
                throw new Error("parent lookup offline")
            },
        },
    )

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "failed")
    assert.match(result.error ?? "", /could not resolve a parent.*parent lookup offline/)
})

// Test kind: collaboration (port-driven).
test("reconcile fails when retiring a parentless Fleet loop throws", async () => {
    // Arrange
    const parentless = info("ses_parentless", { parentID: null })
    const { deps } = reattachFixture(
        {
            live: "ses_parentless",
            target: async (id) => (id === "ses_parentless" ? parentless : undefined),
            pages: { "": { records: [parentless] } },
        },
        {
            retireSession: async () => {
                throw new Error("retire offline")
            },
        },
    )

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "failed")
    assert.match(result.error ?? "", /could not be retired.*retire offline/)
})

// Test kind: collaboration (port-driven).
test("reconcile blocks ambiguous discovery without writing", async () => {
    // Arrange
    const orphan = info("ses_orphan")
    const other = info("ses_other")
    const { deps, calls } = reattachFixture({
        target: async (id) => (id === "ses_orphan" ? orphan : other),
        pages: { "": { records: [orphan, other] } },
    })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "ambiguous")
    assert.match(result.error ?? "", /ses_orphan.*ses_other/)
    assert.deepEqual([...calls.place, ...calls.retire], [])
})

// Test kind: collaboration (port-driven).
test("reconcile blocks unknown discovery without writing", async () => {
    // Arrange
    const { deps, calls } = reattachFixture({ snapshot: snap({ diagnostic: "corrupt lifecycle" }) })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "unknown")
    assert.match(result.error ?? "", /corrupt lifecycle/)
    assert.deepEqual([...calls.place, ...calls.retire], [])
})

// Test kind: collaboration (port-driven).
test("a Fleet loop listed after a pending observation is adopted", async () => {
    // Arrange
    const pending = "pending-1"
    const listed: LoopSessionInfo[] = []
    const orphan = info("ses_orphan")
    const releases: string[] = []
    const { deps } = reattachFixture(
        {
            readCandidate: async () => snap({ pending_create: pending, generation: 2 }),
            pages: { "": { records: listed } },
            target: async (id) => (id === "ses_orphan" ? orphan : undefined),
        },
        {
            releaseCreate: async (_root, input) => {
                releases.push(input.id)
                return { action: "released", generation: 3 }
            },
        },
    )
    const port = createLoopReattach(deps)
    const primed = await port.reconcile(ROOT)
    if (primed.state !== "pending") throw new Error(`setup: expected pending, got ${primed.state}`)
    listed.push(orphan)

    // Act
    const result = await port.reconcile(ROOT)

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.adopted, true)
    assert.deepEqual(releases, [])
})

// Test kind: collaboration (port-driven).
test("pending create adopts a late loop without releasing its reservation", async () => {
    // Arrange
    const pending = "pending-1"
    const late: LoopSessionInfo[] = []
    const orphan = info("ses_orphan")
    const { deps, calls } = reattachFixture(
        {
            readCandidate: async () => snap({ pending_create: pending, generation: 2 }),
            pages: { "": { records: late } },
            target: async (id) => (id === "ses_orphan" ? orphan : undefined),
        },
        {
            releaseCreate: async () => {
                late.push(orphan)
                return { action: "released", generation: 3 }
            },
        },
    )
    const port = createLoopReattach(deps)
    const primed = await port.reconcile(ROOT)
    if (primed.state !== "pending") throw new Error(`setup: expected pending, got ${primed.state}`)
    late.push(orphan)

    // Act
    const result = await port.reconcile(ROOT)

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.session, "ses_orphan")
    assert.equal(result.adopted, true)
    assert.deepEqual(calls.place, ["ses_orphan"])
    assert.deepEqual(calls.releaseCreate, [])
})

// Test kind: collaboration (port-driven).
test("reconcile leaves a leftover candidate for the separate cleanup step when no live loop exists", async () => {
    // Arrange
    const archived: string[] = []
    const { deps } = reattachFixture(
        {
            snapshot: snap({ candidate: "ses_old", generation: 4 }),
            target: async (id) => (id === "ses_old" ? info("ses_old") : undefined),
        },
        {
            archiveSession: async (id) => {
                archived.push(id)
            },
        },
    )
    const port = createLoopReattach(deps)

    // Act
    const settled = await port.reconcile(ROOT)

    // Assert
    assert.equal(settled.state, "none")
    assert.deepEqual(archived, [])
})

const adoptFailureCases: Array<{
    name: string
    overrides: Partial<LoopReattachDeps>
    snapshots?: LoopCandidateSnapshot[]
    pattern: RegExp
}> = [
    {
        name: "place fails",
        overrides: {
            place: async () => {
                throw new Error("place offline")
            },
        },
        pattern: /could not be adopted.*place offline/,
    },
    {
        name: "remember fails",
        overrides: {
            remember: async () => {
                throw new Error("storage offline")
            },
        },
        pattern: /could not be adopted.*storage offline/,
    },
    {
        name: "reread diagnostic",
        snapshots: [snap(), snap({ diagnostic: "corrupt" })],
        overrides: {},
        pattern: /cannot verify its lifecycle state after adopting.*corrupt/,
    },
    {
        name: "reread fails",
        snapshots: [snap()],
        overrides: {
            candidates: {
                readCandidate: (() => {
                    let calls = 0
                    return async () => {
                        calls += 1
                        if (calls > 1) throw new Error("reread offline")
                        return snap()
                    }
                })(),
                clearCandidate: async (_root, generation) => ({ action: "none", generation }),
            },
        },
        pattern: /could not be adopted.*reread offline/,
    },
    {
        name: "candidate retained",
        snapshots: [snap({ candidate: "ses_old" })],
        overrides: {
            archiveSession: async () => {
                throw new Error("archive offline")
            },
        },
        pattern: /archive offline/,
    },
]

for (const entry of adoptFailureCases) {
    test(`reconcile fails when adoption encounters ${entry.name}`, async () => {
        // Arrange
        const orphan = info("ses_orphan")
        let reads = 0
        const snapshots = entry.snapshots ?? [snap()]
        const { deps } = reattachFixture(
            {
                snapshot: snapshots[0],
                target: async (id) => (id === "ses_orphan" ? orphan : id === "ses_old" ? info("ses_old") : undefined),
                pages: { "": { records: [orphan] } },
            },
            {
                ...entry.overrides,
                candidates: entry.overrides.candidates ?? {
                    readCandidate: async () => snapshots[Math.min(reads++, snapshots.length - 1)],
                    clearCandidate: async (_root, generation) => ({ action: "cleared", generation }),
                },
            },
        )

        // Act
        const result = await createLoopReattach(deps).reconcile(ROOT)

        // Assert
        assert.equal(result.state, "failed")
        assert.match(result.error ?? "", entry.pattern)
    })
}

// Test kind: collaboration (port-driven).
const checkOrphan = info("ses_orphan")
const checkOther = info("ses_other")
const checkReplacementCases: Array<{
    name: string
    options: DiscoveryOptions
    replaced?: string
    ok: boolean
    pattern?: RegExp
}> = [
    { name: "none", options: {}, ok: true },
    {
        name: "replaced session with no extras",
        options: {
            live: "ses_orphan",
            snapshot: snap({ placement: "ses_orphan" }),
            target: async () => checkOrphan,
            pages: { "": { records: [checkOrphan] } },
        },
        replaced: "ses_orphan",
        ok: true,
    },
    {
        name: "found without replaced",
        options: {
            live: "ses_orphan",
            snapshot: snap({ placement: "ses_orphan" }),
            target: async () => checkOrphan,
            pages: { "": { records: [checkOrphan] } },
        },
        ok: false,
        pattern: /another Fleet loop is already live.*ses_orphan/,
    },
    {
        name: "unknown",
        options: { snapshot: snap({ diagnostic: "corrupt" }) },
        ok: false,
        pattern: /cannot verify the existing Fleet loops.*corrupt/,
    },
    {
        name: "ambiguous",
        options: {
            target: async (id) => (id === "ses_orphan" ? checkOrphan : checkOther),
            pages: { "": { records: [checkOrphan, checkOther] } },
        },
        ok: false,
        pattern: /ses_orphan.*ses_other/,
    },
    {
        name: "parentless",
        options: {
            target: async (id) => (id === "ses_orphan" ? info("ses_orphan", { parentID: null }) : undefined),
            pages: { "": { records: [info("ses_orphan", { parentID: null })] } },
        },
        ok: false,
        pattern: /must be a subagent.*ses_orphan/,
    },
    {
        name: "pending",
        options: { snapshot: snap({ pending_create: "pending-9" }) },
        ok: false,
        pattern: /pending-9/,
    },
    {
        name: "different live loop",
        options: {
            live: "ses_orphan",
            snapshot: snap({ placement: "ses_orphan" }),
            target: async (id) => (id === "ses_orphan" ? checkOrphan : undefined),
            pages: { "": { records: [checkOrphan] } },
        },
        replaced: "ses_expected",
        ok: false,
        pattern: /another Fleet loop is already live.*ses_orphan/,
    },
    {
        name: "extra duplicate",
        options: {
            live: "ses_orphan",
            snapshot: snap({ placement: "ses_orphan" }),
            target: async (id) => (id === "ses_orphan" ? checkOrphan : id === "ses_other" ? checkOther : undefined),
            pages: { "": { records: [checkOrphan, checkOther] } },
        },
        replaced: "ses_orphan",
        ok: false,
        pattern: /other Fleet loops.*ses_other/,
    },
]

for (const entry of checkReplacementCases) {
    test(`checkReplacement handles ${entry.name}`, async () => {
        // Arrange
        const { deps } = reattachFixture(entry.options)

        // Act
        const result = await createLoopReattach(deps).checkReplacement(ROOT, {
            ...(entry.replaced ? { replaced: entry.replaced } : {}),
        })

        // Assert
        assert.equal(result.ok, entry.ok)
        if (entry.pattern) assert.match(result.error ?? "", entry.pattern)
    })
}

// Test kind: collaboration (port-driven).
test("createLoopReattach exposes read-only discovery", async () => {
    // Arrange
    const orphan = info("ses_orphan")
    const { deps, calls } = reattachFixture({
        target: async (id) => (id === "ses_orphan" ? orphan : undefined),
        pages: { "": { records: [orphan] } },
    })

    // Act
    const result = await createLoopReattach(deps).discover(ROOT)

    // Assert
    assert.equal(result.state, "found")
    assert.deepEqual([...calls.place, ...calls.remember, ...calls.retire, ...calls.archive], [])
})

// Test kind: state-based unit (pure allowlist).
const createRefusalCases: Array<{ label: string; value: unknown; expected: boolean }> = [
    { label: "invalid request", value: { _tag: "InvalidRequestError", message: "bad input" }, expected: true },
    { label: "session not found", value: { _tag: "SessionNotFoundError", sessionID: "ses_missing" }, expected: true },
    { label: "unauthorized", value: { _tag: "UnauthorizedError", message: "denied" }, expected: true },
    { label: "unknown tag", value: { _tag: "UnknownError", message: "ambiguous" }, expected: false },
    { label: "non-string tag", value: { _tag: 42 }, expected: false },
    { label: "timeout error", value: new Error("timeout"), expected: false },
    { label: "null", value: null, expected: false },
    { label: "string", value: "refused", expected: false },
]

for (const entry of createRefusalCases) {
    test(`create refusals treat ${entry.label} as ${entry.expected ? "a refusal" : "not a refusal"}`, () => {
        // Arrange
        const value = entry.value

        // Act
        const refused = isLoopCreateRefusal(value)

        // Assert
        assert.equal(refused, entry.expected)
    })
}

// Test kind: collaboration (port-driven).
test("created loop resolution succeeds immediately without retrying", async () => {
    // Arrange
    const read = async () => snap({ pending_create: "create-1", generation: 7 })
    const generations: number[] = []

    // Act
    const result = await resolveCreatedLoopSession(
        ROOT,
        { id: "create-1", generation: 5, session: "ses_created" },
        {
            readCandidate: read,
            resolveCreate: async (_root, input) => {
                generations.push(input.generation)
                return { action: "resolved", generation: 8 }
            },
        },
    )

    // Assert
    assert.deepEqual(result, { ok: true, generation: 8 })
    assert.deepEqual(generations, [5])
})

// Test kind: collaboration (port-driven).
test("created loop resolution retries once after a stale generation", async () => {
    // Arrange
    const read = async () => snap({ pending_create: "create-1", generation: 7 })
    const generations: number[] = []
    const replies = [
        { action: "stale", generation: 4 },
        { action: "resolved", generation: 9 },
    ]

    // Act
    const result = await resolveCreatedLoopSession(
        ROOT,
        { id: "create-1", generation: 5, session: "ses_created" },
        {
            readCandidate: read,
            resolveCreate: async (_root, input) => {
                generations.push(input.generation)
                return replies.shift() ?? { action: "resolved", generation: input.generation }
            },
        },
    )

    // Assert
    assert.deepEqual(result, { ok: true, generation: 9 })
    assert.deepEqual(generations, [5, 7])
})

// Test kind: collaboration (port-driven).
const createdResolutionFailureCases: Array<{
    name: string
    resolve: (call: number, input: { generation: number }) => { action: string; generation: number }
    readCandidate?: () => Promise<LoopCandidateSnapshot>
    pattern: RegExp
}> = [
    {
        name: "non-stale refusal",
        resolve: () => ({ action: "stale_other", generation: 5 }),
        pattern: /could not be resolved \(stale_other\)/,
    },
    {
        name: "resolve throws",
        resolve: () => {
            throw new Error("engine offline")
        },
        pattern: /could not be recorded in the engine: engine offline/,
    },
    {
        name: "reread throws",
        resolve: () => ({ action: "stale", generation: 5 }),
        readCandidate: async () => {
            throw new Error("candidate read offline")
        },
        pattern: /could not be re-read after a stale resolve: candidate read offline/,
    },
    {
        name: "pending changed",
        resolve: () => ({ action: "stale", generation: 5 }),
        readCandidate: async () => snap({ pending_create: "create-2", generation: 7 }),
        pattern: /changed to create-2 after a stale resolve/,
    },
    {
        name: "pending cleared",
        resolve: () => ({ action: "stale", generation: 5 }),
        readCandidate: async () => snap({ pending_create: null, generation: 7 }),
        pattern: /changed to none after a stale resolve/,
    },
    {
        name: "still stale after retry",
        resolve: () => ({ action: "stale", generation: 5 }),
        readCandidate: async () => snap({ pending_create: "create-1", generation: 7 }),
        pattern: /remained stale after a retry/,
    },
]

for (const entry of createdResolutionFailureCases) {
    test(`created loop resolution fails closed on ${entry.name}`, async () => {
        // Arrange
        let call = 0

        // Act
        const result = await resolveCreatedLoopSession(
            ROOT,
            { id: "create-1", generation: 5, session: "ses_created" },
            {
                readCandidate: entry.readCandidate ?? (async () => snap({ pending_create: "create-1", generation: 7 })),
                resolveCreate: async (_root, input) => entry.resolve(++call, input),
            },
        )

        // Assert
        assert.equal(result.ok, false)
        if (!result.ok) assert.match(result.error, entry.pattern)
    })
}

// Test kind: collaboration (port-driven).
test("discovery skips a fenced tracked session", async () => {
    // Arrange
    const fenced = info("ses_fenced")
    const deps = discoveryDeps({
        live: "ses_fenced",
        snapshot: snap({ fenced: ["ses_fenced"] }),
        target: async (id) => (id === "ses_fenced" ? fenced : undefined),
    })

    // Act
    const result = await discoverLoopSession(ROOT, deps)

    // Assert
    assert.equal(result.state, "none")
    assert.deepEqual(result.sessions, [])
})

// Test kind: collaboration (port-driven).
test("discovery reports a parentless placement", async () => {
    // Arrange
    const placement = info("ses_placed", { parentID: null })
    const deps = discoveryDeps({
        snapshot: snap({ placement: "ses_placed" }),
        target: async (id) => (id === "ses_placed" ? placement : undefined),
    })

    // Act
    const result = await discoverLoopSession(ROOT, deps)

    // Assert
    assert.equal(result.state, "parentless")
    assert.equal(result.session, "ses_placed")
    assert.match(result.error ?? "", /ses_placed/)
})

// Test kind: collaboration (port-driven).
test("discovery preserves non-Error failure text", async () => {
    // Arrange
    const deps = discoveryDeps({
        readSessionKey: async () => {
            throw "storage offline"
        },
    })

    // Act
    const result = await discoverLoopSession(ROOT, deps)

    // Assert
    assert.equal(result.state, "unknown")
    assert.match(result.error ?? "", /storage offline/)
})

// Test kind: collaboration (port-driven read-only discovery port).
test("discovery port delegates read-only discovery without write calls", async () => {
    // Arrange
    const tracked = info("ses_tracked")
    const { deps, calls } = reattachFixture({
        live: "ses_tracked",
        target: async (id) => (id === "ses_tracked" ? tracked : undefined),
        pages: { "": { records: [tracked] } },
    })
    const port = createLoopDiscovery(deps)

    // Act
    const result = await port.discover(ROOT)

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.session, "ses_tracked")
    assert.deepEqual([...calls.place, ...calls.remember, ...calls.retire, ...calls.archive], [])
})

// Test kind: collaboration (port-driven).
test("reconcile stops after fenced retirement when rediscovery becomes unknown", async () => {
    // Arrange
    let reads = 0
    const fenced = info("ses_fenced")
    const { deps, calls } = reattachFixture(
        {
            snapshot: snap({ fenced: ["ses_fenced"] }),
            target: async (id) => (id === "ses_fenced" ? fenced : undefined),
        },
        {
            candidates: {
                readCandidate: async () => {
                    reads += 1
                    return reads === 1 ? snap({ fenced: ["ses_fenced"] }) : snap({ diagnostic: "corrupt" })
                },
                clearCandidate: async (_root, generation) => ({ action: "none", generation }),
            },
        },
    )

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "unknown")
    assert.deepEqual(calls.retire, ["ses_fenced"])
    assert.deepEqual(
        result.retired?.map((entry) => entry.id),
        ["ses_fenced"],
    )
    assert.match(result.error ?? "", /corrupt/)
})

// Test kind: collaboration (port-driven).
test("reconcile leaves several parentless Fleet loops untouched", async () => {
    // Arrange
    const first = info("ses_first", { parentID: null })
    const second = info("ses_second", { parentID: null })
    const { deps, calls } = reattachFixture({
        live: "ses_first",
        target: async (id) => (id === "ses_first" ? first : id === "ses_second" ? second : undefined),
        pages: { "": { records: [first, second] } },
    })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "parentless")
    assert.deepEqual(calls.retire, [])
    assert.equal(result.retired, undefined)
})

// Test kind: collaboration (port-driven).
test("reconcile leaves an already tracked and placed loop untouched", async () => {
    // Arrange
    const live = info("ses_live")
    const { deps, calls } = reattachFixture({
        live: "ses_live",
        snapshot: snap({ placement: "ses_live" }),
        target: async (id) => (id === "ses_live" ? live : undefined),
        pages: { "": { records: [live] } },
    })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.session, "ses_live")
    assert.equal(result.adopted, undefined)
    assert.deepEqual([...calls.place, ...calls.remember, ...calls.retire, ...calls.archive], [])
})

// Test kind: collaboration (port-driven).
test("reconcile reports a retained candidate record when the adoption settle reread fails", async () => {
    // Arrange
    const orphan = info("ses_orphan")
    let reads = 0
    const { deps } = reattachFixture(
        {
            snapshot: snap({ candidate: "ses_old" }),
            target: async (id) => (id === "ses_orphan" ? orphan : id === "ses_old" ? info("ses_old") : undefined),
            pages: { "": { records: [orphan] } },
        },
        {
            candidates: {
                readCandidate: async () => {
                    reads += 1
                    if (reads >= 3) throw new Error("candidate read offline")
                    return snap({ candidate: "ses_old" })
                },
                clearCandidate: async (_root, generation) => ({ action: "none", generation }),
            },
        },
    )

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "failed")
    assert.match(result.error ?? "", /replacement candidate record is still pending cleanup/)
    assert.match(result.error ?? "", /candidate read offline/)
})

// Test kind: collaboration (port-driven reconcile with mutable host and engine doubles).
const pendingResetCases: Array<{
    name: string
    rediscover: (listed: LoopSessionInfo[], state: { diagnostic: string | null }) => void
    expected: string
}> = [
    {
        name: "unknown",
        rediscover: (_listed, state) => {
            state.diagnostic = "corrupt lifecycle"
        },
        expected: "unknown",
    },
    {
        name: "ambiguous",
        rediscover: (listed) => {
            listed.push(info("ses_first"), info("ses_second"))
        },
        expected: "ambiguous",
    },
    {
        name: "parentless",
        rediscover: (listed) => {
            listed.push(info("ses_next_parentless", { parentID: null }))
        },
        expected: "parentless",
    },
]

function pendingResetFixture(entry: (typeof pendingResetCases)[number]) {
    const state = {
        pending: "pending-1" as string | null,
        diagnostic: null as string | null,
        fenced: [] as string[],
        listed: [] as LoopSessionInfo[],
        releases: [] as string[],
        retired: [] as string[],
    }
    const fenced = info("ses_fenced")
    const first = info("ses_first")
    const second = info("ses_second")
    const nextParentless = info("ses_next_parentless", { parentID: null })
    const { deps } = reattachFixture(
        {
            readCandidate: async () =>
                snap({
                    pending_create: state.pending,
                    generation: 2,
                    diagnostic: state.diagnostic,
                    fenced: state.fenced,
                }),
            pages: { "": { records: state.listed } },
            target: async (id) =>
                id === "ses_fenced"
                    ? fenced
                    : id === "ses_first"
                      ? first
                      : id === "ses_second"
                        ? second
                        : id === "ses_next_parentless"
                          ? nextParentless
                          : undefined,
        },
        {
            retireSession: async (_root, sessionID) => {
                state.retired.push(sessionID)
                state.fenced = []
                state.listed.splice(0, state.listed.length)
                entry.rediscover(state.listed, state)
            },
            releaseCreate: async (_root, input) => {
                state.releases.push(input.id)
                state.pending = null
                return { action: "released", generation: 3 }
            },
        },
    )
    return { port: createLoopReattach(deps), state, fenced }
}

for (const entry of pendingResetCases) {
    test(`fenced retirement that rediscovers ${entry.name} keeps the pending create`, async () => {
        // Arrange
        const { port, state, fenced } = pendingResetFixture(entry)
        const primed = await port.reconcile(ROOT)
        if (primed.state !== "pending") throw new Error(`setup: expected pending, got ${primed.state}`)
        state.fenced = ["ses_fenced"]
        state.listed.push(fenced)

        // Act
        const result = await port.reconcile(ROOT)

        // Assert
        assert.deepEqual(state.retired, ["ses_fenced"])
        assert.equal(result.state, entry.expected)
        assert.deepEqual(state.releases, [])
    })
}

// Test kind: collaboration (port-driven reconcile with mutable host and engine doubles).
test("pending create stays pending across repeated empty reconciles without releasing", async () => {
    // Arrange
    const releases: string[] = []
    const { deps } = reattachFixture(
        { readCandidate: async () => snap({ pending_create: "pending-1", generation: 2 }) },
        {
            releaseCreate: async (_root, input) => {
                releases.push(input.id)
                return { action: "released", generation: 3 }
            },
        },
    )
    const port = createLoopReattach(deps)
    const primed = await port.reconcile(ROOT)
    if (primed.state !== "pending") throw new Error(`setup: expected pending, got ${primed.state}`)
    const second = await port.reconcile(ROOT)
    if (second.state !== "pending" || releases.length !== 0) {
        throw new Error("setup: empty listings released the pending create")
    }

    // Act
    const later = await port.reconcile(ROOT)

    // Assert
    assert.equal(later.state, "pending")
    assert.equal(later.pendingCreate, "pending-1")
    assert.deepEqual(releases, [])
})

// Test kind: collaboration (port-driven).
test("reconcile stops after fenced retirement when rediscovery becomes ambiguous", async () => {
    // Arrange
    const fenced = info("ses_fenced")
    const first = info("ses_first")
    const second = info("ses_second")
    let retired = false
    const retiredIDs: string[] = []
    const { deps } = reattachFixture(
        {
            snapshot: snap({ fenced: ["ses_fenced"] }),
            target: async (id) =>
                id === "ses_fenced" ? fenced : id === "ses_first" ? first : id === "ses_second" ? second : undefined,
        },
        {
            candidates: {
                readCandidate: async () => snap({ fenced: retired ? [] : ["ses_fenced"] }),
                clearCandidate: async (_root, generation) => ({ action: "none", generation }),
            },
            retireSession: async (_root, sessionID) => {
                retiredIDs.push(sessionID)
                retired = true
            },
        },
    )
    deps.listPage = async () => ({ records: retired ? [first, second] : [fenced] })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "ambiguous")
    assert.deepEqual(retiredIDs, ["ses_fenced"])
    assert.deepEqual(
        result.retired?.map((entry) => entry.id),
        ["ses_fenced"],
    )
    assert.match(result.error ?? "", /ses_first.*ses_second/)
})

// Test kind: collaboration (port-driven).
const parentlessRediscoveryCases: Array<{
    name: string
    rediscover: (state: { listed: LoopSessionInfo[]; diagnostic: string | null }) => void
    expected: string
}> = [
    {
        name: "unknown",
        rediscover: (state) => {
            state.diagnostic = "corrupt lifecycle"
        },
        expected: "unknown",
    },
    {
        name: "ambiguous",
        rediscover: (state) => {
            state.listed.push(info("ses_first"), info("ses_second"))
        },
        expected: "ambiguous",
    },
    {
        name: "parentless",
        rediscover: (state) => {
            state.listed.push(info("ses_next_parentless", { parentID: null }))
        },
        expected: "parentless",
    },
]

for (const entry of parentlessRediscoveryCases) {
    test(`reconcile stops after parentless retirement when rediscovery is ${entry.name}`, async () => {
        // Arrange
        const parentless = info("ses_parentless", { parentID: null })
        const state = { listed: [parentless] as LoopSessionInfo[], diagnostic: null as string | null }
        const retiredIDs: string[] = []
        const { deps } = reattachFixture(
            {
                readCandidate: async () => snap({ diagnostic: state.diagnostic }),
                pages: { "": { records: state.listed } },
                target: async (id) =>
                    id === "ses_parentless"
                        ? parentless
                        : id === "ses_first"
                          ? info("ses_first")
                          : id === "ses_second"
                            ? info("ses_second")
                            : id === "ses_next_parentless"
                              ? info("ses_next_parentless", { parentID: null })
                              : undefined,
            },
            {
                retireSession: async (_root, sessionID) => {
                    retiredIDs.push(sessionID)
                    state.listed.splice(0, state.listed.length)
                    entry.rediscover(state)
                },
            },
        )

        // Act
        const result = await createLoopReattach(deps).reconcile(ROOT)

        // Assert
        assert.deepEqual(retiredIDs, ["ses_parentless"])
        assert.equal(result.state, entry.expected)
        assert.equal(result.retired?.length, 1)
    })
}

// Test kind: collaboration (port-driven reconcile with mutable host and engine doubles).
test("reconcile keeps a parentless Fleet loop while a pending create exists", async () => {
    // Arrange
    const listed: LoopSessionInfo[] = []
    const parentless = info("ses_parentless", { parentID: null })
    const { deps, calls } = reattachFixture(
        {
            readCandidate: async () => snap({ pending_create: "pending-1", generation: 2 }),
            pages: { "": { records: listed } },
            target: async (id) => (id === "ses_parentless" ? parentless : undefined),
        },
        {
            retireSession: async (_root, sessionID) => {
                calls.retire.push(sessionID)
                listed.splice(0, listed.length)
            },
        },
    )
    listed.push(parentless)

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "parentless")
    assert.deepEqual(calls.retire, [])
    assert.equal(result.retired, undefined)
})

// Test kind: collaboration (port-driven reconcile with mutable host and engine doubles).
test("reconcile carries a retired parentless session into an adoption failure result", async () => {
    // Arrange
    const listed: LoopSessionInfo[] = []
    const parentless = info("ses_parentless", { parentID: null })
    const orphan = info("ses_orphan")
    const { deps, calls } = reattachFixture(
        {
            pages: { "": { records: listed } },
            target: async (id) => (id === "ses_parentless" ? parentless : id === "ses_orphan" ? orphan : undefined),
        },
        {
            retireSession: async (_root, sessionID) => {
                calls.retire.push(sessionID)
                listed.splice(0, listed.length)
                listed.push(orphan)
            },
            place: async () => {
                throw new Error("place refused")
            },
        },
    )
    listed.push(parentless)

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "failed")
    assert.match(result.error ?? "", /place refused/)
    assert.deepEqual(
        result.retired?.map((entry) => entry.id),
        ["ses_parentless"],
    )
})

// Test kind: collaboration (port-driven).
test("reconcile adopts a tracked Fleet loop that is missing placement", async () => {
    // Arrange
    const tracked = info("ses_tracked")
    const { deps, calls } = reattachFixture({
        live: "ses_tracked",
        snapshot: snap({ placement: null }),
        target: async (id) => (id === "ses_tracked" ? tracked : undefined),
        pages: { "": { records: [tracked] } },
    })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.adopted, true)
    assert.deepEqual(calls.place, ["ses_tracked"])
    assert.deepEqual(calls.remember, ["ses_tracked"])
})

// Test kind: collaboration (port-driven).
test("reconcile adopts an already tracked and placed Fleet loop while a pending create remains", async () => {
    // Arrange
    const tracked = info("ses_tracked")
    const { deps, calls } = reattachFixture({
        live: "ses_tracked",
        snapshot: snap({ placement: "ses_tracked", pending_create: "pending-1" }),
        target: async (id) => (id === "ses_tracked" ? tracked : undefined),
        pages: { "": { records: [tracked] } },
    })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.adopted, true)
    assert.deepEqual(calls.place, ["ses_tracked"])
    assert.deepEqual(calls.remember, ["ses_tracked"])
    assert.deepEqual(calls.resolveCreate, [{ id: "pending-1", generation: 3, session: "ses_tracked" }])
})

// Test kind: collaboration (port-driven reconcile with mutable host and engine doubles).
test("reconcile carries retired fenced sessions through an unknown rediscovery without releasing pending", async () => {
    // Arrange
    let fenced: string[] = []
    let diagnostic: string | null = null
    const fencedInfo = info("ses_fenced")
    const { deps, calls } = reattachFixture(
        {
            readCandidate: async () => snap({ pending_create: "pending-1", generation: 2, fenced, diagnostic }),
            target: async (id) => (id === "ses_fenced" ? fencedInfo : undefined),
            pages: { "": { records: [] } },
        },
        {
            retireSession: async () => {
                fenced = []
                diagnostic = "corrupt lifecycle"
            },
        },
    )
    fenced = ["ses_fenced"]

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.deepEqual(calls.releaseCreate, [])
    assert.equal(result.state, "unknown")
    assert.match(result.error ?? "", /corrupt/)
    assert.deepEqual(
        result.retired?.map((entry) => entry.id),
        ["ses_fenced"],
    )
})

// Test kind: collaboration (port-driven).
test("reconcile fails adoption when the settled candidate clear stays stale", async () => {
    // Arrange
    const orphan = info("ses_orphan")
    const old = info("ses_old")
    const { deps } = reattachFixture(
        {
            snapshot: snap({ candidate: "ses_old", generation: 4 }),
            target: async (id) => (id === "ses_orphan" ? orphan : id === "ses_old" ? old : undefined),
            pages: { "": { records: [orphan] } },
        },
        {
            candidates: {
                readCandidate: async () => snap({ candidate: "ses_old", generation: 4 }),
                clearCandidate: async () => ({ action: "stale", generation: 4 }),
            },
        },
    )

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "failed")
    assert.match(result.error ?? "", /The replacement candidate ses_old is still pending cleanup/)
})

// Test kind: collaboration (port-driven).
test("reconcile with a null target leaves a surfaced Fleet loop untouched", async () => {
    // Arrange
    const orphan = info("ses_orphan")
    const { deps, calls } = reattachFixture({
        target: async (id) => (id === "ses_orphan" ? orphan : undefined),
        pages: { "": { records: [orphan] } },
    })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT, { target: null })

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.session, "ses_orphan")
    assert.equal(result.adopted, undefined)
    assert.deepEqual([...calls.place, ...calls.remember, ...calls.retire, ...calls.archive], [])
})

// Test kind: collaboration (port-driven).
test("reconcile bound to a target stops before adopting a different Fleet loop", async () => {
    // Arrange
    const orphan = info("ses_orphan")
    const { deps, calls } = reattachFixture({
        target: async (id) => (id === "ses_orphan" ? orphan : undefined),
        pages: { "": { records: [orphan] } },
    })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT, { target: "ses_expected" })

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.session, "ses_orphan")
    assert.equal(result.adopted, undefined)
    assert.deepEqual([...calls.place, ...calls.remember, ...calls.retire, ...calls.archive], [])
})

// Test kind: collaboration (port-driven).
test("reconcile bound to a target adopts that target when it is the live Fleet loop", async () => {
    // Arrange
    const orphan = info("ses_orphan")
    const { deps, calls } = reattachFixture({
        target: async (id) => (id === "ses_orphan" ? orphan : undefined),
        pages: { "": { records: [orphan] } },
    })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT, { target: "ses_orphan" })

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.adopted, true)
    assert.deepEqual(calls.place, ["ses_orphan"])
    assert.deepEqual(calls.remember, ["ses_orphan"])
})

// Test kind: collaboration (port-driven).
test("reconcile bound to a target retires the matching parentless Fleet loop", async () => {
    // Arrange
    const parentless = info("ses_parentless", { parentID: null })
    const { deps, calls } = reattachFixture({
        target: async (id) => (id === "ses_parentless" ? parentless : undefined),
        pages: { "": { records: [parentless] } },
    })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT, { target: "ses_parentless" })

    // Assert
    assert.equal(result.state, "parentless")
    assert.deepEqual(calls.retire, ["ses_parentless"])
    assert.deepEqual(
        result.retired?.map((entry) => entry.id),
        ["ses_parentless"],
    )
})

// Test kind: collaboration (port-driven).
test("reconcile bound to a target stops after fenced cleanup when a different Fleet loop surfaces", async () => {
    // Arrange
    const fenced = info("ses_fenced")
    const expected = info("ses_expected")
    const orphan = info("ses_orphan")
    let retired = false
    const { deps, calls } = reattachFixture(
        {
            live: "ses_expected",
            snapshot: snap({ fenced: ["ses_fenced"] }),
            target: async (id) =>
                id === "ses_fenced"
                    ? fenced
                    : id === "ses_expected"
                      ? retired
                          ? undefined
                          : expected
                      : id === "ses_orphan"
                        ? orphan
                        : undefined,
            pages: { "": { records: [fenced] } },
        },
        {
            candidates: {
                readCandidate: async () => snap({ fenced: retired ? [] : ["ses_fenced"] }),
                clearCandidate: async (_root, generation) => ({ action: "none", generation }),
            },
            retireSession: async (_root, id) => {
                retired = true
                calls.retire.push(id)
            },
        },
    )
    deps.listPage = async () => ({ records: retired ? [orphan] : [fenced] })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT, { target: "ses_expected" })

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.session, "ses_orphan")
    assert.equal(result.adopted, undefined)
    assert.deepEqual(calls.retire, ["ses_fenced"])
    assert.deepEqual(calls.place, [])
    assert.deepEqual(calls.remember, [])
})

// Test kind: collaboration (port-driven).
test("reconcile carries a retired fenced Fleet loop when another loop surfaces during pending cleanup", async () => {
    // Arrange
    let fenced: string[] = []
    const fencedInfo = info("ses_fenced")
    const late = info("ses_late")
    const listed: LoopSessionInfo[] = []
    const { deps, calls } = reattachFixture(
        {
            readCandidate: async () => snap({ pending_create: "pending-1", generation: 2, fenced }),
            target: async (id) => (id === "ses_fenced" ? fencedInfo : id === "ses_late" ? late : undefined),
            pages: { "": { records: listed } },
        },
        {
            retireSession: async () => {
                fenced = []
                listed.push(late)
            },
        },
    )
    fenced = ["ses_fenced"]

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT, { target: null })

    // Assert
    assert.deepEqual(calls.releaseCreate, [])
    assert.equal(result.state, "found")
    assert.equal(result.session, "ses_late")
    assert.deepEqual(
        result.retired?.map((entry) => entry.id),
        ["ses_fenced"],
    )
})

// Test kind: collaboration (port-driven).
const blockedTargetStateCases: Array<{
    name: string
    options: DiscoveryOptions
    expected: string
}> = [
    {
        name: "unknown",
        options: { snapshot: snap({ diagnostic: "corrupt" }) },
        expected: "unknown",
    },
    {
        name: "ambiguous",
        options: {
            target: async (id) => info(id),
            pages: { "": { records: [info("ses_a"), info("ses_b")] } },
        },
        expected: "ambiguous",
    },
    {
        name: "none",
        options: {},
        expected: "none",
    },
    {
        name: "pending",
        options: { snapshot: snap({ pending_create: "pending-1", generation: 2 }) },
        expected: "pending",
    },
]

for (const entry of blockedTargetStateCases) {
    test(`reconcile bound to a target returns ${entry.name} without adopting or releasing`, async () => {
        // Arrange
        const { deps, calls } = reattachFixture(entry.options)

        // Act
        const result = await createLoopReattach(deps).reconcile(ROOT, { target: "ses_expected" })

        // Assert
        assert.equal(result.state, entry.expected)
        assert.equal(result.adopted, undefined)
        assert.deepEqual([...calls.place, ...calls.remember, ...calls.retire, ...calls.releaseCreate], [])
    })
}

// Test kind: collaboration (port-driven).
test("reconcile bound to a target stops after parentless retirement when a different loop surfaces", async () => {
    // Arrange
    const parentless = info("ses_parentless", { parentID: null })
    const other = info("ses_other")
    let retired = false
    const { deps, calls } = reattachFixture(
        {
            live: "ses_parentless",
            target: async (id) =>
                id === "ses_parentless" ? (retired ? undefined : parentless) : id === "ses_other" ? other : undefined,
            pages: { "": { records: [parentless] } },
        },
        {
            retireSession: async (_root, id) => {
                retired = true
                calls.retire.push(id)
            },
        },
    )
    deps.listPage = async () => ({ records: retired ? [other] : [parentless] })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT, { target: "ses_parentless" })

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.session, "ses_other")
    assert.equal(result.adopted, undefined)
    assert.deepEqual(calls.retire, ["ses_parentless"])
    assert.deepEqual(calls.place, [])
    assert.deepEqual(
        result.retired?.map((entry) => entry.id),
        ["ses_parentless"],
    )
})

// Test kind: collaboration (port-driven).
test("reconcile does not retire a parentless loop while a pending create exists", async () => {
    // Arrange
    const parentless = info("ses_parentless", { parentID: null })
    const { deps, calls } = reattachFixture({
        live: "ses_parentless",
        snapshot: snap({ pending_create: "pending-1", generation: 2 }),
        target: async (id) => (id === "ses_parentless" ? parentless : undefined),
        pages: { "": { records: [parentless] } },
    })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "parentless")
    assert.deepEqual(calls.retire, [])
    assert.equal(result.retired, undefined)
    assert.match(result.error ?? "", /pending-1/)
    assert.match(result.error ?? "", /wait|archive/i)
})

// Test kind: collaboration (port-driven).
test("reconcile does not retire a parentless loop beside another live Fleet loop", async () => {
    // Arrange
    const parentless = info("ses_parentless", { parentID: null })
    const orphan = info("ses_orphan")
    const { deps, calls } = reattachFixture({
        live: "ses_parentless",
        target: async (id) => (id === "ses_parentless" ? parentless : id === "ses_orphan" ? orphan : undefined),
        pages: { "": { records: [parentless, orphan] } },
    })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "parentless")
    assert.deepEqual(calls.retire, [])
    assert.equal(result.retired, undefined)
})

// Test kind: collaboration (port-driven).
test("checkReplacement rejects an unretired target that vanished", async () => {
    // Arrange
    const { deps } = reattachFixture({})

    // Act
    const result = await createLoopReattach(deps).checkReplacement(ROOT, { replaced: "ses_expected" })

    // Assert
    assert.equal(result.ok, false)
    assert.match(result.error ?? "", /ses_expected/)
})

// Test kind: collaboration (port-driven).
test("checkReplacement accepts only an empty discovery after retirement", async () => {
    // Arrange
    const { deps } = reattachFixture({})

    // Act
    const result = await createLoopReattach(deps).checkReplacement(ROOT, {
        replaced: "ses_expected",
        retired: true,
    })

    // Assert
    assert.equal(result.ok, true)
})

// Test kind: collaboration (port-driven).
test("checkReplacement rejects any live Fleet loop after retirement", async () => {
    // Arrange
    const orphan = info("ses_orphan")
    const { deps } = reattachFixture({
        live: "ses_orphan",
        snapshot: snap({ placement: "ses_orphan" }),
        target: async () => orphan,
        pages: { "": { records: [orphan] } },
    })

    // Act
    const result = await createLoopReattach(deps).checkReplacement(ROOT, {
        replaced: "ses_expected",
        retired: true,
    })

    // Assert
    assert.equal(result.ok, false)
    assert.match(result.error ?? "", /ses_orphan/)
})

// Test kind: collaboration (port-driven).
test("reconcile marks a retired fenced leftover as not current", async () => {
    // Arrange
    const leftover = info("ses_leftover")
    let fenced = true
    const { deps } = reattachFixture(
        {
            snapshot: snap({ fenced: ["ses_leftover"] }),
            readCandidate: async () => snap({ fenced: fenced ? ["ses_leftover"] : [] }),
            target: async (id) => (id === "ses_leftover" ? leftover : undefined),
            pages: { "": { records: [] } },
        },
        {
            retireSession: async (_root, _id) => {
                fenced = false
            },
        },
    )

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.retired?.length, 1)
    assert.equal(result.retired?.[0]?.id, "ses_leftover")
    assert.equal((result.retired?.[0] as { current?: boolean } | undefined)?.current, false)
})

// Test kind: collaboration (port-driven).
test("reconcile marks a retired tracked fenced Fleet loop as current", async () => {
    // Arrange
    const current = info("ses_current")
    let fenced = true
    const { deps } = reattachFixture(
        {
            live: "ses_current",
            snapshot: snap({ fenced: ["ses_current"] }),
            readCandidate: async () => snap({ fenced: fenced ? ["ses_current"] : [] }),
            target: async (id) => (id === "ses_current" ? current : undefined),
            pages: { "": { records: [] } },
        },
        {
            retireSession: async () => {
                fenced = false
            },
        },
    )

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.retired?.length, 1)
    assert.equal((result.retired?.[0] as { current?: boolean } | undefined)?.current, true)
})

// Test kind: collaboration (port-driven).
test("checkReplacement rejects an ambiguous live Fleet loop after retirement", async () => {
    // Arrange
    const first = info("ses_first")
    const second = info("ses_second")
    const { deps } = reattachFixture({
        target: async (id) => (id === "ses_first" ? first : second),
        pages: { "": { records: [first, second] } },
    })

    // Act
    const result = await createLoopReattach(deps).checkReplacement(ROOT, {
        replaced: "ses_expected",
        retired: true,
    })

    // Assert
    assert.equal(result.ok, false)
    assert.match(result.error ?? "", /Several Fleet loops exist.*ses_first, ses_second/)
})

// Engine double for the reservation: release is generation-fenced and clears
// the pending create, as `loop_create_release` does.
function pendingEngine(listed: () => LoopSessionInfo[] = () => [], options: DiscoveryOptions = {}) {
    const state: { pending: string | null; generation: number } = { pending: "pending-1", generation: 6 }
    const fixture = reattachFixture(
        {
            readCandidate: async () => snap({ pending_create: state.pending, generation: state.generation }),
            list: async () => ({ records: listed() }),
            ...options,
        },
        {
            releaseCreate: async (_root, input) => {
                fixture.calls.releaseCreate.push(input)
                if (input.generation !== state.generation) return { action: "stale", generation: state.generation }
                state.pending = null
                state.generation += 1
                return { action: "released", generation: state.generation }
            },
        },
    )
    return { ...fixture, state }
}

function assertNothingChanged(calls: ReattachCalls): void {
    assert.deepEqual([...calls.releaseCreate, ...calls.retire, ...calls.place, ...calls.remember, ...calls.archive], [])
}

// Test kind: collaboration (port-driven).
test("an explicit release clears a pending create the host never completed", async () => {
    // Arrange
    const { deps, calls, state } = pendingEngine()

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT, { releasePending: "pending-1" })

    // Assert
    assert.equal(result.state, "none")
    assert.equal(state.pending, null)
    assert.deepEqual(calls.releaseCreate, [{ id: "pending-1", generation: 6 }])
    assert.deepEqual([...calls.retire, ...calls.place, ...calls.remember], [])
})

// Test kind: collaboration (port-driven).
test("a repeated release finds nothing pending and writes nothing", async () => {
    // Arrange
    const { deps, calls } = pendingEngine()
    const port = createLoopReattach(deps)
    const first = await port.reconcile(ROOT, { releasePending: "pending-1" })
    if (first.state !== "none") throw new Error(`setup: expected none, got ${first.state}`)

    // Act
    const result = await port.reconcile(ROOT, { releasePending: "pending-1" })

    // Assert
    assert.equal(result.state, "none")
    assert.equal(calls.releaseCreate.length, 1)
})

// Test kind: state-based unit.
test("a pending create with no Fleet loop names the pending id and the restart release remedy", async () => {
    // Arrange
    const { deps } = pendingEngine()

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "pending")
    assert.match(
        result.error ?? "",
        /pending-1.*restart the OpenCode host.*fleet_loop_restart.*release_pending_create.*confirm_host_restarted/,
    )
})

const refusedReleases: Array<{
    name: string
    release: string
    listed: LoopSessionInfo[]
    error: RegExp
    options?: DiscoveryOptions
}> = [
    { name: "a different pending id", release: "pending-2", listed: [], error: /pending-1.*not pending-2/ },
    { name: "a live Fleet loop", release: "pending-1", listed: [info("ses_late")], error: /ses_late/ },
    {
        name: "a parentless Fleet loop",
        release: "pending-1",
        listed: [info("ses_root", { parentID: undefined })],
        error: /ses_root/,
    },
    {
        name: "several Fleet loops",
        release: "pending-1",
        listed: [info("ses_a"), info("ses_b")],
        error: /Several Fleet loops exist/,
    },
    {
        name: "an unverifiable session listing",
        release: "pending-1",
        listed: [],
        error: /list offline/,
        options: {
            list: async () => {
                throw new Error("list offline")
            },
        },
    },
]

for (const entry of refusedReleases) {
    // Test kind: collaboration (port-driven).
    test(`release is refused without any write for ${entry.name}`, async () => {
        // Arrange
        const { deps, calls } = pendingEngine(() => entry.listed, entry.options)

        // Act
        const result = await createLoopReattach(deps).reconcile(ROOT, { releasePending: entry.release })

        // Assert
        assert.equal(result.state, "failed")
        assert.match(result.error ?? "", entry.error)
        assertNothingChanged(calls)
    })
}

const failedReleaseReplies: Array<{ name: string; release: LoopReattachDeps["releaseCreate"]; error: RegExp }> = [
    {
        name: "a stale generation",
        release: async () => ({ action: "stale", generation: 9 }),
        error: /not released \(stale\)/,
    },
    {
        name: "an engine error",
        release: async () => {
            throw new Error("engine offline")
        },
        error: /engine offline/,
    },
]

for (const entry of failedReleaseReplies) {
    // Test kind: collaboration (port-driven).
    test(`release fails closed on ${entry.name}`, async () => {
        // Arrange
        const { deps, calls } = reattachFixture(
            { snapshot: snap({ pending_create: "pending-1" }) },
            { releaseCreate: entry.release },
        )

        // Act
        const result = await createLoopReattach(deps).reconcile(ROOT, { releasePending: "pending-1" })

        // Assert
        assert.equal(result.state, "failed")
        assert.equal(result.pendingCreate, "pending-1")
        assert.match(result.error ?? "", entry.error)
        assert.deepEqual([...calls.retire, ...calls.place, ...calls.remember], [])
    })
}

// Test kind: collaboration (port-driven).
test("a delayed Fleet loop that appears during the release is reported and left untouched", async () => {
    // Arrange
    let listings = 0
    const { deps, calls } = pendingEngine(() => (++listings === 1 ? [] : [info("ses_late")]))

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT, { releasePending: "pending-1" })

    // Assert
    assert.equal(result.state, "failed")
    assert.match(result.error ?? "", /was released.*ses_late/)
    assert.deepEqual([...calls.retire, ...calls.place, ...calls.remember], [])
})

// Test kind: collaboration (port-driven).
test("a parentless tracked Fleet loop with a duplicate reports that several Fleet loops exist", async () => {
    // Arrange
    const tracked = info("ses_root", { parentID: undefined })
    const { deps } = reattachFixture({
        stored: "ses_root",
        target: async () => tracked,
        pages: { "": { records: [tracked, info("ses_other")] } },
    })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.match(result.error ?? "", /^Several Fleet loops exist.*ses_other.*ses_root/)
})

// Test kind: collaboration (port-driven).
test("a fenced lookup failure after an earlier retirement does not claim nothing changed", async () => {
    // Arrange
    const { deps } = reattachFixture({
        snapshot: snap({ fenced: ["ses_a", "ses_b"] }),
        target: async (id) => {
            if (id === "ses_b") throw new Error("lookup offline")
            return info(id)
        },
    })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.match(result.error ?? "", /lookup offline/)
    assert.doesNotMatch(result.error ?? "", /no Fleet loop was changed/)
})

// Test kind: collaboration (port-driven).
test("a release followed by an unverifiable listing reports that the release happened", async () => {
    // Arrange
    let listings = 0
    const { deps } = pendingEngine(() => {
        listings += 1
        if (listings > 1) throw new Error("list offline")
        return []
    })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT, { releasePending: "pending-1" })

    // Assert
    assert.equal(result.state, "failed")
    assert.match(result.error ?? "", /was released, but the Fleet loop state is now unknown; resolve it/)
})

// State-based unit tests: out-of-band compression sessions are recognized by
// structural host metadata, never by agent or title.
const COMPRESSION_METADATA = { dcpOob: true, dcpOobTarget: "ses_compressed" }

function compression(id: string): LoopSessionInfo {
    return info(id, { parentID: null, metadata: COMPRESSION_METADATA })
}

test("discovery ignores compression sessions that are tracked, placed and listed", async () => {
    // Arrange
    const deps = discoveryDeps({
        stored: "ses_tracked",
        snapshot: snap({ placement: "ses_placed" }),
        target: async (id) => compression(id),
        pages: { "": { records: [compression("ses_listed")] } },
    })

    // Act
    const result = await discoverLoopSession(ROOT, deps)

    // Assert
    assert.equal(result.state, "none")
    assert.deepEqual(result.sessions, [])
})

test("discovery finds the one real loop beside compression sessions", async () => {
    // Arrange
    const deps = discoveryDeps({
        stored: "ses_tracked",
        snapshot: snap({ placement: "ses_placed" }),
        target: async (id) => compression(id),
        pages: { "": { records: [compression("ses_listed"), info("ses_real")] } },
    })

    // Act
    const result = await discoverLoopSession(ROOT, deps)

    // Assert
    assert.equal(result.state, "found")
    assert.equal(result.session, "ses_real")
    assert.deepEqual(result.sessions, ["ses_real"])
})

const compressionMetadataCases: ReadonlyArray<{
    name: string
    session: Partial<LoopSessionInfo>
    counted: boolean
}> = [
    { name: "no parent field", session: { parentID: undefined, metadata: COMPRESSION_METADATA }, counted: false },
    {
        name: "the target as parent",
        session: { parentID: "ses_compressed", metadata: COMPRESSION_METADATA },
        counted: false,
    },
    { name: "no metadata", session: {}, counted: true },
    { name: "null metadata", session: { metadata: null }, counted: true },
    { name: "a missing flag", session: { metadata: { dcpOobTarget: "ses_compressed" } }, counted: true },
    {
        name: "a non-true flag",
        session: { metadata: { dcpOob: "true", dcpOobTarget: "ses_compressed" } },
        counted: true,
    },
    { name: "a missing target", session: { metadata: { dcpOob: true } }, counted: true },
    { name: "an empty target", session: { metadata: { dcpOob: true, dcpOobTarget: "" } }, counted: true },
    { name: "a non-string target", session: { metadata: { dcpOob: true, dcpOobTarget: 1 } }, counted: true },
    { name: "itself as target", session: { metadata: { dcpOob: true, dcpOobTarget: "ses_subject" } }, counted: true },
    { name: "a different parent", session: { parentID: PARENT, metadata: COMPRESSION_METADATA }, counted: true },
]

for (const entry of compressionMetadataCases) {
    test(`discovery ${entry.counted ? "counts" : "ignores"} a session with ${entry.name}`, async () => {
        // Arrange
        const deps = discoveryDeps({ pages: { "": { records: [info("ses_subject", entry.session)] } } })

        // Act
        const result = await discoverLoopSession(ROOT, deps)

        // Assert
        assert.deepEqual(result.sessions, entry.counted ? ["ses_subject"] : [])
    })
}

test("reconcile leaves a fenced compression session untouched", async () => {
    // Arrange
    const { deps, calls } = reattachFixture({
        snapshot: snap({ fenced: ["ses_compression"] }),
        target: async (id) => compression(id),
    })

    // Act
    const result = await createLoopReattach(deps).reconcile(ROOT)

    // Assert
    assert.equal(result.state, "none")
    assert.deepEqual(calls.sequence, [])
})
