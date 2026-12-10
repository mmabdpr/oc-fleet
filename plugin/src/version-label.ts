export type VersionStatus = {
    plugin_version?: string
    engine_version?: string
    engine_protocol?: number
}

/** Compact version line shared by the GUI and TUI. */
export function versionLabel(status?: VersionStatus | null): string {
    const plugin = status?.plugin_version?.trim() || "?"
    const engine = status?.engine_version?.trim() || "?"
    const protocol = status?.engine_protocol ?? "?"
    return `plugin ${plugin} · engine ${engine} · protocol ${protocol}`
}
