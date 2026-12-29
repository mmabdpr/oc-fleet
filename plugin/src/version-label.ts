export interface VersionStatus {
    plugin_version?: string
    engine_version?: string
    engine_protocol?: number
}

/** Compact version line shared by the GUI and TUI. */
export function versionLabel(status?: VersionStatus | null): string {
    const plugin = nonEmptyText(status?.plugin_version)
    const engine = nonEmptyText(status?.engine_version)
    const protocol = String(status?.engine_protocol ?? "?")
    return `plugin ${plugin} · engine ${engine} · protocol ${protocol}`
}

function nonEmptyText(value: string | undefined): string {
    const trimmed = value?.trim()
    if (trimmed === undefined || trimmed.length === 0) return "?"
    return trimmed
}
