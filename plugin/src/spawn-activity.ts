/**
 * Active task-agent spawns held by the broker for one parent session. The
 * tracker is pure state over an injected clock: reading never stamps, expires,
 * or releases a hold.
 */
export interface SpawnActivityClock {
    now(): number
}

export interface HeldSpawn {
    readonly child: string
    readonly startedAt: number
}

export interface SpawnActivitySnapshot {
    readonly holds: readonly HeldSpawn[]
    readonly lastReleasedAt: number | null
}

export interface SpawnActivity {
    hold(parent: string, child: string): () => void
    read(parent: string): SpawnActivitySnapshot
}

export function createSpawnActivity(clock: SpawnActivityClock): SpawnActivity {
    const active = new Map<string, Map<string, number>>()
    const released = new Map<string, number>()

    return {
        hold(parent, child) {
            let children = active.get(parent)
            if (children === undefined) {
                children = new Map()
                active.set(parent, children)
            }
            children.set(child, clock.now())
            let open = true
            return () => {
                if (!open) return
                open = false
                children.delete(child)
                if (children.size === 0) active.delete(parent)
                released.set(parent, clock.now())
            }
        },
        read(parent) {
            const children = active.get(parent)
            const holds =
                children === undefined ? [] : Array.from(children, ([child, startedAt]) => ({ child, startedAt }))
            const lastReleasedAt = released.get(parent)
            return { holds, lastReleasedAt: lastReleasedAt === undefined ? null : lastReleasedAt }
        },
    }
}
