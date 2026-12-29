/** A glossary row as the engine's read-only glossary query returns it. */
export interface GlossaryRow {
    readonly term: string
    readonly definition: string
    readonly aliases?: readonly string[]
    readonly status?: string
}

/** One glossary term as the GUI and TUI display it. */
export interface GlossaryEntry {
    readonly term: string
    readonly definition: string
    /** Words the project avoids in favor of the term; empty when there are none. */
    readonly aliases: readonly string[]
}

/** The immutable read model both the GUI and the TUI render. */
export interface GlossaryView {
    readonly state: "ready" | "empty" | "error"
    readonly entries: readonly GlossaryEntry[]
    readonly error: string | null
}

/** The view shown before the first load. */
export const EMPTY_GLOSSARY_VIEW: GlossaryView = Object.freeze({ state: "empty", entries: [], error: null })

/**
 * Project glossary rows into the display model: archived terms are dropped,
 * entries are ordered by term ignoring case, and a failed query becomes an
 * error view with no entries. Pure: the input is never modified.
 */
export function projectGlossary(rows: readonly GlossaryRow[] | undefined, error?: string | null): GlossaryView {
    if (error) return Object.freeze({ state: "error", entries: Object.freeze([]), error })
    const entries = (rows ?? [])
        .filter((row) => row.status !== "archived")
        .map((row): GlossaryEntry =>
            Object.freeze({
                term: row.term,
                definition: row.definition,
                aliases: Object.freeze([...(row.aliases ?? [])]),
            }),
        )
        .sort((a, b) => a.term.localeCompare(b.term, "en", { sensitivity: "base" }))
    return Object.freeze({
        state: entries.length === 0 ? "empty" : "ready",
        entries: Object.freeze(entries),
        error: null,
    })
}
